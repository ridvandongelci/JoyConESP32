namespace JoyConEsp.Companion.Switch;

/// <summary>
/// Switch controller buttons. The bit values are the firmware's JC_BTN_* bits
/// and go on the wire unchanged (docs/PROTOCOL.md, SET_INPUT).
/// </summary>
[Flags]
public enum SwitchButton : uint
{
    None = 0,
    Y = 1u << 0,
    X = 1u << 1,
    B = 1u << 2,
    A = 1u << 3,
    RightSR = 1u << 4,
    RightSL = 1u << 5,
    R = 1u << 6,
    ZR = 1u << 7,
    Minus = 1u << 8,
    Plus = 1u << 9,
    RightStick = 1u << 10,
    LeftStick = 1u << 11,
    Home = 1u << 12,
    Capture = 1u << 13,
    Down = 1u << 16,
    Up = 1u << 17,
    Right = 1u << 18,
    Left = 1u << 19,
    LeftSR = 1u << 20,
    LeftSL = 1u << 21,
    L = 1u << 22,
    ZL = 1u << 23,
}

/// <summary>Emulated controller type. Values match the firmware's jc_type_t.</summary>
public enum ControllerType : byte
{
    LeftJoyCon = 1,
    RightJoyCon = 2,
    Pro = 3,
}

/// <summary>How a single emulated Joy-Con is held.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<JoyConGrip>))]
public enum JoyConGrip
{
    /// <summary>On its own, turned sideways like a small controller (the usual way with one Joy-Con).</summary>
    Sideways,

    /// <summary>Upright, as one half of a pair with another Joy-Con.</summary>
    Upright,
}

/// <summary>Stick position, each axis -1..1, +X right, +Y up.</summary>
public readonly record struct StickVector(float X, float Y)
{
    public static StickVector Center => default;

    public float Magnitude => MathF.Sqrt(X * X + Y * Y);

    /// <summary>Clamped to the unit circle.</summary>
    public StickVector Clamped()
    {
        float m = Magnitude;
        return m > 1f ? new StickVector(X / m, Y / m) : this;
    }
}

/// <summary>3-axis motion value in the controller frame (see docs/PROTOCOL.md).</summary>
public readonly record struct MotionVector(float X, float Y, float Z);

/// <summary>
/// Everything the app sends to the controller in one SET_INPUT.
/// Gyro is in degrees per second, Accel in g; null means "not provided".
/// </summary>
public readonly record struct ControllerInput(
    SwitchButton Buttons,
    StickVector LeftStick,
    StickVector RightStick,
    MotionVector? Gyro = null,
    MotionVector? Accel = null)
{
    public static ControllerInput Neutral => default;

    public bool IsNeutral =>
        Buttons == SwitchButton.None &&
        LeftStick == StickVector.Center &&
        RightStick == StickVector.Center &&
        Gyro is null && Accel is null;
}

public static class SwitchButtonInfo
{
    /// <summary>Buttons each controller type physically has.</summary>
    public static SwitchButton ValidFor(ControllerType type) => type switch
    {
        ControllerType.Pro => SwitchButton.Y | SwitchButton.X | SwitchButton.B | SwitchButton.A |
                              SwitchButton.R | SwitchButton.ZR | SwitchButton.Minus | SwitchButton.Plus |
                              SwitchButton.RightStick | SwitchButton.LeftStick | SwitchButton.Home |
                              SwitchButton.Capture | SwitchButton.Down | SwitchButton.Up |
                              SwitchButton.Right | SwitchButton.Left | SwitchButton.L | SwitchButton.ZL,
        ControllerType.LeftJoyCon => SwitchButton.Minus | SwitchButton.LeftStick | SwitchButton.Capture |
                                     SwitchButton.Down | SwitchButton.Up | SwitchButton.Right |
                                     SwitchButton.Left | SwitchButton.LeftSR | SwitchButton.LeftSL |
                                     SwitchButton.L | SwitchButton.ZL,
        ControllerType.RightJoyCon => SwitchButton.Y | SwitchButton.X | SwitchButton.B | SwitchButton.A |
                                      SwitchButton.RightSR | SwitchButton.RightSL | SwitchButton.R |
                                      SwitchButton.ZR | SwitchButton.Plus | SwitchButton.RightStick |
                                      SwitchButton.Home,
        _ => SwitchButton.None,
    };

    /// <summary>Short label as printed on the controller, e.g. "ZL", "+", "Home".</summary>
    public static string Label(SwitchButton b) => b switch
    {
        SwitchButton.Minus => "−",
        SwitchButton.Plus => "+",
        SwitchButton.RightStick => "R-stick press",
        SwitchButton.LeftStick => "L-stick press",
        SwitchButton.Down => "D-pad ↓",
        SwitchButton.Up => "D-pad ↑",
        SwitchButton.Right => "D-pad →",
        SwitchButton.Left => "D-pad ←",
        SwitchButton.LeftSR or SwitchButton.RightSR => "SR",
        SwitchButton.LeftSL or SwitchButton.RightSL => "SL",
        _ => b.ToString(),
    };
}
