using JoyConEsp.Companion.Input.Mapping;
using JoyConEsp.Companion.Switch;
using VK = JoyConEsp.Companion.Input.VirtualKey;

namespace JoyConEsp.Companion.Input.Tests;

public class EvaluatorTests
{
    [Fact]
    public void SingleKeyPressesButtonWhileHeld()
    {
        var rig = new Rig(P.Empty(p => p.Bindings.Add(P.Key(VK.Space, SwitchButton.B))));
        Assert.Equal(SwitchButton.None, rig.Tick().Buttons);
        rig.Press(InputSource.Key(VK.Space));
        Assert.Equal(SwitchButton.B, rig.Tick().Buttons);
        Assert.Equal(SwitchButton.B, rig.Tick().Buttons);
        rig.Release(InputSource.Key(VK.Space));
        Assert.True(rig.Tick().IsNeutral);
    }

    [Fact]
    public void GenericModifierBindingMatchesEitherSide()
    {
        var rig = new Rig(P.Empty(p => p.Bindings.Add(P.Key(VK.Shift, SwitchButton.L))));
        rig.Press(InputSource.Key(VK.RightShift));
        Assert.Equal(SwitchButton.L, rig.Tick().Buttons);
    }

    [Fact]
    public void SeveralBindingsOnOneTargetAreOred()
    {
        var rig = new Rig(P.Empty(p =>
        {
            p.Bindings.Add(P.Key(VK.R, SwitchButton.X));
            p.Bindings.Add(P.Key(VK.Tab, SwitchButton.X));
            p.Bindings.Add(P.Key(VK.E, SwitchButton.A));
        }));
        rig.Press(InputSource.Key(VK.R));
        rig.Press(InputSource.Key(VK.Tab));
        rig.Press(InputSource.Key(VK.E));
        Assert.Equal(SwitchButton.X | SwitchButton.A, rig.Tick().Buttons);
        rig.Release(InputSource.Key(VK.R));
        Assert.Equal(SwitchButton.X | SwitchButton.A, rig.Tick().Buttons);
    }

    [Fact]
    public void ToggleFlipsOnPressEdgesOnly()
    {
        var rig = new Rig(P.Empty(p => p.Bindings.Add(P.Key(VK.C, SwitchButton.ZL, BindingMode.Toggle))));
        var key = InputSource.Key(VK.C);
        rig.Press(key);
        Assert.Equal(SwitchButton.ZL, rig.Tick().Buttons);
        Assert.Equal(SwitchButton.ZL, rig.Tick().Buttons); // still held: no new edge
        rig.Release(key);
        Assert.Equal(SwitchButton.ZL, rig.Tick().Buttons); // stays on
        rig.Press(key);
        Assert.Equal(SwitchButton.None, rig.Tick().Buttons);
        rig.Release(key);
        Assert.Equal(SwitchButton.None, rig.Tick().Buttons);
    }

    [Fact]
    public void TurboAt10HzGivesTenPressesPerSecondWithHalfDuty()
    {
        var rig = new Rig(P.Empty(p => p.Bindings.Add(P.Key(VK.A, SwitchButton.A, BindingMode.Turbo, 10))));
        rig.Press(InputSource.Key(VK.A));
        int presses = 0, pressedTicks = 0;
        bool prev = false;
        bool first = true;
        rig.Run(1000, o =>
        {
            bool on = o.Buttons.HasFlag(SwitchButton.A);
            if (first) { Assert.True(on); first = false; } // phase starts pressed
            if (on && !prev) presses++;
            if (on) pressedTicks++;
            prev = on;
        });
        Assert.Equal(10, presses);
        // 50 % duty: [0, 50) ms of each 100 ms period, sampled every 4 ms → 13 of 25 ticks.
        Assert.Equal(130, pressedTicks);
        rig.Release(InputSource.Key(VK.A));
        Assert.Equal(SwitchButton.None, rig.Tick().Buttons);
    }

    [Fact]
    public void TurboRestartsPhaseOnEachPress()
    {
        var rig = new Rig(P.Empty(p => p.Bindings.Add(P.Key(VK.A, SwitchButton.A, BindingMode.Turbo, 5))));
        var key = InputSource.Key(VK.A);
        rig.Press(key);
        rig.Run(120); // 200 ms period: now in the released half
        Assert.False(rig.Last.Buttons.HasFlag(SwitchButton.A));
        rig.Release(key);
        rig.Tick();
        rig.Press(key);
        Assert.True(rig.Tick().Buttons.HasFlag(SwitchButton.A));
    }

    [Theory]
    [InlineData(true, 0.70710677f)]
    [InlineData(false, 1f)]
    public void KeyboardDiagonals(bool normalize, float expected)
    {
        var rig = new Rig(P.Empty(p =>
        {
            p.Sticks.NormalizeDiagonals = normalize;
            p.Bindings.Add(P.Stick(VK.W, StickSide.Left, StickDirection.Up));
            p.Bindings.Add(P.Stick(VK.D, StickSide.Left, StickDirection.Right));
        }));
        rig.Press(InputSource.Key(VK.W));
        rig.Press(InputSource.Key(VK.D));
        var o = rig.Tick();
        P.Near(expected, o.LeftStick.X);
        P.Near(expected, o.LeftStick.Y);
        Assert.Equal(StickVector.Center, o.RightStick);
    }

    [Fact]
    public void OppositeKeysCancel()
    {
        var rig = new Rig(P.Empty(p =>
        {
            p.Bindings.Add(P.Stick(VK.A, StickSide.Right, StickDirection.Left));
            p.Bindings.Add(P.Stick(VK.D, StickSide.Right, StickDirection.Right));
            p.Bindings.Add(P.Stick(VK.W, StickSide.Right, StickDirection.Up));
        }));
        rig.Press(InputSource.Key(VK.A));
        rig.Press(InputSource.Key(VK.D));
        Assert.Equal(StickVector.Center, rig.Tick().RightStick);
        rig.Press(InputSource.Key(VK.W));
        Assert.Equal(new StickVector(0, 1), rig.Tick().RightStick); // not a diagonal: x cancelled
    }

    [Fact]
    public void StickModifierScalesMagnitude()
    {
        var rig = new Rig(P.Empty(p =>
        {
            p.Sticks.ModifierScale = 0.4f;
            p.Bindings.Add(P.Stick(VK.W, StickSide.Left, StickDirection.Up));
            p.Bindings.Add(P.Stick(VK.D, StickSide.Left, StickDirection.Right));
            p.Bindings.Add(P.Action(InputSource.Key(VK.LeftAlt), EngineAction.StickModifier));
        }));
        rig.Press(InputSource.Key(VK.W));
        rig.Press(InputSource.Key(VK.LeftAlt));
        var o = rig.Tick();
        P.Near(0.4f, o.LeftStick.Y);
        Assert.True(rig.Evaluator.StickModifierActive);
        Assert.Empty(rig.Actions); // StickModifier is a held state, not an action event
        rig.Press(InputSource.Key(VK.D));
        P.Near(0.4f, rig.Tick().LeftStick.Magnitude);
        rig.Release(InputSource.Key(VK.LeftAlt));
        P.Near(1f, rig.Tick().LeftStick.Magnitude);
    }

    [Fact]
    public void RampReachesFullTiltAfterRampMs()
    {
        var rig = new Rig(P.Empty(p =>
        {
            p.Sticks.RampMs = 100;
            p.Bindings.Add(P.Stick(VK.W, StickSide.Left, StickDirection.Up));
        }));
        rig.Tick();
        rig.Press(InputSource.Key(VK.W));
        P.Near(0.04f, rig.Tick().LeftStick.Y);
        rig.Run(48); // 13 ticks total = 52 ms
        P.Near(0.52f, rig.Last.LeftStick.Y);
        rig.Run(48);
        P.Near(1f, rig.Last.LeftStick.Y);
        rig.Run(40);
        P.Near(1f, rig.Last.LeftStick.Y);
        rig.Release(InputSource.Key(VK.W));
        Assert.Equal(StickVector.Center, rig.Tick().LeftStick);
        rig.Press(InputSource.Key(VK.W));
        P.Near(0.04f, rig.Tick().LeftStick.Y); // ramps again from zero
    }

    [Fact]
    public void WheelNotchIsA60MsPress()
    {
        var rig = new Rig(P.Empty(p => p.Bindings.Add(new Binding
        {
            Source = InputSource.Wheel(WheelDirection.Up),
            Target = BindingTarget.ForButton(SwitchButton.Up),
        })));
        rig.Tick();
        rig.Input.AddWheelNotches(WheelDirection.Up, 1);
        int pressedMs = 0;
        rig.Tick();
        if (rig.Last.Buttons == SwitchButton.Up) pressedMs += 4;
        rig.Run(200, o => { if (o.Buttons == SwitchButton.Up) pressedMs += 4; });
        Assert.Equal(60, pressedMs);
    }

    [Fact]
    public void QueuedWheelNotchesBecomeSeparatePresses()
    {
        var rig = new Rig(P.Empty(p => p.Bindings.Add(new Binding
        {
            Source = InputSource.Wheel(WheelDirection.Down),
            Target = BindingTarget.ForButton(SwitchButton.Down),
        })));
        rig.Input.AddWheelNotches(WheelDirection.Down, 3);
        int edges = 0;
        bool prev = false;
        rig.Run(400, o =>
        {
            bool on = o.Buttons == SwitchButton.Down;
            if (on && !prev) edges++;
            prev = on;
        });
        Assert.Equal(3, edges);
    }

    [Fact]
    public void ActionsAreReportedOnPressEdge()
    {
        var rig = new Rig(P.Empty(p => p.Bindings.Add(P.Action(InputSource.Key(VK.F5), EngineAction.NextProfile))));
        var key = InputSource.Key(VK.F5);
        rig.Press(key);
        rig.Tick();
        rig.Tick();
        rig.Tick();
        Assert.Equal([EngineAction.NextProfile], rig.Actions);
        rig.Release(key);
        rig.Tick();
        rig.Press(key);
        rig.Tick();
        Assert.Equal(2, rig.Actions.Count);
    }

    [Fact]
    public void ReleaseAllClearsTogglesAndMacros()
    {
        var macro = new MacroDefinition { PlayMode = MacroPlayMode.Toggle, Steps = [new MacroStep { Buttons = SwitchButton.A, DurationMs = 100 }] };
        var rig = new Rig(P.Empty(p =>
        {
            p.Macros.Add(macro);
            p.Bindings.Add(P.Key(VK.C, SwitchButton.ZL, BindingMode.Toggle));
            p.Bindings.Add(P.Macro(InputSource.Key(VK.M), macro.Id));
            p.Bindings.Add(P.Action(InputSource.Key(VK.F12), EngineAction.ReleaseAll));
        }));
        rig.Press(InputSource.Key(VK.C));
        rig.Press(InputSource.Key(VK.M));
        rig.Tick();
        rig.Release(InputSource.Key(VK.C));
        rig.Release(InputSource.Key(VK.M));
        Assert.Equal(SwitchButton.ZL | SwitchButton.A, rig.Tick().Buttons);

        rig.Press(InputSource.Key(VK.F12));
        Assert.Equal(SwitchButton.None, rig.Tick().Buttons);
        Assert.Contains(EngineAction.ReleaseAll, rig.Actions);
        Assert.False(rig.Evaluator.Macros.AnyRunning);
        rig.Release(InputSource.Key(VK.F12));
        Assert.Equal(SwitchButton.None, rig.Tick().Buttons);
    }

    [Fact]
    public void SetProfileLatchesKeysHeldDuringTheSwitch()
    {
        var rig = new Rig(P.Empty(p => p.Bindings.Add(P.Action(InputSource.Key(VK.F2), EngineAction.NextProfile))));
        rig.Press(InputSource.Key(VK.F2));
        rig.Tick();
        rig.Evaluator.SetProfile(P.Empty(p => p.Bindings.Add(P.Key(VK.F2, SwitchButton.Home))));
        Assert.Equal(SwitchButton.None, rig.Tick().Buttons); // still held from the old profile: ignored
        rig.Release(InputSource.Key(VK.F2));
        rig.Tick();
        rig.Press(InputSource.Key(VK.F2));
        Assert.Equal(SwitchButton.Home, rig.Tick().Buttons);
    }

    [Fact]
    public void EvaluatorTakesAPrivateCopyOfTheProfile()
    {
        var profile = P.Empty(p => p.Bindings.Add(P.Key(VK.Space, SwitchButton.B)));
        var rig = new Rig(profile);
        profile.Bindings.Clear();
        rig.Press(InputSource.Key(VK.Space));
        Assert.Equal(SwitchButton.B, rig.Tick().Buttons);
    }

    [Fact]
    public void LockedMacrosDoNotPlayAndReportTheBlockedPress()
    {
        var macro = new MacroDefinition { Steps = [new MacroStep { Buttons = SwitchButton.A, DurationMs = 100 }] };
        var rig = new Rig(P.Empty(p =>
        {
            p.Macros.Add(macro);
            p.Bindings.Add(P.Macro(InputSource.Key(VK.M), macro.Id));
        }));
        rig.Evaluator.MacrosAllowed = false;

        rig.Press(InputSource.Key(VK.M));
        Assert.True(rig.Tick().IsNeutral);
        Assert.True(rig.Evaluator.MacroBlocked);
        Assert.False(rig.Evaluator.Macros.AnyRunning);

        rig.Tick();
        Assert.False(rig.Evaluator.MacroBlocked); // reported once per press, not every tick
        rig.Release(InputSource.Key(VK.M));
        rig.Tick();

        rig.Evaluator.MacrosAllowed = true;
        rig.Press(InputSource.Key(VK.M));
        Assert.Equal(SwitchButton.A, rig.Tick().Buttons);
        Assert.False(rig.Evaluator.MacroBlocked);
    }

    [Fact]
    public void BindingToUnknownMacroIsIgnored()
    {
        var rig = new Rig(P.Empty(p => p.Bindings.Add(P.Macro(InputSource.Key(VK.M), Guid.NewGuid()))));
        rig.Press(InputSource.Key(VK.M));
        Assert.True(rig.Tick().IsNeutral);
    }
}
