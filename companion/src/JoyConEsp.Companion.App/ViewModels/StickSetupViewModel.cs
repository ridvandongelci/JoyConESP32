using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.ViewModels;

public enum StickSetupOutcome
{
    /// <summary>No HID gamepad is connected (XInput pads don't need, or allow, this).</summary>
    NoGamepad,
    Cancelled,

    /// <summary>The pad was unplugged, or nothing happened for too long.</summary>
    Stopped,
    Saved,
}

/// <summary>
/// The full-window "push the stick right, left, up, down" overlay that finds which HID axes a gamepad's
/// stick is on and saves them for that gamepad model (<see cref="AppSettings.PadAxisLayouts"/>).
/// Gamepads send nothing to the Switch while it is open.
/// </summary>
public sealed partial class StickSetupViewModel : ObservableObject
{
    private static readonly TimeSpan s_idleTimeout = TimeSpan.FromSeconds(30);
    private const int RestTicks = 10;          // 0.5 s of a still stick before the first push counts
    private const float StillDelta = 0.04f;

    private readonly IInputEngine _engine;
    private readonly ISettingsStore _settings;
    private readonly ILogger<StickSetupViewModel> _log;
    private readonly DispatcherTimer _timer;
    private TaskCompletionSource<StickSetupOutcome>? _done;
    private StickAxisDetector? _detector;
    private float[]? _lastValues;
    private int _stillTicks;
    private DateTime _lastProgress;
    private bool _leftStick;

    public StickSetupViewModel(IInputEngine engine, ISettingsStore settings, ILogger<StickSetupViewModel> log)
    {
        _engine = engine;
        _settings = settings;
        _log = log;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += (_, _) => OnTick();
    }

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _padName = "";
    [ObservableProperty] private string _instruction = "";
    [ObservableProperty] private string _arrow = "";
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private string? _problem;
    [ObservableProperty] private int _stepNumber;

    [ObservableProperty] private string _stepText = "";

    partial void OnStepNumberChanged(int value) =>
        StepText = (value == 0 ? "Getting ready" : $"Step {value} of 4") + " · the Switch gets no gamepad input until this closes";

    /// <summary>The bindings found by the last successful set-up, as text ("Z axis and Rz axis").</summary>
    public string LastResult { get; private set; } = "";

    /// <summary>Runs the set-up for the gamepad's left or right stick. Returns when saved, cancelled or stopped.</summary>
    public async Task<StickSetupOutcome> RunAsync(bool leftStick)
    {
        Cancel();
        if (_engine.GetGamepadAxes() is not { } pad) return StickSetupOutcome.NoGamepad;

        _leftStick = leftStick;
        var done = new TaskCompletionSource<StickSetupOutcome>();
        _done = done;
        Title = $"Set up the {(leftStick ? "left" : "right")} stick";
        PadName = pad.Name;
        StartResting();
        _lastProgress = DateTime.UtcNow;
        _engine.GamepadPaused = true;
        IsOpen = true;
        _timer.Start();
        try
        {
            var outcome = await done.Task.ConfigureAwait(true);
            if (outcome == StickSetupOutcome.Saved && _detector is { X: { } x, Y: { } y } d)
            {
                await SaveAsync(d.DeviceKey, PadName, x, y).ConfigureAwait(true);
            }
            return outcome;
        }
        finally
        {
            _timer.Stop();
            _engine.GamepadPaused = false;
            IsOpen = false;
            _done = null;
        }
    }

    [RelayCommand]
    public void Cancel() => _done?.TrySetResult(StickSetupOutcome.Cancelled);

    /// <summary>Starts the steps again (the Retry button).</summary>
    [RelayCommand]
    private void Restart()
    {
        if (_done is null) return;
        StartResting();
        _lastProgress = DateTime.UtcNow;
    }

    private void StartResting()
    {
        _detector = null;
        _lastValues = null;
        _stillTicks = 0;
        Problem = null;
        StepNumber = 0;
        Arrow = "";
        Instruction = "Let go of the stick…";
        Detail = "Leave every stick and trigger at rest for a moment.";
    }

    private void OnTick()
    {
        if (_done is null) return;
        var pad = _engine.GetGamepadAxes();
        if (pad is null)
        {
            _log.LogInformation("Stick set-up stopped: the gamepad disconnected.");
            _done.TrySetResult(StickSetupOutcome.Stopped);
            return;
        }
        if (DateTime.UtcNow - _lastProgress > s_idleTimeout)
        {
            _log.LogInformation("Stick set-up stopped: nothing moved for {Seconds} s.", s_idleTimeout.TotalSeconds);
            _done.TrySetResult(StickSetupOutcome.Stopped);
            return;
        }

        if (_detector is null)
        {
            // Wait until the pad is still, then take its resting values.
            bool still = _lastValues is not null && MaxChange(_lastValues, pad.Values) < StillDelta;
            _lastValues = pad.Values;
            _stillTicks = still ? _stillTicks + 1 : 0;
            if (_stillTicks < RestTicks) return;
            _detector = new StickAxisDetector(pad);
            PadName = pad.Name;
            ShowStep();
            return;
        }
        if (!string.Equals(pad.DeviceKey, _detector.DeviceKey, StringComparison.OrdinalIgnoreCase))
        {
            // Another pad became the active one: start over with it.
            StartResting();
            return;
        }

        var result = _detector.Feed(pad.Values);
        switch (result)
        {
            case StickDetectResult.Captured:
                _lastProgress = DateTime.UtcNow;
                ShowStep();
                break;
            case StickDetectResult.Retry:
                _lastProgress = DateTime.UtcNow;
                ShowStep();
                Problem = _detector.Problem;
                break;
            case StickDetectResult.Finished:
                _log.LogInformation("Stick set-up for {Pad} ({Key}), {Stick} stick: left/right = {X}, up/down = {Y}.",
                    pad.Name, pad.DeviceKey, _leftStick ? "left" : "right", _detector.X, _detector.Y);
                LastResult = Describe(_detector.X!, _detector.Y!);
                _done.TrySetResult(StickSetupOutcome.Saved);
                break;
            case StickDetectResult.NeedCentre:
                Detail = "Now let the stick go back to the middle.";
                break;
            default:
                var (axis, offset) = _detector.Strongest(pad.Values);
                Detail = axis == PadAxis.None || Math.Abs(offset) < 0.1f
                    ? "Push it all the way."
                    : $"Moving: {AxisName(axis)} ({Math.Min(100, (int)(Math.Abs(offset) * 100))} %)";
                break;
        }
    }

    private void ShowStep()
    {
        if (_detector is null) return;
        StepNumber = _detector.StepIndex + 1;
        (Instruction, Arrow) = _detector.Step switch
        {
            StickSetupStep.Right => ("Push the stick all the way right", "→"),
            StickSetupStep.Left => ("Push the stick all the way left", "←"),
            StickSetupStep.Up => ("Push the stick all the way up", "↑"),
            _ => ("Push the stick all the way down", "↓"),
        };
        Detail = _detector.StepIndex == 0 ? "Then let it go back to the middle." : "Let it go back to the middle first.";
        Problem = null;
    }

    private async Task SaveAsync(string key, string name, PadAxisBinding x, PadAxisBinding y)
    {
        await _settings.UpdateAsync(s =>
        {
            s.PadAxisLayouts ??= [];
            var layout = s.PadAxisLayouts.GetValueOrDefault(key)?.Clone() ?? new PadAxisLayout();
            layout.Name = name;
            if (_leftStick)
            {
                layout.LeftX = x;
                layout.LeftY = y;
            }
            else
            {
                layout.RightX = x;
                layout.RightY = y;
            }
            s.PadAxisLayouts[key] = layout;
        }).ConfigureAwait(true);
        _engine.SetPadAxisLayouts(_settings.Current.PadAxisLayouts);
    }

    /// <summary>Puts one stick of a gamepad model back on the automatic mapping.</summary>
    public async Task ResetAsync(string deviceKey, bool leftStick)
    {
        await _settings.UpdateAsync(s =>
        {
            if (s.PadAxisLayouts?.GetValueOrDefault(deviceKey)?.Clone() is not { } layout) return;
            if (leftStick) layout.LeftX = layout.LeftY = null;
            else layout.RightX = layout.RightY = null;
            if (layout.IsEmpty) s.PadAxisLayouts.Remove(deviceKey);
            else s.PadAxisLayouts[deviceKey] = layout;
        }).ConfigureAwait(true);
        _engine.SetPadAxisLayouts(_settings.Current.PadAxisLayouts);
    }

    private static float MaxChange(float[] a, float[] b)
    {
        float max = 0f;
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            if (float.IsNaN(a[i]) || float.IsNaN(b[i])) continue;
            max = Math.Max(max, Math.Abs(a[i] - b[i]));
        }
        return max;
    }

    public static string AxisName(PadAxis axis) => axis switch
    {
        PadAxis.None => "nothing",
        PadAxis.Slider => "Slider",
        PadAxis.Dial => "Dial",
        _ => $"{axis} axis",
    };

    /// <summary>"X axis and Y axis": the axes a stick reads (directions are handled, so they aren't shown).</summary>
    public static string Describe(PadAxisBinding x, PadAxisBinding y) => $"{AxisName(x.Axis)} and {AxisName(y.Axis)}";
}
