using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Core.Protocol;

/// <summary>Raw motion axes as sent in SET_INPUT.</summary>
/// <param name="X">X axis.</param>
/// <param name="Y">Y axis.</param>
/// <param name="Z">Z axis.</param>
public readonly record struct RawMotion(short X, short Y, short Z);

/// <summary>
/// The SET_INPUT payload in wire units (docs/PROTOCOL.md, "SET_INPUT payload").
/// Two reports are equal exactly when they produce the same bytes.
/// </summary>
/// <param name="Buttons">JC_BTN_* bitmask (reserved bits cleared).</param>
/// <param name="LeftX">Left stick X, -32767..32767.</param>
/// <param name="LeftY">Left stick Y.</param>
/// <param name="RightX">Right stick X.</param>
/// <param name="RightY">Right stick Y.</param>
/// <param name="Gyro">Angular rate in 0.1 °/s, or null.</param>
/// <param name="Accel">Acceleration in mg, or null.</param>
public readonly record struct InputReport(
    uint Buttons,
    short LeftX,
    short LeftY,
    short RightX,
    short RightY,
    RawMotion? Gyro = null,
    RawMotion? Accel = null)
{
    /// <summary>Payload length without motion.</summary>
    public const int BaseLength = 17;

    /// <summary>Bytes added per motion vector.</summary>
    public const int MotionLength = 6;

    /// <summary>Nothing pressed, sticks centred, no motion.</summary>
    public bool IsNeutral => Buttons == 0 && LeftX == 0 && LeftY == 0 && RightX == 0 && RightY == 0 && Gyro is null && Accel is null;

    /// <summary>Converts app units (sticks -1..1, gyro °/s, accel g) to wire units.</summary>
    public static InputReport FromInput(in ControllerInput input) => new(
        (uint)input.Buttons & ProtocolConstants.ValidButtonMask,
        StickToWire(input.LeftStick.X),
        StickToWire(input.LeftStick.Y),
        StickToWire(input.RightStick.X),
        StickToWire(input.RightStick.Y),
        input.Gyro is { } g ? new RawMotion(ScaleToShort(g.X, 10f), ScaleToShort(g.Y, 10f), ScaleToShort(g.Z, 10f)) : null,
        input.Accel is { } a ? new RawMotion(ScaleToShort(a.X, 1000f), ScaleToShort(a.Y, 1000f), ScaleToShort(a.Z, 1000f)) : null);

    /// <summary>Converts back to app units (for the simulator and tests).</summary>
    public ControllerInput ToInput() => new(
        (SwitchButton)Buttons,
        new StickVector(LeftX / 32767f, LeftY / 32767f),
        new StickVector(RightX / 32767f, RightY / 32767f),
        Gyro is { } g ? new MotionVector(g.X / 10f, g.Y / 10f, g.Z / 10f) : null,
        Accel is { } a ? new MotionVector(a.X / 1000f, a.Y / 1000f, a.Z / 1000f) : null);

    /// <summary>Stick axis -1..1 → -32767..32767 (rounded, clamped; NaN → 0).</summary>
    public static short StickToWire(float v) => ScaleToShort(v, 32767f);

    private static short ScaleToShort(float v, float scale)
    {
        if (float.IsNaN(v))
        {
            return 0;
        }

        float s = MathF.Round(v * scale, MidpointRounding.AwayFromZero);
        return (short)Math.Clamp(s, -32767f, 32767f);
    }
}
