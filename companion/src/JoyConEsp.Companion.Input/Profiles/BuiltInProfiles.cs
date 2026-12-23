using JoyConEsp.Companion.Switch;
using VK = JoyConEsp.Companion.Input.VirtualKey;

namespace JoyConEsp.Companion.Input.Profiles;

/// <summary>
/// The shipped profile templates (read-only, fixed ids). Every call returns fresh instances, so
/// callers can't modify the shared templates.
/// </summary>
/// <remarks>
/// <para><b>Keyboard &amp; Mouse</b> (general 3D games, mouse → right stick):</para>
/// <code>
/// Input                 Switch            Input              Switch
/// W / A / S / D         Left stick        Left Shift         L
/// Mouse movement        Right stick       Left Ctrl          R
/// Left click            ZR                C                  Left stick press
/// Right click           ZL                Middle click       Right stick press
/// F                     ZL (alternative)  Esc                +
/// Space                 B  (jump)         Backspace          −
/// E                     A  (interact)     H                  Home
/// Q                     Y                 P                  Capture
/// R / Tab               X                 Arrow keys         D-pad
/// Left Alt (hold)       Walk (modifier)   Wheel up / down    D-pad up / down
/// </code>
/// <para><b>Mouse aiming (motion)</b>: the same, but mouse movement → gyro (motion aiming) and F1 → recenter gyro.</para>
/// <para><b>Keyboard only (platformer)</b>:</para>
/// <code>
/// Arrow keys  Left stick    Z  B (jump)      X  Y (run/attack)   C  A    V  X
/// A           L             S  R             Q  ZL               W  ZR
/// Enter       +             Right Shift  −   (mouse motion off)
/// </code>
/// <para><b>Gamepad (Xbox layout)</b>: gamepad passthrough only, buttons matched by position (Xbox A → Switch B).</para>
/// <para>All templates keep gamepad passthrough on, so a plugged-in pad works alongside the keyboard.</para>
/// </remarks>
public static class BuiltInProfiles
{
    /// <summary>Id of "Keyboard &amp; Mouse".</summary>
    public static readonly Guid KeyboardMouseId = new("6b1f0c2e-1d1a-4a51-9a0e-6f3f2b3c0001");

    /// <summary>Id of "Gamepad (Xbox layout)".</summary>
    public static readonly Guid GamepadId = new("6b1f0c2e-1d1a-4a51-9a0e-6f3f2b3c0002");

    /// <summary>Id of "Keyboard only (platformer)".</summary>
    public static readonly Guid KeyboardPlatformerId = new("6b1f0c2e-1d1a-4a51-9a0e-6f3f2b3c0003");

    /// <summary>Id of "Mouse aiming (motion)".</summary>
    public static readonly Guid MouseAimingId = new("6b1f0c2e-1d1a-4a51-9a0e-6f3f2b3c0004");

    /// <summary>Name of the default profile.</summary>
    public const string KeyboardMouseName = "Keyboard & Mouse";

    /// <summary>All templates, default first.</summary>
    public static IReadOnlyList<MappingProfile> All => [KeyboardMouse(), Gamepad(), KeyboardPlatformer(), MouseAiming()];

    /// <summary>True for the id of a shipped template.</summary>
    public static bool IsBuiltInId(Guid id) => id == KeyboardMouseId || id == GamepadId || id == KeyboardPlatformerId || id == MouseAimingId;

    /// <summary>General 3D games: WASD + mouse camera.</summary>
    public static MappingProfile KeyboardMouse()
    {
        var p = new MappingProfile
        {
            Id = KeyboardMouseId,
            Name = KeyboardMouseName,
            Description = "General 3D games: W/A/S/D to move, mouse to look, click to use ZR/ZL, Space to jump.",
            IsBuiltIn = true,
            Mouse = new MouseMotionMapping
            {
                Target = MouseMotionTarget.RightStick,
                // ~800 DPI: full tilt at about 9 cm/s of mouse travel.
                Sensitivity = 0.35f,
                Exponent = 1.0f,
                AntiDeadzone = 0.15f,
                Smoothing = 0.3f,
                DecayMs = 40,
            },
            Sticks = new StickSettings { ModifierScale = 0.5f, NormalizeDiagonals = true, RampMs = 0 },
        };
        AddKeyboardMouseBindings(p.Bindings);
        return p;
    }

    /// <summary>Motion-aim games: like Keyboard &amp; Mouse but the mouse drives the gyro.</summary>
    public static MappingProfile MouseAiming()
    {
        var p = new MappingProfile
        {
            Id = MouseAimingId,
            Name = "Mouse aiming (motion)",
            Description = "For games with motion aiming: the mouse turns the controller (gyro). F1 recenters.",
            IsBuiltIn = true,
            Mouse = new MouseMotionMapping
            {
                Target = MouseMotionTarget.Gyro,
                Sensitivity = 1.0f,
                Exponent = 1.0f,
                AntiDeadzone = 0f,
                Smoothing = 0.1f,
                DecayMs = 20,
            },
            Sticks = new StickSettings { ModifierScale = 0.5f, NormalizeDiagonals = true },
        };
        AddKeyboardMouseBindings(p.Bindings);
        p.Bindings.Add(Act(VK.F1, EngineAction.RecenterGyro));
        return p;
    }

    /// <summary>Xbox/XInput pad passthrough only.</summary>
    public static MappingProfile Gamepad() => new()
    {
        Id = GamepadId,
        Name = "Gamepad (Xbox layout)",
        Description = "Use an Xbox (XInput) controller as a Switch controller. Buttons match by position: Xbox A is Switch B.",
        IsBuiltIn = true,
        Mouse = new MouseMotionMapping { Target = MouseMotionTarget.None },
        Gamepad = new GamepadSettings { Enabled = true, PlayerIndex = -1, MatchButtonPositions = true, Rumble = true },
    };

    /// <summary>2D platformers on the keyboard alone.</summary>
    public static MappingProfile KeyboardPlatformer()
    {
        var p = new MappingProfile
        {
            Id = KeyboardPlatformerId,
            Name = "Keyboard only (platformer)",
            Description = "2D games on the keyboard: arrows to move, Z to jump, X to run.",
            IsBuiltIn = true,
            Mouse = new MouseMotionMapping { Target = MouseMotionTarget.None },
            Sticks = new StickSettings { NormalizeDiagonals = true },
        };
        var b = p.Bindings;
        b.Add(Stick(VK.Up, StickSide.Left, StickDirection.Up));
        b.Add(Stick(VK.Down, StickSide.Left, StickDirection.Down));
        b.Add(Stick(VK.Left, StickSide.Left, StickDirection.Left));
        b.Add(Stick(VK.Right, StickSide.Left, StickDirection.Right));
        b.Add(Btn(VK.Z, SwitchButton.B));
        b.Add(Btn(VK.X, SwitchButton.Y));
        b.Add(Btn(VK.C, SwitchButton.A));
        b.Add(Btn(VK.V, SwitchButton.X));
        b.Add(Btn(VK.A, SwitchButton.L));
        b.Add(Btn(VK.S, SwitchButton.R));
        b.Add(Btn(VK.Q, SwitchButton.ZL));
        b.Add(Btn(VK.W, SwitchButton.ZR));
        b.Add(Btn(VK.Enter, SwitchButton.Plus));
        b.Add(Btn(VK.RightShift, SwitchButton.Minus));
        return p;
    }

    private static void AddKeyboardMouseBindings(List<Binding> b)
    {
        b.Add(Stick(VK.W, StickSide.Left, StickDirection.Up));
        b.Add(Stick(VK.S, StickSide.Left, StickDirection.Down));
        b.Add(Stick(VK.A, StickSide.Left, StickDirection.Left));
        b.Add(Stick(VK.D, StickSide.Left, StickDirection.Right));

        b.Add(new Binding { Source = InputSource.Mouse(MouseButton.Left), Target = BindingTarget.ForButton(SwitchButton.ZR) });
        b.Add(new Binding { Source = InputSource.Mouse(MouseButton.Right), Target = BindingTarget.ForButton(SwitchButton.ZL) });
        b.Add(new Binding { Source = InputSource.Mouse(MouseButton.Middle), Target = BindingTarget.ForButton(SwitchButton.RightStick) });

        b.Add(Btn(VK.Space, SwitchButton.B));
        b.Add(Btn(VK.E, SwitchButton.A));
        b.Add(Btn(VK.Q, SwitchButton.Y));
        b.Add(Btn(VK.R, SwitchButton.X));
        b.Add(Btn(VK.Tab, SwitchButton.X));
        b.Add(Btn(VK.F, SwitchButton.ZL));
        b.Add(Btn(VK.LeftShift, SwitchButton.L));
        b.Add(Btn(VK.LeftControl, SwitchButton.R));
        b.Add(Btn(VK.C, SwitchButton.LeftStick));
        b.Add(Btn(VK.Escape, SwitchButton.Plus));
        b.Add(Btn(VK.Backspace, SwitchButton.Minus));
        b.Add(Btn(VK.H, SwitchButton.Home));
        b.Add(Btn(VK.P, SwitchButton.Capture));

        b.Add(Btn(VK.Up, SwitchButton.Up));
        b.Add(Btn(VK.Down, SwitchButton.Down));
        b.Add(Btn(VK.Left, SwitchButton.Left));
        b.Add(Btn(VK.Right, SwitchButton.Right));
        b.Add(new Binding { Source = InputSource.Wheel(WheelDirection.Up), Target = BindingTarget.ForButton(SwitchButton.Up) });
        b.Add(new Binding { Source = InputSource.Wheel(WheelDirection.Down), Target = BindingTarget.ForButton(SwitchButton.Down) });

        b.Add(Act(VK.LeftAlt, EngineAction.StickModifier));
    }

    private static Binding Btn(int vk, SwitchButton button) =>
        new() { Source = InputSource.Key(vk), Target = BindingTarget.ForButton(button) };

    private static Binding Stick(int vk, StickSide side, StickDirection dir) =>
        new() { Source = InputSource.Key(vk), Target = BindingTarget.ForStick(side, dir) };

    private static Binding Act(int vk, EngineAction action) =>
        new() { Source = InputSource.Key(vk), Target = BindingTarget.ForAction(action) };
}
