using System.Text.Json.Serialization;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Input;

// Profiles are saved as JSON (%AppData%\JoyConESP\profiles) and can be shared as
// files. Enums serialize as strings so files stay readable and survive reordering.

[JsonConverter(typeof(JsonStringEnumConverter<InputSourceKind>))]
public enum InputSourceKind
{
    /// <summary>Code = Windows virtual-key code (VK_*).</summary>
    Key,

    /// <summary>Code = <see cref="MouseButton"/>.</summary>
    MouseButton,

    /// <summary>Code = <see cref="WheelDirection"/>. A wheel notch counts as a short press.</summary>
    MouseWheel,

    /// <summary>Code = <see cref="GamepadButton"/>.</summary>
    GamepadButton,
}

public enum MouseButton
{
    Left = 0,
    Right = 1,
    Middle = 2,
    X1 = 3,
    X2 = 4,
}

public enum WheelDirection
{
    Up = 0,
    Down = 1,
    Left = 2,
    Right = 3,
}

/// <summary>Gamepad buttons, by Xbox position. Triggers count as buttons past the threshold.</summary>
public enum GamepadButton
{
    A = 0,
    B,
    X,
    Y,
    LeftShoulder,
    RightShoulder,
    Back,
    Start,
    Guide,
    LeftThumb,
    RightThumb,
    DPadUp,
    DPadDown,
    DPadLeft,
    DPadRight,
    LeftTrigger,
    RightTrigger,
    /// <summary>The extra centre button: Capture on a Switch Pro Controller, touchpad click on a PlayStation pad.</summary>
    Share,

    /// <summary>
    /// HID buttons 15 to 24 by number, on gamepads read over HID: they have no standard meaning (Home is
    /// button 17 on some Bluetooth pads). They press nothing on the Switch until bound.
    /// </summary>
    Button15,
    Button16,
    Button17,
    Button18,
    Button19,
    Button20,
    Button21,
    Button22,
    Button23,
    Button24,
}

/// <summary>Helpers for the numbered gamepad buttons (<see cref="GamepadButton.Button15"/>…).</summary>
public static class NumberedPadButtons
{
    public const int First = 15, Last = 24;

    /// <summary>The numbered button for HID button <paramref name="number"/>, or null outside 15..24.</summary>
    public static GamepadButton? For(int number) =>
        number is >= First and <= Last ? GamepadButton.Button15 + (number - First) : null;

    /// <summary>The HID number of a numbered button, or null for a named one.</summary>
    public static int? NumberOf(GamepadButton button) =>
        button is >= GamepadButton.Button15 and <= GamepadButton.Button24 ? First + (button - GamepadButton.Button15) : null;
}

/// <summary>A physical input. <see cref="Code"/>'s meaning depends on <see cref="Kind"/>.</summary>
public sealed record InputSource(InputSourceKind Kind, int Code)
{
    public static InputSource Key(int virtualKey) => new(InputSourceKind.Key, virtualKey);
    public static InputSource Mouse(MouseButton b) => new(InputSourceKind.MouseButton, (int)b);
    public static InputSource Wheel(WheelDirection d) => new(InputSourceKind.MouseWheel, (int)d);
    public static InputSource Pad(GamepadButton b) => new(InputSourceKind.GamepadButton, (int)b);

    public override string ToString() => InputNames.Describe(this);
}

[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<ModifierKeys>))]
public enum ModifierKeys
{
    None = 0,
    Control = 1,
    Alt = 2,
    Shift = 4,
    Windows = 8,
}

/// <summary>A global hotkey such as Ctrl+Alt+F12.</summary>
public sealed record Hotkey(ModifierKeys Modifiers, int VirtualKey)
{
    /// <summary>Default capture toggle: Ctrl+Alt+F12.</summary>
    public static Hotkey DefaultCaptureToggle { get; } = new(ModifierKeys.Control | ModifierKeys.Alt, 0x7B);

    public override string ToString() => InputNames.Describe(this);
}

[JsonConverter(typeof(JsonStringEnumConverter<TargetKind>))]
public enum TargetKind
{
    Button,
    StickDirection,
    Macro,
    Action,
}

[JsonConverter(typeof(JsonStringEnumConverter<StickSide>))]
public enum StickSide
{
    Left,
    Right,
}

[JsonConverter(typeof(JsonStringEnumConverter<StickDirection>))]
public enum StickDirection
{
    Up,
    Down,
    Left,
    Right,
}

/// <summary>App-level actions a binding can trigger instead of a controller input.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<EngineAction>))]
public enum EngineAction
{
    None,
    ToggleCapture,
    NextProfile,
    PreviousProfile,

    /// <summary>Puts the selected amiibo on the reader, or takes it off.</summary>
    ToggleAmiiboOnReader,

    /// <summary>While held, keyboard sticks move at <see cref="StickSettings.ModifierScale"/> (walk).</summary>
    StickModifier,

    /// <summary>Resets mouse-gyro aim drift (sends zero rotation for a moment).</summary>
    RecenterGyro,

    /// <summary>Releases everything and stops macros.</summary>
    ReleaseAll,
}

public sealed class BindingTarget
{
    public TargetKind Kind { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter<SwitchButton>))]
    public SwitchButton Button { get; set; }

    public StickSide Stick { get; set; }
    public StickDirection Direction { get; set; }
    public Guid? MacroId { get; set; }
    public EngineAction Action { get; set; }

    public static BindingTarget ForButton(SwitchButton b) => new() { Kind = TargetKind.Button, Button = b };
    public static BindingTarget ForStick(StickSide s, StickDirection d) => new() { Kind = TargetKind.StickDirection, Stick = s, Direction = d };
    public static BindingTarget ForMacro(Guid id) => new() { Kind = TargetKind.Macro, MacroId = id };
    public static BindingTarget ForAction(EngineAction a) => new() { Kind = TargetKind.Action, Action = a };

    public BindingTarget Clone() => (BindingTarget)MemberwiseClone();
}

[JsonConverter(typeof(JsonStringEnumConverter<BindingMode>))]
public enum BindingMode
{
    /// <summary>Pressed while the input is held.</summary>
    Hold,

    /// <summary>Each press flips it on or off.</summary>
    Toggle,

    /// <summary>Repeats press/release at <see cref="Binding.TurboHz"/> while held.</summary>
    Turbo,
}

/// <summary>One input → one target. Several bindings may share a source or a target.</summary>
public sealed class Binding
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public InputSource Source { get; set; } = InputSource.Key(0);
    public BindingTarget Target { get; set; } = new();
    public BindingMode Mode { get; set; } = BindingMode.Hold;

    /// <summary>Turbo presses per second (1..30).</summary>
    public int TurboHz { get; set; } = 10;

    public Binding Clone() => new()
    {
        Id = Guid.NewGuid(),
        Source = Source,
        Target = Target.Clone(),
        Mode = Mode,
        TurboHz = TurboHz,
    };
}

/// <summary>Sticks driven by keys (WASD and so on).</summary>
public sealed class StickSettings
{
    /// <summary>Magnitude while <see cref="EngineAction.StickModifier"/> is held (0.1..1).</summary>
    public float ModifierScale { get; set; } = 0.5f;

    /// <summary>Diagonals reach the edge of the circle instead of the corner (Up+Right = 0.707, 0.707).</summary>
    public bool NormalizeDiagonals { get; set; } = true;

    /// <summary>Time to reach full tilt after a key goes down, in ms (0 = instant).</summary>
    public int RampMs { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<MouseMotionTarget>))]
public enum MouseMotionTarget
{
    None,
    LeftStick,
    RightStick,

    /// <summary>Mouse movement becomes controller rotation (motion aiming, e.g. Splatoon).</summary>
    Gyro,
}

/// <summary>Mouse movement → stick or gyro. Only used while capture locks the mouse.</summary>
public sealed class MouseMotionMapping
{
    public MouseMotionTarget Target { get; set; } = MouseMotionTarget.RightStick;

    /// <summary>Stick: tilt per (counts/ms). Gyro: °/s per count/ms. 0.05..20.</summary>
    public float Sensitivity { get; set; } = 1.0f;

    /// <summary>Response curve exponent (1 = linear, &gt;1 = finer control near centre).</summary>
    public float Exponent { get; set; } = 1.0f;

    /// <summary>Minimum tilt once the mouse moves at all, which overcomes the game's dead zone (0..0.5).</summary>
    public float AntiDeadzone { get; set; } = 0.15f;

    /// <summary>Smoothing 0 (none) .. 0.9 (heavy).</summary>
    public float Smoothing { get; set; } = 0.3f;

    /// <summary>The stick returns to centre this long after the mouse stops (ms).</summary>
    public int DecayMs { get; set; } = 40;

    public bool InvertY { get; set; }
    public bool InvertX { get; set; }
}

public sealed class GamepadSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>XInput user index 0..3, or -1 for the first connected pad.</summary>
    public int PlayerIndex { get; set; } = -1;

    /// <summary>
    /// True: match by position (Xbox A, bottom → Switch B, bottom). False: match by
    /// letter (Xbox A → Switch A).
    /// </summary>
    public bool MatchButtonPositions { get; set; } = true;

    public float StickDeadzone { get; set; } = 0.12f;
    public float TriggerThreshold { get; set; } = 0.35f;
    public bool Rumble { get; set; } = true;

    /// <summary>0..1.</summary>
    public float RumbleStrength { get; set; } = 1.0f;

    /// <summary>
    /// Read from profiles saved by 1.0.6–1.0.10 only: their per-button gamepad layout. Loading turns
    /// each changed entry into a binding and clears this, so it isn't written back. Gamepad buttons
    /// are now bound like keys, and a bound one no longer presses its usual button.
    /// </summary>
    public List<PadButtonMapping>? ButtonMap { get; set; }

    /// <summary>Where the gamepad's left stick goes.</summary>
    public PadStickMapping LeftStick { get; set; } = new() { Target = PadStickTarget.LeftStick };

    /// <summary>Where the gamepad's right stick goes.</summary>
    public PadStickMapping RightStick { get; set; } = new() { Target = PadStickTarget.RightStick };

    /// <summary>The default layout, as a list (by position or by label).</summary>
    public static List<PadButtonMapping> DefaultButtonMap(bool byPosition) =>
    [
        new(GamepadButton.A, byPosition ? SwitchButton.B : SwitchButton.A),
        new(GamepadButton.B, byPosition ? SwitchButton.A : SwitchButton.B),
        new(GamepadButton.X, byPosition ? SwitchButton.Y : SwitchButton.X),
        new(GamepadButton.Y, byPosition ? SwitchButton.X : SwitchButton.Y),
        new(GamepadButton.LeftShoulder, SwitchButton.L),
        new(GamepadButton.RightShoulder, SwitchButton.R),
        new(GamepadButton.LeftTrigger, SwitchButton.ZL),
        new(GamepadButton.RightTrigger, SwitchButton.ZR),
        new(GamepadButton.Back, SwitchButton.Minus),
        new(GamepadButton.Start, SwitchButton.Plus),
        new(GamepadButton.Guide, SwitchButton.Home),
        new(GamepadButton.Share, SwitchButton.Capture),
        new(GamepadButton.LeftThumb, SwitchButton.LeftStick),
        new(GamepadButton.RightThumb, SwitchButton.RightStick),
        new(GamepadButton.DPadUp, SwitchButton.Up),
        new(GamepadButton.DPadDown, SwitchButton.Down),
        new(GamepadButton.DPadLeft, SwitchButton.Left),
        new(GamepadButton.DPadRight, SwitchButton.Right),
    ];
}

/// <summary>One entry of an old custom gamepad layout (see <see cref="GamepadSettings.ButtonMap"/>).</summary>
public sealed record PadButtonMapping(
    [property: JsonConverter(typeof(JsonStringEnumConverter<GamepadButton>))] GamepadButton Pad,
    [property: JsonConverter(typeof(JsonStringEnumConverter<SwitchButton>))] SwitchButton Target);

/// <summary>Where a gamepad stick goes on the Switch.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PadStickTarget>))]
public enum PadStickTarget
{
    LeftStick,
    RightStick,

    /// <summary>Tilting past halfway presses the D-pad (menus, 2D games).</summary>
    DPad,

    None,
}

/// <summary>Routing and direction of one gamepad stick.</summary>
public sealed class PadStickMapping
{
    public PadStickTarget Target { get; set; }
    public bool InvertX { get; set; }
    public bool InvertY { get; set; }

    public PadStickMapping Clone() => (PadStickMapping)MemberwiseClone();
}

[JsonConverter(typeof(JsonStringEnumConverter<MacroPlayMode>))]
public enum MacroPlayMode
{
    /// <summary>Plays <see cref="MacroDefinition.Repeat"/> times per press.</summary>
    Once,

    /// <summary>Loops while the key is held.</summary>
    WhileHeld,

    /// <summary>The first press starts looping, the next press stops it.</summary>
    Toggle,
}

public sealed class MacroStep
{
    [JsonConverter(typeof(JsonStringEnumConverter<SwitchButton>))]
    public SwitchButton Buttons { get; set; }

    public StickVector? LeftStick { get; set; }
    public StickVector? RightStick { get; set; }

    /// <summary>How long this step is held (10..60000 ms).</summary>
    public int DurationMs { get; set; } = 100;
}

public sealed class MacroDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "New macro";
    public List<MacroStep> Steps { get; set; } = [];
    public MacroPlayMode PlayMode { get; set; } = MacroPlayMode.Once;

    /// <summary>For <see cref="MacroPlayMode.Once"/>: repetitions per trigger (1..1000).</summary>
    public int Repeat { get; set; } = 1;
}

/// <summary>A complete mapping: keyboard, mouse, gamepad and macros.</summary>
public sealed class MappingProfile
{
    public int SchemaVersion { get; set; } = 1;
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "New profile";
    public string? Description { get; set; }
    public List<Binding> Bindings { get; set; } = [];
    public StickSettings Sticks { get; set; } = new();
    public MouseMotionMapping Mouse { get; set; } = new();
    public GamepadSettings Gamepad { get; set; } = new();
    public List<MacroDefinition> Macros { get; set; } = [];

    /// <summary>Shipped templates are read-only in the UI; edit a copy instead.</summary>
    [JsonIgnore]
    public bool IsBuiltIn { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<CaptureMode>))]
public enum CaptureMode
{
    /// <summary>Input is captured whichever window has focus (Switch on a TV, or a capture-card window).</summary>
    Global,

    /// <summary>Input is only captured while the companion window is focused.</summary>
    WhenAppFocused,
}

/// <summary>How capture behaves. Global app setting, not per profile.</summary>
public sealed class CaptureSettings
{
    public CaptureMode Mode { get; set; } = CaptureMode.Global;

    /// <summary>While capturing, mapped keys don't reach other apps.</summary>
    public bool BlockMappedKeys { get; set; } = true;

    /// <summary>While capturing with mouse motion mapped: hide and lock the cursor, block clicks.</summary>
    public bool LockMouse { get; set; } = true;

    public Hotkey ToggleHotkey { get; set; } = Hotkey.DefaultCaptureToggle;

    /// <summary>Stop capturing when the session locks or switches to the secure desktop (Ctrl+Alt+Del, UAC).</summary>
    public bool AutoReleaseOnSecureDesktop { get; set; } = true;
}
