using JoyConEsp.Companion.Input.Mapping;
using JoyConEsp.Companion.Input.Profiles;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Input.Tests;

public class GamepadLayoutTests
{
    private static Rig PadRig(Action<GamepadSettings> configure) => new(P.Empty(p =>
    {
        p.Gamepad = new GamepadSettings { Enabled = true, StickDeadzone = 0.2f, TriggerThreshold = 0.35f };
        configure(p.Gamepad);
    }));

    private static void SetPad(Rig rig, Func<GamepadState, GamepadState> change)
    {
        var pad = rig.Input.Gamepad;
        pad.Connected = true;
        rig.Input.Gamepad = change(pad);
    }

    [Fact]
    public void CustomLayoutReplacesTheDefault()
    {
        var rig = PadRig(g => g.ButtonMap =
        [
            new(GamepadButton.A, SwitchButton.A),
            new(GamepadButton.LeftShoulder, SwitchButton.ZL),
        ]);
        SetPad(rig, p => { p.Buttons = GamepadState.Bit(GamepadButton.A); return p; });
        Assert.Equal(SwitchButton.A, rig.Tick().Buttons);
        SetPad(rig, p => { p.Buttons = GamepadState.Bit(GamepadButton.LeftShoulder); return p; });
        Assert.Equal(SwitchButton.ZL, rig.Tick().Buttons);
        // Not in the list: presses nothing.
        SetPad(rig, p => { p.Buttons = GamepadState.Bit(GamepadButton.B); return p; });
        Assert.Equal(SwitchButton.None, rig.Tick().Buttons);
    }

    [Fact]
    public void CustomLayoutCoversTriggers()
    {
        var rig = PadRig(g => g.ButtonMap =
        [
            new(GamepadButton.LeftTrigger, SwitchButton.L),
            new(GamepadButton.RightTrigger, SwitchButton.None),
        ]);
        SetPad(rig, p => { p.LeftTrigger = 0.3f; p.RightTrigger = 1f; return p; });
        Assert.Equal(SwitchButton.None, rig.Tick().Buttons);
        SetPad(rig, p => { p.LeftTrigger = 0.9f; return p; });
        Assert.Equal(SwitchButton.L, rig.Tick().Buttons);
    }

    [Fact]
    public void CustomLayoutAppliesToNintendoPadsToo()
    {
        var rig = PadRig(g => g.ButtonMap = [new(GamepadButton.A, SwitchButton.X)]);
        SetPad(rig, p => { p.NintendoLayout = true; p.Buttons = GamepadState.Bit(GamepadButton.A); return p; });
        Assert.Equal(SwitchButton.X, rig.Tick().Buttons);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DefaultListMatchesTheBuiltInLayout(bool byPosition)
    {
        var builtIn = PadRig(g => g.MatchButtonPositions = byPosition);
        var listed = PadRig(g => g.ButtonMap = GamepadSettings.DefaultButtonMap(byPosition));
        for (int i = 0; i <= (int)GamepadButton.Share; i++)
        {
            var b = (GamepadButton)i;
            foreach (var rig in new[] { builtIn, listed })
            {
                rig.Input.Gamepad = default;
                SetPad(rig, p =>
                {
                    if (b == GamepadButton.LeftTrigger) p.LeftTrigger = 1f;
                    else if (b == GamepadButton.RightTrigger) p.RightTrigger = 1f;
                    else p.Buttons = GamepadState.Bit(b);
                    return p;
                });
            }
            Assert.Equal(builtIn.Tick().Buttons, listed.Tick().Buttons);
        }
    }

    [Fact]
    public void SticksCanBeSwappedAndInverted()
    {
        var rig = PadRig(g =>
        {
            g.LeftStick = new PadStickMapping { Target = PadStickTarget.RightStick, InvertY = true };
            g.RightStick = new PadStickMapping { Target = PadStickTarget.LeftStick, InvertX = true };
        });
        SetPad(rig, p => { p.LeftY = 1f; p.RightX = 1f; return p; });
        var o = rig.Tick();
        P.Near(-1f, o.RightStick.Y);
        P.Near(0f, o.RightStick.X);
        P.Near(-1f, o.LeftStick.X);
        P.Near(0f, o.LeftStick.Y);
    }

    [Fact]
    public void BothSticksOnOneTakeTheLarger()
    {
        var rig = PadRig(g => g.RightStick = new PadStickMapping { Target = PadStickTarget.LeftStick });
        SetPad(rig, p => { p.LeftX = 0.6f; p.RightY = 1f; return p; });
        var o = rig.Tick();
        P.Near(1f, o.LeftStick.Y);
        P.Near(0f, o.RightStick.Magnitude);
    }

    [Theory]
    [InlineData(0f, 1f, SwitchButton.Up)]
    [InlineData(0f, -1f, SwitchButton.Down)]
    [InlineData(-1f, 0f, SwitchButton.Left)]
    [InlineData(0.8f, 0.8f, SwitchButton.Up | SwitchButton.Right)]
    [InlineData(0.3f, 0.3f, SwitchButton.None)] // too little tilt after the dead zone
    public void StickToDPad(float x, float y, SwitchButton expected)
    {
        var rig = PadRig(g => g.LeftStick = new PadStickMapping { Target = PadStickTarget.DPad });
        SetPad(rig, p => { p.LeftX = x; p.LeftY = y; return p; });
        var o = rig.Tick();
        Assert.Equal(expected, o.Buttons);
        P.Near(0f, o.LeftStick.Magnitude);
    }

    [Fact]
    public void StickSetToNoneIsIgnored()
    {
        var rig = PadRig(g => g.LeftStick = new PadStickMapping { Target = PadStickTarget.None });
        SetPad(rig, p => { p.LeftX = 1f; return p; });
        P.Near(0f, rig.Tick().LeftStick.Magnitude);
    }

    [Fact]
    public void LayoutSurvivesSaveAndLoad()
    {
        var profile = P.Empty(p =>
        {
            p.Gamepad.ButtonMap = [new(GamepadButton.Share, SwitchButton.Home | SwitchButton.Capture)];
            p.Gamepad.RightStick = new PadStickMapping { Target = PadStickTarget.DPad, InvertY = true };
        });
        var back = ProfileJson.Deserialize(ProfileJson.Serialize(profile));
        Assert.Equal(profile.Gamepad.ButtonMap, back.Gamepad.ButtonMap);
        Assert.Equal(PadStickTarget.DPad, back.Gamepad.RightStick.Target);
        Assert.True(back.Gamepad.RightStick.InvertY);
        Assert.Equal(PadStickTarget.LeftStick, back.Gamepad.LeftStick.Target);
    }

    [Fact]
    public void OldProfilesWithoutLayoutKeepDefaults()
    {
        var json = """{ "name": "old", "gamepad": { "enabled": true, "matchButtonPositions": false } }"""u8;
        var p = ProfileJson.Deserialize(json);
        Assert.Null(p.Gamepad.ButtonMap);
        Assert.Equal(PadStickTarget.LeftStick, p.Gamepad.LeftStick.Target);
        Assert.Equal(PadStickTarget.RightStick, p.Gamepad.RightStick.Target);
    }

    [Fact]
    public void SanitizeDropsRepeatedLayoutEntries()
    {
        var p = P.Empty(x => x.Gamepad.ButtonMap =
        [
            new(GamepadButton.A, SwitchButton.A),
            new(GamepadButton.A, SwitchButton.B),
            new((GamepadButton)99, SwitchButton.X),
        ]);
        ProfileValidator.Sanitize(p);
        Assert.Equal([new PadButtonMapping(GamepadButton.A, SwitchButton.A)], p.Gamepad.ButtonMap);
    }
}
