using JoyConEsp.Companion.Input.Mapping;
using JoyConEsp.Companion.Settings;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Input.Tests;

internal sealed class ManualClock : IClock
{
    public TimeSpan Now { get; set; }

    public void Advance(double ms) => Now += TimeSpan.FromMilliseconds(ms);
}

/// <summary>Drives an evaluator tick by tick (4 ms) with a fake clock.</summary>
internal sealed class Rig
{
    public Rig(MappingProfile profile)
    {
        Evaluator = new MappingEvaluator(profile);
    }

    public MappingEvaluator Evaluator { get; }
    public InputSnapshot Input { get; } = new();
    public TimeSpan Now { get; private set; } = TimeSpan.FromSeconds(10);
    public ControllerInput Last { get; private set; }
    public List<EngineAction> Actions { get; } = [];

    /// <summary>Runs one tick (advancing time first unless it's the first call) and clears per-tick data.</summary>
    public ControllerInput Tick(double ms = 4)
    {
        Now += TimeSpan.FromMilliseconds(ms);
        Input.Timestamp = Now;
        Last = Evaluator.Evaluate(Input, Now);
        Actions.AddRange(Evaluator.TriggeredActions);
        Input.ClearFrameData();
        return Last;
    }

    /// <summary>Runs ticks for <paramref name="durationMs"/>, calling <paramref name="each"/> after each one.</summary>
    public void Run(double durationMs, Action<ControllerInput>? each = null, double tickMs = 4)
    {
        int n = (int)Math.Round(durationMs / tickMs);
        for (int i = 0; i < n; i++)
        {
            var o = Tick(tickMs);
            each?.Invoke(o);
        }
    }

    public void Press(InputSource s) => Input.Press(s);

    public void Release(InputSource s) => Input.Release(s);
}

internal static class P
{
    public static MappingProfile Empty(Action<MappingProfile>? configure = null)
    {
        var p = new MappingProfile { Name = "Test", Mouse = new MouseMotionMapping { Target = MouseMotionTarget.None } };
        p.Gamepad.Enabled = false;
        configure?.Invoke(p);
        return p;
    }

    public static Binding Key(int vk, SwitchButton b, BindingMode mode = BindingMode.Hold, int turboHz = 10) =>
        new() { Source = InputSource.Key(vk), Target = BindingTarget.ForButton(b), Mode = mode, TurboHz = turboHz };

    public static Binding Stick(int vk, StickSide side, StickDirection dir) =>
        new() { Source = InputSource.Key(vk), Target = BindingTarget.ForStick(side, dir) };

    public static Binding Action(InputSource src, EngineAction a) =>
        new() { Source = src, Target = BindingTarget.ForAction(a) };

    public static Binding Macro(InputSource src, Guid id) =>
        new() { Source = src, Target = BindingTarget.ForMacro(id) };

    public static void Near(float expected, float actual, float tolerance = 1e-3f) =>
        Assert.True(MathF.Abs(expected - actual) <= tolerance, $"Expected {expected} ± {tolerance}, got {actual}");
}

internal sealed class TempAppPaths : IAppPaths, IDisposable
{
    public TempAppPaths()
    {
        DataDirectory = Path.Combine(Path.GetTempPath(), "JoyConEspInputTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DataDirectory);
    }

    public string DataDirectory { get; }
    public string ProfilesDirectory => Path.Combine(DataDirectory, "profiles");
    public string AmiiboDirectory => Path.Combine(DataDirectory, "amiibo");
    public string SettingsFile => Path.Combine(DataDirectory, "settings.json");
    public string LocalDirectory => Path.Combine(DataDirectory, "local");
    public string LogDirectory => Path.Combine(LocalDirectory, "logs");
    public string FirmwareCacheDirectory => Path.Combine(LocalDirectory, "firmware");
    public string BundledFirmwareDirectory => Path.Combine(DataDirectory, "bundled");

    public void Dispose()
    {
        try { Directory.Delete(DataDirectory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
