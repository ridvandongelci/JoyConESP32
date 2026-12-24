using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.ViewModels;

/// <summary>
/// The full-window "press the bottom face button…" overlay that finds each button's HID number on a
/// gamepad whose numbering the app guesses wrong, and saves it for that model
/// (<see cref="PadAxisLayout.Buttons"/>). Gamepads send nothing to the Switch while it is open.
/// </summary>
public sealed partial class ButtonSetupViewModel : ObservableObject
{
    private static readonly TimeSpan s_idleTimeout = TimeSpan.FromSeconds(30);

    private static readonly GamepadButton[] s_buttons =
    [
        GamepadButton.A, GamepadButton.B, GamepadButton.X, GamepadButton.Y,
        GamepadButton.LeftShoulder, GamepadButton.RightShoulder, GamepadButton.LeftTrigger, GamepadButton.RightTrigger,
        GamepadButton.Back, GamepadButton.Start, GamepadButton.Guide, GamepadButton.Share,
        GamepadButton.LeftThumb, GamepadButton.RightThumb,
    ];

    private static readonly GamepadButton[] s_dpad =
        [GamepadButton.DPadUp, GamepadButton.DPadDown, GamepadButton.DPadLeft, GamepadButton.DPadRight];

    private readonly IInputEngine _engine;
    private readonly ISettingsStore _settings;
    private readonly ILogger<ButtonSetupViewModel> _log;
    private readonly DispatcherTimer _timer;
    private TaskCompletionSource<StickSetupOutcome>? _done;
    private ButtonDetector? _detector;
    private string _deviceKey = "";
    private bool _hasHat;
    private DateTime _lastProgress;

    public ButtonSetupViewModel(IInputEngine engine, ISettingsStore settings, ILogger<ButtonSetupViewModel> log)
    {
        _engine = engine;
        _settings = settings;
        _log = log;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _timer.Tick += (_, _) => OnTick();
    }

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private string _padName = "";
    [ObservableProperty] private string _instruction = "";
    [ObservableProperty] private string _hint = "";
    [ObservableProperty] private string? _problem;
    [ObservableProperty] private string _stepText = "";

    /// <summary>How many buttons the last successful set-up found.</summary>
    public int LastFound { get; private set; }

    /// <summary>What a gamepad button is called in the set-up ("Home", "the bottom face button"…).</summary>
    public static (string Ask, string Hint) Describe(GamepadButton b) => b switch
    {
        GamepadButton.A => ("Press the bottom face button", "B on Switch controllers, A on Xbox, ✕ on PlayStation"),
        GamepadButton.B => ("Press the right face button", "A on Switch controllers, B on Xbox, ○ on PlayStation"),
        GamepadButton.X => ("Press the left face button", "Y on Switch controllers, X on Xbox, □ on PlayStation"),
        GamepadButton.Y => ("Press the top face button", "X on Switch controllers, Y on Xbox, △ on PlayStation"),
        GamepadButton.LeftShoulder => ("Press the left shoulder button", "L, LB or L1"),
        GamepadButton.RightShoulder => ("Press the right shoulder button", "R, RB or R1"),
        GamepadButton.LeftTrigger => ("Press the left trigger", "ZL, LT or L2"),
        GamepadButton.RightTrigger => ("Press the right trigger", "ZR, RT or R2"),
        GamepadButton.Back => ("Press Minus", "−, Select, Back, View or Share"),
        GamepadButton.Start => ("Press Plus", "+, Start, Menu or Options"),
        GamepadButton.Guide => ("Press Home", "The Home, Xbox or PS button in the middle"),
        GamepadButton.Share => ("Press Capture", "Capture, Share or the touchpad. Skip if your controller has none."),
        GamepadButton.LeftThumb => ("Press the left stick in", "Click it like a button (L3)"),
        GamepadButton.RightThumb => ("Press the right stick in", "Click it like a button (R3)"),
        GamepadButton.DPadUp => ("Press D-pad up", ""),
        GamepadButton.DPadDown => ("Press D-pad down", ""),
        GamepadButton.DPadLeft => ("Press D-pad left", ""),
        GamepadButton.DPadRight => ("Press D-pad right", ""),
        _ => ($"Press {b}", ""),
    };

    /// <summary>Short name of a gamepad button, for messages ("the bottom face button", "Home").</summary>
    public static string ShortName(GamepadButton b) => b switch
    {
        GamepadButton.A => "the bottom face button",
        GamepadButton.B => "the right face button",
        GamepadButton.X => "the left face button",
        GamepadButton.Y => "the top face button",
        GamepadButton.LeftShoulder => "the left shoulder button",
        GamepadButton.RightShoulder => "the right shoulder button",
        GamepadButton.LeftTrigger => "the left trigger",
        GamepadButton.RightTrigger => "the right trigger",
        GamepadButton.Back => "Minus",
        GamepadButton.Start => "Plus",
        GamepadButton.Guide => "Home",
        GamepadButton.Share => "Capture",
        GamepadButton.LeftThumb => "the left stick click",
        GamepadButton.RightThumb => "the right stick click",
        _ => b.ToString(),
    };

    /// <summary>Runs the set-up for the gamepad in use. Returns when saved, cancelled or stopped.</summary>
    public async Task<StickSetupOutcome> RunAsync()
    {
        Cancel();
        if (_engine.GetGamepadAxes() is not { KnownButtons: false } pad) return StickSetupOutcome.NoGamepad;

        var done = new TaskCompletionSource<StickSetupOutcome>();
        _done = done;
        _deviceKey = pad.DeviceKey;
        _hasHat = pad.HasHat;
        PadName = pad.Name;
        Start(pad.RawButtons);
        _engine.GamepadPaused = true;
        IsOpen = true;
        _timer.Start();
        try
        {
            var outcome = await done.Task.ConfigureAwait(true);
            if (outcome == StickSetupOutcome.Saved && _detector is { } d)
            {
                LastFound = d.Found.Count;
                await SaveAsync(_deviceKey, PadName, new Dictionary<GamepadButton, int>(d.Found)).ConfigureAwait(true);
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

    [RelayCommand]
    private void Restart()
    {
        if (_done is null) return;
        Start(_engine.GetGamepadAxes()?.RawButtons ?? 0);
    }

    [RelayCommand]
    private void Skip()
    {
        if (_done is null || _detector is null) return;
        _lastProgress = DateTime.UtcNow;
        if (_detector.Skip() == ButtonDetectResult.Finished) Finish();
        else ShowStep();
    }

    private void Start(ulong heldAtStart)
    {
        var steps = _hasHat ? s_buttons : [.. s_buttons, .. s_dpad];
        _detector = new ButtonDetector(steps, heldAtStart);
        _lastProgress = DateTime.UtcNow;
        ShowStep();
    }

    private void OnTick()
    {
        if (_done is null || _detector is null) return;
        var pad = _engine.GetGamepadAxes();
        if (pad is null || DateTime.UtcNow - _lastProgress > s_idleTimeout)
        {
            _log.LogInformation("Button set-up stopped: {Why}.", pad is null ? "the gamepad disconnected" : "nothing was pressed for 30 s");
            _done.TrySetResult(StickSetupOutcome.Stopped);
            return;
        }
        // Another pad became the active one (it was used); keep listening to the one being set up.
        if (!string.Equals(pad.DeviceKey, _deviceKey, StringComparison.OrdinalIgnoreCase)) return;

        switch (_detector.Feed(pad.RawButtons))
        {
            case ButtonDetectResult.Captured:
                _lastProgress = DateTime.UtcNow;
                ShowStep();
                break;
            case ButtonDetectResult.Retry:
                _lastProgress = DateTime.UtcNow;
                Problem = $"That button is already {ShortName(_detector.Duplicate!.Value)}. Press another one, or Skip.";
                break;
            case ButtonDetectResult.Finished:
                Finish();
                break;
        }
    }

    private void Finish()
    {
        _log.LogInformation("Button set-up for {Pad} ({Key}): {Buttons}.", PadName, _deviceKey,
            string.Join(", ", _detector!.Found.Select(kv => $"{kv.Key}={kv.Value}")));
        _done?.TrySetResult(StickSetupOutcome.Saved);
    }

    private void ShowStep()
    {
        if (_detector is null) return;
        (Instruction, Hint) = Describe(_detector.Step);
        StepText = $"Button {_detector.StepIndex + 1} of {_detector.Steps.Count}" +
                   (_hasHat ? " · the D-pad works already" : "") + " · the Switch gets no gamepad input until this closes";
        Problem = null;
    }

    private async Task SaveAsync(string key, string name, Dictionary<GamepadButton, int> buttons)
    {
        await _settings.UpdateAsync(s =>
        {
            s.PadAxisLayouts ??= [];
            var layout = s.PadAxisLayouts.GetValueOrDefault(key)?.Clone() ?? new PadAxisLayout();
            layout.Name = name;
            layout.Buttons = buttons;
            s.PadAxisLayouts[key] = layout;
        }).ConfigureAwait(true);
        _engine.SetPadAxisLayouts(_settings.Current.PadAxisLayouts);
    }

    /// <summary>Puts a gamepad model's buttons back on the automatic numbering.</summary>
    public async Task ResetAsync(string deviceKey)
    {
        await _settings.UpdateAsync(s =>
        {
            if (s.PadAxisLayouts?.GetValueOrDefault(deviceKey)?.Clone() is not { } layout) return;
            layout.Buttons = null;
            if (layout.IsEmpty) s.PadAxisLayouts.Remove(deviceKey);
            else s.PadAxisLayouts[deviceKey] = layout;
        }).ConfigureAwait(true);
        _engine.SetPadAxisLayouts(_settings.Current.PadAxisLayouts);
    }
}
