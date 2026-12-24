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

    private static Binding Bind(GamepadButton pad, BindingTarget target) => new() { Source = InputSource.Pad(pad), Target = target };

    private static Rig BoundRig(params Binding[] bindings) => new(P.Empty(p =>
    {
        p.Gamepad = new GamepadSettings { Enabled = true, StickDeadzone = 0.2f, TriggerThreshold = 0.35f };
        p.Bindings.AddRange(bindings);
    }));

    [Fact]
    public void BoundGamepadButtonNoLongerPressesItsUsualButton()
    {
        // By position, gamepad A is Switch B; bound to Switch A it presses only A.
        var rig = BoundRig(Bind(GamepadButton.A, BindingTarget.ForButton(SwitchButton.A)));
        SetPad(rig, p => { p.Buttons = GamepadState.Bit(GamepadButton.A); return p; });
        Assert.Equal(SwitchButton.A, rig.Tick().Buttons);
        // Unbound buttons keep their usual button.
        SetPad(rig, p => { p.Buttons = GamepadState.Bit(GamepadButton.B); return p; });
        Assert.Equal(SwitchButton.A, rig.Tick().Buttons);
        SetPad(rig, p => { p.Buttons = GamepadState.Bit(GamepadButton.Y); return p; });
        Assert.Equal(SwitchButton.X, rig.Tick().Buttons);
    }

    [Fact]
    public void BoundTriggerNoLongerPressesZlOrZr()
    {
        var rig = BoundRig(Bind(GamepadButton.LeftTrigger, BindingTarget.ForButton(SwitchButton.L)));
        SetPad(rig, p => { p.LeftTrigger = 0.9f; return p; });
        Assert.Equal(SwitchButton.L, rig.Tick().Buttons);
        SetPad(rig, p => { p.LeftTrigger = 0f; p.RightTrigger = 0.9f; return p; });
        Assert.Equal(SwitchButton.ZR, rig.Tick().Buttons);
    }

    [Fact]
    public void ButtonBoundToAStickDirectionOrShortcutStopsPressingItsButton()
    {
        var rig = BoundRig(
            Bind(GamepadButton.DPadUp, BindingTarget.ForStick(StickSide.Left, StickDirection.Up)),
            Bind(GamepadButton.Back, BindingTarget.ForAction(EngineAction.ReleaseAll)));
        SetPad(rig, p => { p.Buttons = GamepadState.Bit(GamepadButton.DPadUp); return p; });
        var o = rig.Tick();
        Assert.Equal(SwitchButton.None, o.Buttons);
        Assert.True(o.LeftStick.Y > 0.5f);
        SetPad(rig, p => { p.Buttons = GamepadState.Bit(GamepadButton.Back); return p; });
        Assert.Equal(SwitchButton.None, rig.Tick().Buttons);
    }

    [Fact]
    public void BindingsReplaceTheButtonOnNintendoPadsToo()
    {
        var rig = BoundRig(Bind(GamepadButton.A, BindingTarget.ForButton(SwitchButton.X)));
        SetPad(rig, p => { p.NintendoLayout = true; p.Buttons = GamepadState.Bit(GamepadButton.A); return p; });
        Assert.Equal(SwitchButton.X, rig.Tick().Buttons);
    }

    [Fact]
    public void OldLayoutBecomesBindings()
    {
        // Saved by 1.0.6-1.0.10: A presses A (by position it would be B), Share presses Home and Capture,
        // B is turned off, X keeps its usual button.
        var json = """
            { "name": "old", "gamepad": { "enabled": true, "matchButtonPositions": true, "buttonMap": [
              { "pad": "A", "target": "A" }, { "pad": "Share", "target": "Home, Capture" },
              { "pad": "B", "target": "None" }, { "pad": "X", "target": "Y" } ] } }
            """u8;
        var p = ProfileJson.Deserialize(json);
        Assert.Null(p.Gamepad.ButtonMap);
        var bound = p.Bindings.Select(b => ((GamepadButton)b.Source.Code, b.Target.Button)).OrderBy(x => x).ToList();
        Assert.Equal(
            new[] { (GamepadButton.A, SwitchButton.A), (GamepadButton.Share, SwitchButton.Home), (GamepadButton.Share, SwitchButton.Capture) }.OrderBy(x => x),
            bound);
        Assert.All(p.Bindings, b => Assert.Equal(InputSourceKind.GamepadButton, b.Source.Kind));
        Assert.DoesNotContain("buttonMap", System.Text.Encoding.UTF8.GetString(ProfileJson.Serialize(p)), StringComparison.OrdinalIgnoreCase);

        // Loading again (a deep copy) adds nothing.
        Assert.Equal(3, ProfileCloner.DeepClone(p).Bindings.Count);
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
            p.Gamepad.RightStick = new PadStickMapping { Target = PadStickTarget.DPad, InvertY = true };
        });
        var back = ProfileJson.Deserialize(ProfileJson.Serialize(profile));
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
}
