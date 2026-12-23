using System.Text;
using System.Text.Json;
using JoyConEsp.Companion.Input.Profiles;
using JoyConEsp.Companion.Switch;
using VK = JoyConEsp.Companion.Input.VirtualKey;

namespace JoyConEsp.Companion.Input.Tests;

public class ProfileTests
{
    internal static MappingProfile Rich()
    {
        var macro = new MacroDefinition
        {
            Name = "Combo",
            PlayMode = MacroPlayMode.Toggle,
            Repeat = 3,
            Steps =
            [
                new MacroStep { Buttons = SwitchButton.A | SwitchButton.ZR | SwitchButton.Up, LeftStick = new StickVector(0.25f, -1f), DurationMs = 50 },
                new MacroStep { Buttons = SwitchButton.None, RightStick = new StickVector(1f, 0.5f), DurationMs = 120 },
            ],
        };
        return new MappingProfile
        {
            Name = "Everything",
            Description = "All the features",
            Bindings =
            [
                new Binding { Source = InputSource.Key(VK.Space), Target = BindingTarget.ForButton(SwitchButton.B | SwitchButton.A), Mode = BindingMode.Turbo, TurboHz = 15 },
                new Binding { Source = InputSource.Mouse(MouseButton.X2), Target = BindingTarget.ForStick(StickSide.Right, StickDirection.Left), Mode = BindingMode.Toggle },
                new Binding { Source = InputSource.Wheel(WheelDirection.Right), Target = BindingTarget.ForMacro(macro.Id) },
                new Binding { Source = InputSource.Pad(GamepadButton.Guide), Target = BindingTarget.ForAction(EngineAction.ToggleAmiiboOnReader) },
            ],
            Sticks = new StickSettings { ModifierScale = 0.3f, NormalizeDiagonals = false, RampMs = 120 },
            Mouse = new MouseMotionMapping { Target = MouseMotionTarget.Gyro, Sensitivity = 3.5f, Exponent = 1.5f, AntiDeadzone = 0.05f, Smoothing = 0.6f, DecayMs = 70, InvertX = true, InvertY = true },
            Gamepad = new GamepadSettings { Enabled = false, PlayerIndex = 2, MatchButtonPositions = false, StickDeadzone = 0.2f, TriggerThreshold = 0.6f, Rumble = false, RumbleStrength = 0.4f },
            Macros = [macro],
        };
    }

    [Fact]
    public void JsonRoundTripPreservesEverything()
    {
        var p = Rich();
        var json = ProfileJson.Serialize(p);
        var back = ProfileJson.Deserialize(json);
        Assert.Equal(Encoding.UTF8.GetString(json), Encoding.UTF8.GetString(ProfileJson.Serialize(back)));

        Assert.Equal(p.Id, back.Id);
        Assert.Equal(p.Name, back.Name);
        Assert.Equal(p.Description, back.Description);
        Assert.Equal(SwitchButton.B | SwitchButton.A, back.Bindings[0].Target.Button);
        Assert.Equal(BindingMode.Turbo, back.Bindings[0].Mode);
        Assert.Equal(15, back.Bindings[0].TurboHz);
        Assert.Equal(InputSource.Mouse(MouseButton.X2), back.Bindings[1].Source);
        Assert.Equal(StickDirection.Left, back.Bindings[1].Target.Direction);
        Assert.Equal(StickSide.Right, back.Bindings[1].Target.Stick);
        Assert.Equal(p.Macros[0].Id, back.Bindings[2].Target.MacroId);
        Assert.Equal(EngineAction.ToggleAmiiboOnReader, back.Bindings[3].Target.Action);
        Assert.Equal(0.3f, back.Sticks.ModifierScale);
        Assert.False(back.Sticks.NormalizeDiagonals);
        Assert.Equal(120, back.Sticks.RampMs);
        Assert.Equal(MouseMotionTarget.Gyro, back.Mouse.Target);
        Assert.True(back.Mouse.InvertX && back.Mouse.InvertY);
        Assert.Equal(70, back.Mouse.DecayMs);
        Assert.Equal(2, back.Gamepad.PlayerIndex);
        Assert.False(back.Gamepad.MatchButtonPositions);
        Assert.Equal(0.4f, back.Gamepad.RumbleStrength);
        var step = back.Macros[0].Steps[0];
        Assert.Equal(SwitchButton.A | SwitchButton.ZR | SwitchButton.Up, step.Buttons);
        Assert.Equal(new StickVector(0.25f, -1f), step.LeftStick);
        Assert.Null(step.RightStick);
        Assert.Equal(MacroPlayMode.Toggle, back.Macros[0].PlayMode);
        Assert.Equal(3, back.Macros[0].Repeat);
    }

    [Fact]
    public void JsonUsesCamelCaseAndReadableEnums()
    {
        var text = Encoding.UTF8.GetString(ProfileJson.Serialize(Rich()));
        Assert.Contains("\"schemaVersion\": 1", text);
        Assert.Contains("\"kind\": \"Key\"", text);
        Assert.Contains("\"mode\": \"Turbo\"", text);
        Assert.Contains("\"button\": \"B, A\"", text, StringComparison.Ordinal);
        Assert.Contains("\"buttons\": \"A, ZR, Up\"", text, StringComparison.Ordinal);
        Assert.Contains("\"target\": \"Gyro\"", text);
        Assert.DoesNotContain("isBuiltIn", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void JsonReadingIsTolerant()
    {
        const string json = """
            {
              // hand-edited
              "Name": "Loose",
              "id": "0f8fad5b-d9cb-469f-a165-70867728950e",
              "unknownProperty": { "x": 1 },
              "bindings": [
                { "source": { "kind": "key", "code": "32" }, "target": { "kind": "Button", "button": "zr, zl" } },
              ],
              "mouse": null,
              "macros": null,
            }
            """;
        var p = ProfileJson.Deserialize(Encoding.UTF8.GetBytes(json));
        Assert.Equal("Loose", p.Name);
        Assert.Equal(SwitchButton.ZR | SwitchButton.ZL, p.Bindings[0].Target.Button);
        Assert.Equal(32, p.Bindings[0].Source.Code);
        Assert.NotNull(p.Mouse);
        Assert.Empty(p.Macros);
    }

    [Fact]
    public void JsonRejectsGarbage()
    {
        Assert.ThrowsAny<JsonException>(() => ProfileJson.Deserialize("null"u8));
        Assert.ThrowsAny<JsonException>(() => ProfileJson.Deserialize("{ \"bindings\": 5 }"u8));
        Assert.ThrowsAny<JsonException>(() => ProfileJson.Deserialize("{ \"mouse\": { \"target\": \"Telepathy\" } }"u8));
    }

    [Fact]
    public void DuplicateGivesNewIdsAndRemapsMacros()
    {
        var p = Rich();
        p.IsBuiltIn = true;
        var copy = ProfileCloner.Duplicate(p, "Copy");
        Assert.NotEqual(p.Id, copy.Id);
        Assert.Equal("Copy", copy.Name);
        Assert.False(copy.IsBuiltIn);
        Assert.NotEqual(p.Macros[0].Id, copy.Macros[0].Id);
        Assert.Equal(copy.Macros[0].Id, copy.Bindings[2].Target.MacroId);
        Assert.All(copy.Bindings.Zip(p.Bindings), pair => Assert.NotEqual(pair.Second.Id, pair.First.Id));
        Assert.Empty(ProfileValidator.Validate(copy));

        // Deep: changing the copy doesn't touch the original.
        copy.Macros[0].Steps[0].DurationMs = 999;
        copy.Bindings[0].Target.Button = SwitchButton.Home;
        Assert.Equal(50, p.Macros[0].Steps[0].DurationMs);
        Assert.Equal(SwitchButton.B | SwitchButton.A, p.Bindings[0].Target.Button);
    }

    [Fact]
    public void DeepCloneKeepsIdsAndBuiltInFlag()
    {
        var t = BuiltInProfiles.KeyboardMouse();
        var c = ProfileCloner.DeepClone(t);
        Assert.Equal(t.Id, c.Id);
        Assert.True(c.IsBuiltIn);
        Assert.Equal(t.Bindings.Count, c.Bindings.Count);
        Assert.NotSame(t.Bindings[0], c.Bindings[0]);
    }

    [Fact]
    public void ValidProfileHasNoProblems()
    {
        Assert.Empty(ProfileValidator.Validate(Rich()));
    }

    [Fact]
    public void ValidateCatchesProblems()
    {
        var p = Rich();
        p.Name = " ";
        p.SchemaVersion = 99;
        p.Bindings.Add(new Binding { Source = InputSource.Key(VK.Q), Target = BindingTarget.ForButton(SwitchButton.None) });
        p.Bindings.Add(new Binding { Source = InputSource.Key(VK.W), Target = BindingTarget.ForMacro(Guid.NewGuid()) });
        p.Bindings.Add(new Binding { Source = InputSource.Key(VK.E), Target = BindingTarget.ForAction(EngineAction.None) });
        p.Bindings.Add(new Binding { Source = InputSource.Key(VK.R), Target = BindingTarget.ForButton(SwitchButton.A), Mode = BindingMode.Turbo, TurboHz = 99 });
        p.Bindings.Add(new Binding { Source = InputSource.Key(VK.T), Target = BindingTarget.ForButton(SwitchButton.X) });
        p.Bindings.Add(new Binding { Source = InputSource.Key(VK.T), Target = BindingTarget.ForButton(SwitchButton.X) });
        p.Bindings.Add(new Binding { Source = InputSource.Key(500), Target = BindingTarget.ForButton(SwitchButton.X) });
        p.Bindings.Add(new Binding { Source = new InputSource(InputSourceKind.MouseButton, 9), Target = BindingTarget.ForButton(SwitchButton.X) });
        p.Mouse.Sensitivity = 0;
        p.Mouse.Smoothing = float.NaN;
        p.Gamepad.PlayerIndex = 7;
        p.Sticks.ModifierScale = 2;
        p.Macros[0].Steps[0].DurationMs = 1;
        p.Macros[0].Steps[1].LeftStick = new StickVector(2, 0);
        p.Macros.Add(new MacroDefinition { Name = "Empty" });

        var problems = ProfileValidator.Validate(p);
        string all = string.Join("\n", problems);
        Assert.Contains("no name", all);
        Assert.Contains("newer version", all);
        Assert.Contains("targets no button", all);
        Assert.Contains("macro that doesn't exist", all);
        Assert.Contains("targets no action", all);
        Assert.Contains("turbo rate 99", all);
        Assert.Contains("listed twice", all);
        Assert.Contains("input code 500", all);
        Assert.Contains("input code 9", all);
        Assert.Contains("Mouse sensitivity", all);
        Assert.Contains("Mouse smoothing", all);
        Assert.Contains("player index 7", all);
        Assert.Contains("Walk speed", all);
        Assert.Contains("duration 1 ms", all);
        Assert.Contains("between -1 and 1", all);
        Assert.Contains("\"Empty\" has no steps", all);
    }

    [Fact]
    public void SanitizeFixesWhatItCan()
    {
        var p = Rich();
        p.Bindings.Add(new Binding { Source = InputSource.Key(VK.W), Target = BindingTarget.ForMacro(Guid.NewGuid()) });
        p.Bindings.Add(new Binding { Source = InputSource.Key(VK.T), Target = BindingTarget.ForButton(SwitchButton.X) });
        p.Bindings.Add(new Binding { Source = InputSource.Key(VK.T), Target = BindingTarget.ForButton(SwitchButton.X) });
        p.Bindings.Add(new Binding { Source = InputSource.Key(VK.Y), Target = BindingTarget.ForButton(SwitchButton.None) });
        p.Mouse.Sensitivity = 100;
        p.Mouse.Exponent = float.PositiveInfinity;
        p.Macros[0].Steps[0].DurationMs = 0;
        int before = p.Bindings.Count;

        var fixes = ProfileValidator.Sanitize(p);
        Assert.NotEmpty(fixes);
        Assert.Equal(before - 3, p.Bindings.Count);
        Assert.Equal(20f, p.Mouse.Sensitivity);
        Assert.Equal(1f, p.Mouse.Exponent);
        Assert.Equal(10, p.Macros[0].Steps[0].DurationMs);
        Assert.Empty(ProfileValidator.Validate(p));
    }

    [Fact]
    public void BuiltInTemplatesAreValid()
    {
        var all = BuiltInProfiles.All;
        Assert.Equal(4, all.Count);
        Assert.Equal(BuiltInProfiles.KeyboardMouseId, all[0].Id);
        Assert.Equal(4, all.Select(p => p.Id).Distinct().Count());
        foreach (var p in all)
        {
            Assert.True(p.IsBuiltIn);
            Assert.True(BuiltInProfiles.IsBuiltInId(p.Id));
            Assert.Empty(ProfileValidator.Validate(p));
        }
    }

    [Fact]
    public void TemplatesBindEachInputOnlyOnce()
    {
        foreach (var p in BuiltInProfiles.All)
        {
            var dupes = p.Bindings.GroupBy(b => b.Source).Where(g => g.Count() > 1).Select(g => g.Key.ToString()).ToList();
            Assert.True(dupes.Count == 0, $"{p.Name}: {string.Join(", ", dupes)}");
        }
    }

    [Fact]
    public void TemplatesReturnFreshInstances()
    {
        var a = BuiltInProfiles.KeyboardMouse();
        a.Bindings.Clear();
        Assert.NotEmpty(BuiltInProfiles.KeyboardMouse().Bindings);
    }

    [Fact]
    public void KeyboardMouseLayout()
    {
        var p = BuiltInProfiles.KeyboardMouse();
        var rig = new Rig(p);
        rig.Press(InputSource.Key(VK.W));
        rig.Press(InputSource.Key(VK.Space));
        rig.Press(InputSource.Mouse(MouseButton.Left));
        var o = rig.Tick();
        Assert.Equal(SwitchButton.B | SwitchButton.ZR, o.Buttons);
        Assert.Equal(new StickVector(0, 1), o.LeftStick);
        Assert.Equal(MouseMotionTarget.RightStick, p.Mouse.Target);
        Assert.Equal(MouseMotionTarget.Gyro, BuiltInProfiles.MouseAiming().Mouse.Target);
        Assert.Equal(MouseMotionTarget.None, BuiltInProfiles.KeyboardPlatformer().Mouse.Target);
        Assert.Empty(BuiltInProfiles.Gamepad().Bindings);
        Assert.True(BuiltInProfiles.Gamepad().Gamepad.MatchButtonPositions);
    }
}
