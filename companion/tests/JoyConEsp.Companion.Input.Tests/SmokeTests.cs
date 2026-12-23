using JoyConEsp.Companion.Input.Profiles;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;

namespace JoyConEsp.Companion.Input.Tests;

/// <summary>Runs only when JOYCONESP_INPUT_SMOKE=1: it installs a (pass-through) global keyboard hook for about a second.</summary>
public sealed class SmokeFactAttribute : FactAttribute
{
    public SmokeFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("JOYCONESP_INPUT_SMOKE") != "1")
            Skip = "Manual smoke check: set JOYCONESP_INPUT_SMOKE=1 to run (starts the real capture thread for ~1 s, capture stays Off).";
    }
}

public class SmokeTests(ITestOutputHelper output)
{
    private sealed class XunitLogger<T>(ITestOutputHelper output) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            try { output.WriteLine($"[{logLevel}] {formatter(state, exception)}{(exception is null ? "" : " " + exception.Message)}"); }
            catch (InvalidOperationException) { /* test already finished */ }
        }
    }

    [SmokeFact]
    public void EngineStartsAndStopsCleanlyWithoutCapturing()
    {
        var engine = new InputEngine(new XunitLogger<InputEngine>(output));
        int inputEvents = 0, stateEvents = 0;
        engine.InputChanged += (_, _) => inputEvents++;
        engine.CaptureStateChanged += (_, _) => stateEvents++;
        engine.SetProfile(BuiltInProfiles.Gamepad()); // no mouse lock even if capture were on
        engine.Start();
        try
        {
            Assert.True(engine.Host.IsRunning, "capture thread/window running");
            Assert.True(engine.Host.KeyboardHookInstalled, "keyboard hook installed");
            Assert.False(engine.Host.MouseHookInstalled, "mouse hook only while capturing");
            Assert.False(engine.Host.IsCursorLocked);
            Assert.Equal(CaptureState.Off, engine.CaptureState);
            Assert.False(engine.CaptureEnabled);

            long before = engine.TickCount;
            Thread.Sleep(1000);
            long ticks = engine.TickCount - before;
            output.WriteLine($"Ticks in 1 s: {ticks} (high-resolution timer: {engine.UsesHighResolutionTimer}); pads: {engine.GetGamepads().Count}; InputChanged: {inputEvents}");
            Assert.InRange(ticks, 200, 260);
            Assert.False(engine.Host.IsCursorLocked);
        }
        finally
        {
            engine.Dispose();
        }
        Assert.False(engine.Host.IsRunning, "capture thread stopped");
        Assert.False(engine.Host.KeyboardHookInstalled, "keyboard hook removed");
        Assert.False(engine.Host.MouseHookInstalled);
        Assert.False(engine.Host.IsCursorLocked);
        Assert.Equal(0, stateEvents);

        // A second engine can start after the first is disposed (the per-process slot is released).
        using var second = new InputEngine();
        second.Start();
        Assert.True(second.Host.KeyboardHookInstalled);
    }
}
