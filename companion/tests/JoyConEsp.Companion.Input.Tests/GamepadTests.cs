using JoyConEsp.Companion.Input.Mapping;
using JoyConEsp.Companion.Input.Platform.XInput;
using JoyConEsp.Companion.Switch;
using VK = JoyConEsp.Companion.Input.VirtualKey;

namespace JoyConEsp.Companion.Input.Tests;

public class GamepadTests
{
    private static Rig PadRig(Action<MappingProfile>? configure = null) => new(P.Empty(p =>
    {
        p.Gamepad = new GamepadSettings { Enabled = true, StickDeadzone = 0.2f, TriggerThreshold = 0.35f, MatchButtonPositions = true };
        configure?.Invoke(p);
    }));

    private static void SetPad(Rig rig, Func<GamepadState, GamepadState> change)
    {
        var pad = rig.Input.Gamepad;
        pad.Connected = true;
        rig.Input.Gamepad = change(pad);
    }

    [Theory]
    [InlineData(0.1f, 0f, 0f, 0f)]    // inside the deadzone
    [InlineData(0.2f, 0f, 0f, 0f)]    // on the edge
    [InlineData(0.6f, 0f, 0.5f, 0f)]  // (0.6 − 0.2) / 0.8
    [InlineData(1f, 0f, 1f, 0f)]
    [InlineData(0f, -1f, 0f, -1f)]
    public void RadialDeadzoneAndRescale(float x, float y, float ex, float ey)
    {
        var rig = PadRig();
        SetPad(rig, p => { p.LeftX = x; p.LeftY = y; p.RightX = x; p.RightY = y; return p; });
        var o = rig.Tick();
        P.Near(ex, o.LeftStick.X);
        P.Near(ey, o.LeftStick.Y);
        P.Near(ex, o.RightStick.X);
        P.Near(ey, o.RightStick.Y);
    }

    [Fact]
    public void RadialDeadzoneKeepsDirection()
    {
        var v = MappingEvaluator.ApplyRadialDeadzone(0.3f, 0.4f, 0.1f); // magnitude 0.5
        P.Near(0.6f, v.X / v.Magnitude);
        P.Near(0.8f, v.Y / v.Magnitude);
        P.Near((0.5f - 0.1f) / 0.9f, v.Magnitude);
    }

    [Fact]
    public void TriggersPastThresholdPressZlZr()
    {
        var rig = PadRig();
        SetPad(rig, p => { p.LeftTrigger = 0.3f; p.RightTrigger = 0.3f; return p; });
        Assert.Equal(SwitchButton.None, rig.Tick().Buttons);
        SetPad(rig, p => { p.LeftTrigger = 0.4f; return p; });
        Assert.Equal(SwitchButton.ZL, rig.Tick().Buttons);
        SetPad(rig, p => { p.RightTrigger = 1f; return p; });
        Assert.Equal(SwitchButton.ZL | SwitchButton.ZR, rig.Tick().Buttons);
    }

    [Theory]
    [InlineData(GamepadButton.A, SwitchButton.B, SwitchButton.A)]
    [InlineData(GamepadButton.B, SwitchButton.A, SwitchButton.B)]
    [InlineData(GamepadButton.X, SwitchButton.Y, SwitchButton.X)]
    [InlineData(GamepadButton.Y, SwitchButton.X, SwitchButton.Y)]
    [InlineData(GamepadButton.LeftShoulder, SwitchButton.L, SwitchButton.L)]
    [InlineData(GamepadButton.RightShoulder, SwitchButton.R, SwitchButton.R)]
    [InlineData(GamepadButton.Back, SwitchButton.Minus, SwitchButton.Minus)]
    [InlineData(GamepadButton.Start, SwitchButton.Plus, SwitchButton.Plus)]
    [InlineData(GamepadButton.Guide, SwitchButton.Home, SwitchButton.Home)]
    [InlineData(GamepadButton.LeftThumb, SwitchButton.LeftStick, SwitchButton.LeftStick)]
    [InlineData(GamepadButton.RightThumb, SwitchButton.RightStick, SwitchButton.RightStick)]
    [InlineData(GamepadButton.DPadUp, SwitchButton.Up, SwitchButton.Up)]
    [InlineData(GamepadButton.DPadDown, SwitchButton.Down, SwitchButton.Down)]
    [InlineData(GamepadButton.DPadLeft, SwitchButton.Left, SwitchButton.Left)]
    [InlineData(GamepadButton.DPadRight, SwitchButton.Right, SwitchButton.Right)]
    [InlineData(GamepadButton.Share, SwitchButton.Capture, SwitchButton.Capture)]
    public void ButtonsByPositionAndByLetter(GamepadButton pad, SwitchButton byPosition, SwitchButton byLetter)
    {
        var rigPos = PadRig(p => p.Gamepad.MatchButtonPositions = true);
        rigPos.Press(InputSource.Pad(pad));
        Assert.Equal(byPosition, rigPos.Tick().Buttons);

        var rigLetter = PadRig(p => p.Gamepad.MatchButtonPositions = false);
        rigLetter.Press(InputSource.Pad(pad));
        Assert.Equal(byLetter, rigLetter.Tick().Buttons);
    }

    [Fact]
    public void NintendoPadsAlwaysMapByPosition()
    {
        // A Switch Pro Controller's bottom button (B) arrives as the Xbox bottom button: it must stay B
        // even with "match positions" off, which only exists for Xbox pads' swapped labels.
        var rig = PadRig(p => p.Gamepad.MatchButtonPositions = false);
        SetPad(rig, p => { p.NintendoLayout = true; p.Buttons = GamepadState.Bit(GamepadButton.A); return p; });
        Assert.Equal(SwitchButton.B, rig.Tick().Buttons);
    }

    [Fact]
    public void BackStartChordIsNotSpecial()
    {
        var rig = PadRig();
        rig.Press(InputSource.Pad(GamepadButton.Back));
        rig.Press(InputSource.Pad(GamepadButton.Start));
        Assert.Equal(SwitchButton.Minus | SwitchButton.Plus, rig.Tick().Buttons);
        Assert.Empty(rig.Actions);
    }

    [Fact]
    public void PassthroughDisabledIgnoresPadButExplicitBindingsWork()
    {
        var rig = PadRig(p =>
        {
            p.Gamepad.Enabled = false;
            p.Bindings.Add(new Binding { Source = InputSource.Pad(GamepadButton.Y), Target = BindingTarget.ForButton(SwitchButton.Capture) });
            p.Bindings.Add(new Binding { Source = InputSource.Pad(GamepadButton.RightTrigger), Target = BindingTarget.ForButton(SwitchButton.R) });
        });
        rig.Press(InputSource.Pad(GamepadButton.A));
        SetPad(rig, p => { p.LeftX = 1; return p; });
        Assert.True(rig.Tick().IsNeutral);
        rig.Press(InputSource.Pad(GamepadButton.Y));
        Assert.Equal(SwitchButton.Capture, rig.Tick().Buttons);
        SetPad(rig, p => { p.RightTrigger = 0.9f; return p; });
        Assert.Equal(SwitchButton.Capture | SwitchButton.R, rig.Tick().Buttons);
    }

    [Fact]
    public void ExplicitBindingsReplaceThePassthroughButton()
    {
        var rig = PadRig(p => p.Bindings.Add(new Binding
        {
            Source = InputSource.Pad(GamepadButton.LeftShoulder),
            Target = BindingTarget.ForButton(SwitchButton.Capture),
        }));
        rig.Press(InputSource.Pad(GamepadButton.LeftShoulder));
        rig.Press(InputSource.Pad(GamepadButton.RightShoulder));
        Assert.Equal(SwitchButton.Capture | SwitchButton.R, rig.Tick().Buttons);
    }

    [Fact]
    public void DisconnectedPadIsIgnored()
    {
        var rig = PadRig();
        rig.Input.Gamepad = new GamepadState { Connected = false, Buttons = GamepadState.Bit(GamepadButton.A), LeftX = 1 };
        Assert.True(rig.Tick().IsNeutral);
    }

    [Fact]
    public void MergeButtonsAreOredAndBiggerStickWins()
    {
        var rig = PadRig(p =>
        {
            p.Sticks.ModifierScale = 0.5f;
            p.Bindings.Add(P.Key(VK.E, SwitchButton.A));
            p.Bindings.Add(P.Stick(VK.W, StickSide.Left, StickDirection.Up));
            p.Bindings.Add(P.Action(InputSource.Key(VK.LeftAlt), EngineAction.StickModifier));
        });
        rig.Press(InputSource.Key(VK.E));
        rig.Press(InputSource.Pad(GamepadButton.A)); // Switch B by position
        rig.Press(InputSource.Key(VK.W));
        rig.Press(InputSource.Key(VK.LeftAlt));      // keys: (0, 0.5)
        SetPad(rig, p => { p.LeftX = 0.9f; return p; }); // pad: (0.875, 0)
        var o = rig.Tick();
        Assert.Equal(SwitchButton.A | SwitchButton.B, o.Buttons);
        P.Near(0.875f, o.LeftStick.X);
        P.Near(0f, o.LeftStick.Y);

        rig.Release(InputSource.Key(VK.LeftAlt)); // keys: (0, 1) — now bigger
        o = rig.Tick();
        Assert.Equal(new StickVector(0, 1), o.LeftStick);
    }

    [Fact]
    public void MacroButtonsAreOredAndMacroSticksOverride()
    {
        var macro = new MacroDefinition
        {
            Steps = [new MacroStep { Buttons = SwitchButton.X, RightStick = new StickVector(0, -0.5f), DurationMs = 100 }],
        };
        var rig = PadRig(p =>
        {
            p.Macros.Add(macro);
            p.Bindings.Add(P.Macro(InputSource.Key(VK.M), macro.Id));
        });
        rig.Press(InputSource.Key(VK.M));
        rig.Press(InputSource.Pad(GamepadButton.LeftShoulder));
        SetPad(rig, p => { p.RightX = 1f; return p; });
        var o = rig.Tick();
        Assert.Equal(SwitchButton.X | SwitchButton.L, o.Buttons);
        Assert.Equal(new StickVector(0, -0.5f), o.RightStick);
    }

    [Fact]
    public void XInputStateConversion()
    {
        var raw = new XINPUT_GAMEPAD
        {
            wButtons = XInputNative.A | XInputNative.DPAD_LEFT | XInputNative.GUIDE | XInputNative.RIGHT_SHOULDER,
            bLeftTrigger = 255,
            bRightTrigger = 0,
            sThumbLX = short.MinValue,
            sThumbLY = short.MaxValue,
            sThumbRX = 0,
            sThumbRY = -16384,
        };
        var s = XInputPoller.Convert(in raw);
        Assert.True(s.Connected);
        Assert.True(s.IsDown(GamepadButton.A, 0.5f));
        Assert.True(s.IsDown(GamepadButton.DPadLeft, 0.5f));
        Assert.True(s.IsDown(GamepadButton.Guide, 0.5f));
        Assert.True(s.IsDown(GamepadButton.RightShoulder, 0.5f));
        Assert.False(s.IsDown(GamepadButton.B, 0.5f));
        Assert.True(s.IsDown(GamepadButton.LeftTrigger, 0.5f));
        Assert.False(s.IsDown(GamepadButton.RightTrigger, 0.5f));
        P.Near(-1f, s.LeftX);
        P.Near(1f, s.LeftY);
        P.Near(-0.5f, s.RightY, 1e-3f);
    }
}
