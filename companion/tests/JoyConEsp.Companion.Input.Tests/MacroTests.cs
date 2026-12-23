using JoyConEsp.Companion.Input.Mapping;
using JoyConEsp.Companion.Switch;
using VK = JoyConEsp.Companion.Input.VirtualKey;

namespace JoyConEsp.Companion.Input.Tests;

public class MacroTests
{
    private static MacroDefinition AThenPause(MacroPlayMode mode, int repeat = 1) => new()
    {
        Name = "Mash",
        PlayMode = mode,
        Repeat = repeat,
        Steps =
        [
            new MacroStep { Buttons = SwitchButton.A, DurationMs = 100 },
            new MacroStep { Buttons = SwitchButton.None, DurationMs = 100 },
        ],
    };

    private static (Rig rig, InputSource key) MacroRig(MacroDefinition macro, BindingMode mode = BindingMode.Hold)
    {
        var key = InputSource.Key(VK.M);
        var rig = new Rig(P.Empty(p =>
        {
            p.Macros.Add(macro);
            p.Bindings.Add(new Binding { Source = key, Target = BindingTarget.ForMacro(macro.Id), Mode = mode });
        }));
        return (rig, key);
    }

    /// <summary>Records, per 4 ms tick, whether A was pressed.</summary>
    private static List<bool> Trace(Rig rig, double ms)
    {
        var list = new List<bool>();
        rig.Run(ms, o => list.Add(o.Buttons.HasFlag(SwitchButton.A)));
        return list;
    }

    private static int PressedMs(List<bool> trace) => trace.Count(b => b) * 4;

    private static int Edges(List<bool> trace)
    {
        int n = 0;
        for (int i = 0; i < trace.Count; i++) if (trace[i] && (i == 0 || !trace[i - 1])) n++;
        return n;
    }

    [Fact]
    public void OncePlaysRepeatTimesThenStops()
    {
        var (rig, key) = MacroRig(AThenPause(MacroPlayMode.Once, repeat: 2));
        rig.Press(key);
        var first = rig.Tick();
        Assert.Equal(SwitchButton.A, first.Buttons);
        rig.Release(key); // Once doesn't need the key held
        var trace = Trace(rig, 600);
        trace.Insert(0, true);
        Assert.Equal(2, Edges(trace));
        Assert.Equal(200, PressedMs(trace));
        // Pressed during [0,100) and [200,300); finished at 400.
        Assert.True(trace[24]);
        Assert.False(trace[25]);
        Assert.True(trace[50]);
        Assert.False(trace[75]);
        Assert.False(rig.Evaluator.Macros.AnyRunning);
    }

    [Fact]
    public void WhileHeldLoopsUntilReleasedAndStopsImmediately()
    {
        var (rig, key) = MacroRig(AThenPause(MacroPlayMode.WhileHeld));
        rig.Press(key);
        var trace = Trace(rig, 500); // 2.5 loops
        Assert.Equal(3, Edges(trace));
        Assert.True(rig.Evaluator.Macros.AnyRunning);
        rig.Release(key);
        Assert.Equal(SwitchButton.None, rig.Tick().Buttons);
        Assert.False(rig.Evaluator.Macros.AnyRunning);
    }

    [Fact]
    public void WhileHeldReleasedMidPressStopsAtOnce()
    {
        var (rig, key) = MacroRig(AThenPause(MacroPlayMode.WhileHeld));
        rig.Press(key);
        rig.Run(40);
        Assert.Equal(SwitchButton.A, rig.Last.Buttons);
        rig.Release(key);
        Assert.Equal(SwitchButton.None, rig.Tick().Buttons);
    }

    [Fact]
    public void ToggleStartsOnFirstPressStopsOnSecond()
    {
        var (rig, key) = MacroRig(AThenPause(MacroPlayMode.Toggle));
        rig.Press(key);
        rig.Tick();
        rig.Release(key);
        var trace = Trace(rig, 796);
        Assert.Equal(4, Edges(trace)); // 4 loops in 800 ms
        Assert.True(rig.Evaluator.Macros.AnyRunning);
        rig.Press(key);
        rig.Tick();
        Assert.False(rig.Evaluator.Macros.AnyRunning);
        rig.Release(key);
        Assert.True(Trace(rig, 300).All(b => !b));
    }

    [Fact]
    public void SeveralMacrosRunTogether()
    {
        var a = new MacroDefinition { Steps = [new MacroStep { Buttons = SwitchButton.A, DurationMs = 200 }] };
        var b = new MacroDefinition { Steps = [new MacroStep { Buttons = SwitchButton.B, LeftStick = new StickVector(1, 0), DurationMs = 200 }] };
        var rig = new Rig(P.Empty(p =>
        {
            p.Macros.Add(a);
            p.Macros.Add(b);
            p.Bindings.Add(P.Macro(InputSource.Key(VK.D1), a.Id));
            p.Bindings.Add(P.Macro(InputSource.Key(VK.D2), b.Id));
        }));
        rig.Press(InputSource.Key(VK.D1));
        rig.Press(InputSource.Key(VK.D2));
        var o = rig.Tick();
        Assert.Equal(SwitchButton.A | SwitchButton.B, o.Buttons);
        Assert.Equal(new StickVector(1, 0), o.LeftStick);
    }

    [Fact]
    public void PlayerStepLookupAndPlayOnce()
    {
        var player = new MacroPlayer();
        var def = new MacroDefinition
        {
            PlayMode = MacroPlayMode.WhileHeld,
            Steps =
            [
                new MacroStep { Buttons = SwitchButton.A, DurationMs = 10 },
                new MacroStep { Buttons = SwitchButton.B, DurationMs = 20 },
                new MacroStep { Buttons = SwitchButton.X, DurationMs = 30 },
            ],
        };
        player.Load([def]);
        var t0 = TimeSpan.FromSeconds(1);
        player.PlayOnce(player.IndexOf(def.Id), t0); // one pass for loop modes
        Assert.Equal(SwitchButton.A, player.Update(t0).Buttons);
        Assert.Equal(SwitchButton.A, player.Update(t0 + TimeSpan.FromMilliseconds(9.9)).Buttons);
        Assert.Equal(SwitchButton.B, player.Update(t0 + TimeSpan.FromMilliseconds(10)).Buttons);
        Assert.Equal(SwitchButton.X, player.Update(t0 + TimeSpan.FromMilliseconds(30)).Buttons);
        Assert.Equal(SwitchButton.X, player.Update(t0 + TimeSpan.FromMilliseconds(59)).Buttons);
        Assert.True(player.Update(t0 + TimeSpan.FromMilliseconds(60)).IsEmpty);
        Assert.False(player.AnyRunning);
    }

    [Fact]
    public void EmptyMacroNeverRuns()
    {
        var player = new MacroPlayer();
        var def = new MacroDefinition();
        player.Load([def]);
        player.Play(0, TimeSpan.Zero, 1);
        Assert.False(player.AnyRunning);
    }

    [Fact]
    public void RecorderBuildsStepsWithDurations()
    {
        var rec = new MacroRecorder();
        var t = TimeSpan.FromSeconds(5);
        rec.Start(t);
        TimeSpan At(int ms) => t + TimeSpan.FromMilliseconds(ms);

        rec.Sample(ControllerInput.Neutral, At(0));
        rec.Sample(ControllerInput.Neutral, At(500));                                       // idle before the first press: dropped
        rec.Sample(new ControllerInput(SwitchButton.A, default, default), At(1000));
        rec.Sample(new ControllerInput(SwitchButton.A, default, default), At(1100));          // unchanged
        rec.Sample(new ControllerInput(SwitchButton.A | SwitchButton.B, default, default), At(1200));
        rec.Sample(ControllerInput.Neutral, At(1204));                                        // 4 ms → rounded up to 10
        rec.Sample(new ControllerInput(SwitchButton.None, new StickVector(0.5034f, 0.004f), default), At(1300));
        rec.Sample(new ControllerInput(SwitchButton.None, new StickVector(0.5021f, 0.001f), default), At(1350)); // same after quantising
        rec.Sample(ControllerInput.Neutral, At(1400));
        var steps = rec.Stop(At(3000));                                                       // trailing idle: dropped

        Assert.False(rec.IsRecording);
        Assert.Equal(4, steps.Count);
        Assert.Equal(SwitchButton.A, steps[0].Buttons);
        Assert.Equal(200, steps[0].DurationMs);
        Assert.Equal(SwitchButton.A | SwitchButton.B, steps[1].Buttons);
        Assert.Equal(MacroRecorder.MinStepMs, steps[1].DurationMs);
        Assert.Equal(SwitchButton.None, steps[2].Buttons);
        Assert.Null(steps[2].LeftStick);
        Assert.Equal(96, steps[2].DurationMs);
        Assert.Equal(new StickVector(0.5f, 0f), steps[3].LeftStick);
        Assert.Equal(100, steps[3].DurationMs);
        Assert.Null(steps[3].RightStick);
    }

    [Fact]
    public void RecorderDropsTrailingNeutralAndSplitsLongSteps()
    {
        var rec = new MacroRecorder();
        var t = TimeSpan.Zero;
        rec.Start(t);
        rec.Sample(new ControllerInput(SwitchButton.ZR, default, default), t);
        rec.Sample(ControllerInput.Neutral, t + TimeSpan.FromMilliseconds(130_005));
        var steps = rec.Stop(t + TimeSpan.FromSeconds(200));
        Assert.Equal([60_000, 60_000, 10_005], steps.Select(s => s.DurationMs));
        Assert.All(steps, s => Assert.Equal(SwitchButton.ZR, s.Buttons));
    }

    [Fact]
    public void RecorderStopWhileHoldingClosesTheLastStep()
    {
        var rec = new MacroRecorder();
        rec.Start(TimeSpan.Zero);
        rec.Sample(new ControllerInput(SwitchButton.Y, default, default), TimeSpan.FromMilliseconds(50));
        var steps = rec.Stop(TimeSpan.FromMilliseconds(250));
        var step = Assert.Single(steps);
        Assert.Equal(200, step.DurationMs);
    }

    [Fact]
    public void RecordedMacroPlaysBackTheSameSequence()
    {
        var rec = new MacroRecorder();
        rec.Start(TimeSpan.Zero);
        rec.Sample(new ControllerInput(SwitchButton.A, default, default), TimeSpan.FromMilliseconds(100));
        rec.Sample(ControllerInput.Neutral, TimeSpan.FromMilliseconds(200));
        rec.Sample(new ControllerInput(SwitchButton.B, default, default), TimeSpan.FromMilliseconds(300));
        var steps = rec.Stop(TimeSpan.FromMilliseconds(400));

        var player = new MacroPlayer();
        var def = new MacroDefinition { Steps = [.. steps] };
        player.Load([def]);
        player.Play(0, TimeSpan.Zero, 1);
        Assert.Equal(SwitchButton.A, player.Update(TimeSpan.FromMilliseconds(50)).Buttons);
        Assert.Equal(SwitchButton.None, player.Update(TimeSpan.FromMilliseconds(150)).Buttons);
        Assert.Equal(SwitchButton.B, player.Update(TimeSpan.FromMilliseconds(250)).Buttons);
        Assert.True(player.Update(TimeSpan.FromMilliseconds(300)).IsEmpty);
    }
}
