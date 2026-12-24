using JoyConEsp.Companion.Input.Mapping;

namespace JoyConEsp.Companion.Input.Platform.Hid;

/// <summary>Which face-button order a HID pad uses (decides how its button numbers map to Xbox positions).</summary>
internal enum HidPadLayout
{
    /// <summary>Unknown pad: buttons 1..14 = A, B, X, Y, LB, RB, LT, RT, Back, Start, L3, R3, Guide, Share.</summary>
    Generic,

    /// <summary>PlayStation: Square, Cross, Circle, Triangle, L1, R1, L2, R2, Share, Options, L3, R3, PS, Touchpad.</summary>
    Sony,

    /// <summary>Switch Pro Controller in simple HID mode: B, A, Y, X, L, R, ZL, ZR, −, +, L3, R3, Home, Capture.</summary>
    Nintendo,
}

/// <summary>
/// One analog axis. The centre is taken from the first reading when it's near the middle of the
/// logical range (sticks rest off-centre: a Switch Pro Controller's left stick rests near 1850 of
/// 4095, and its calibration lives in the controller's flash). The usable reach on each side starts at
/// 70 % of the distance to the end (real sticks rarely get there) and grows to the largest deflection
/// seen, so full tilt reads 1 on any stick.
/// </summary>
internal sealed class HidAxis
{
    public const float InitialReach = 0.70f;
    /// <summary>A first reading further than this (share of the half-range) from the middle isn't trusted as the centre.</summary>
    public const float MaxCentreOffset = 0.30f;

    private float _centre;
    private float _reachPos, _reachNeg, _limitPos, _limitNeg;
    private bool _centred, _parked;
    private int _parkedAt;

    public HidAxis(int min, int max)
    {
        Min = min;
        Max = max;
        SetCentre((min + (float)max) / 2f);
    }

    public int Min { get; }
    public int Max { get; }

    private void SetCentre(float centre)
    {
        _centre = centre;
        _limitPos = Math.Max(1f, Max - centre);
        _limitNeg = Math.Max(1f, centre - Min);
        _reachPos = Math.Max(1f, _limitPos * InitialReach);
        _reachNeg = Math.Max(1f, _limitNeg * InitialReach);
    }

    /// <summary>-1..1 (towards min → -1, towards max → +1).</summary>
    public float Normalize(int raw)
    {
        if (!_centred)
        {
            _centred = true;
            float mid = (Min + (float)Max) / 2f, half = Math.Max(1f, (Max - (float)Min) / 2f);
            if (Math.Abs(raw - mid) <= half * MaxCentreOffset) SetCentre(raw);
            // Exactly at one end from the start: an unused axis some pads park there (a cheap Bluetooth pad
            // sends Rz = -127 forever), or a trigger at rest. It reads centred until it moves.
            _parked = raw == Min || raw == Max;
            _parkedAt = raw;
        }
        if (_parked)
        {
            if (raw == _parkedAt) return 0f;
            _parked = false;
        }
        float d = raw - _centre;
        if (d >= 0)
        {
            if (d > _reachPos) _reachPos = Math.Min(d, _limitPos);
            return Math.Clamp(d / _reachPos, 0f, 1f);
        }
        if (-d > _reachNeg) _reachNeg = Math.Min(-d, _limitNeg);
        return Math.Clamp(d / _reachNeg, -1f, 0f);
    }

    /// <summary>0..1 (for triggers: min → 0, max → 1).</summary>
    public float Normalize01(int raw) => Math.Clamp((raw - (float)Min) / Math.Max(1f, Max - (float)Min), 0f, 1f);
}

/// <summary>
/// Some pads (a Bluetooth pad, 0075:0100) send each D-pad direction twice: on the hat and as a button
/// (13–16, where most pads put Home and Capture), so the D-pad pressed Home. A button numbered 13 or more
/// that goes down in the same report as the hat moves is taken as such a copy and ignored; pressed on its
/// own later, it counts as a real button again.
/// </summary>
internal sealed class HatCopyFilter
{
    /// <summary>Buttons 13..64: the low twelve are the face, shoulder, trigger, menu and stick buttons on every layout.</summary>
    private const ulong Candidates = ~((1UL << 12) - 1);

    private ulong _previous, _copies;
    private int _previousHat = -1;

    /// <summary>Button numbers taken as D-pad copies (bit n-1 = button n).</summary>
    public ulong Copies => _copies;

    /// <param name="raw">HID buttons held (bit n-1 = button n).</param>
    /// <param name="hat">The hat's position, 0..7 clockwise from up; anything else = centred.</param>
    /// <returns><paramref name="raw"/> without the D-pad copies.</returns>
    public ulong Filter(ulong raw, int hat)
    {
        if ((uint)hat >= 8) hat = -1;
        ulong pressed = raw & ~_previous;
        if (hat != _previousHat && hat >= 0) _copies |= pressed & Candidates;
        else _copies &= ~pressed; // went down without the hat: a real button
        _previous = raw;
        _previousHat = hat;
        return raw & ~_copies;
    }
}

/// <summary>Turns HID pad reports into <see cref="GamepadState"/> (Xbox positions).</summary>
internal static class HidPadMapper
{
    public const ushort NintendoVid = 0x057E, SonyVid = 0x054C;
    public const ushort SwitchProPid = 0x2009;

    private static readonly GamepadButton[] s_generic =
    [
        GamepadButton.A, GamepadButton.B, GamepadButton.X, GamepadButton.Y,
        GamepadButton.LeftShoulder, GamepadButton.RightShoulder, GamepadButton.LeftTrigger, GamepadButton.RightTrigger,
        GamepadButton.Back, GamepadButton.Start, GamepadButton.LeftThumb, GamepadButton.RightThumb,
        GamepadButton.Guide, GamepadButton.Share,
    ];

    private static readonly GamepadButton[] s_sony =
    [
        GamepadButton.X, GamepadButton.A, GamepadButton.B, GamepadButton.Y,
        GamepadButton.LeftShoulder, GamepadButton.RightShoulder, GamepadButton.LeftTrigger, GamepadButton.RightTrigger,
        GamepadButton.Back, GamepadButton.Start, GamepadButton.LeftThumb, GamepadButton.RightThumb,
        GamepadButton.Guide, GamepadButton.Share,
    ];

    // Nintendo labels sit at the opposite positions to Xbox: B is bottom (Xbox A), A is right (Xbox B)…
    private static readonly GamepadButton[] s_nintendo =
    [
        GamepadButton.A, GamepadButton.B, GamepadButton.X, GamepadButton.Y,
        GamepadButton.LeftShoulder, GamepadButton.RightShoulder, GamepadButton.LeftTrigger, GamepadButton.RightTrigger,
        GamepadButton.Back, GamepadButton.Start, GamepadButton.LeftThumb, GamepadButton.RightThumb,
        GamepadButton.Guide, GamepadButton.Share,
    ];

    /// <summary>The <see cref="PadAxis"/> of a HID usage; None for anything else (the hat, wheels…).</summary>
    public static PadAxis AxisFor(ushort page, ushort usage) => page switch
    {
        HidNative.UsagePageGenericDesktop => AxisFor(usage),
        HidNative.UsagePageSimulation => usage switch
        {
            HidNative.UsageRudder => PadAxis.Rudder,
            HidNative.UsageThrottle => PadAxis.Throttle,
            HidNative.UsageAccelerator => PadAxis.Accelerator,
            HidNative.UsageBrake => PadAxis.Brake,
            _ => PadAxis.None,
        },
        _ => PadAxis.None,
    };

    /// <summary>The <see cref="PadAxis"/> of a HID Generic Desktop usage; None for anything else (the hat, wheels…).</summary>
    public static PadAxis AxisFor(ushort usage) => usage switch
    {
        HidNative.UsageX => PadAxis.X,
        HidNative.UsageY => PadAxis.Y,
        HidNative.UsageZ => PadAxis.Z,
        HidNative.UsageRx => PadAxis.Rx,
        HidNative.UsageRy => PadAxis.Ry,
        HidNative.UsageRz => PadAxis.Rz,
        HidNative.UsageSlider => PadAxis.Slider,
        HidNative.UsageDial => PadAxis.Dial,
        _ => PadAxis.None,
    };

    /// <summary>
    /// Puts the sticks the user set up on the axes they chose. <paramref name="raw"/> is indexed by
    /// <see cref="PadAxis"/>, −1..1 the HID way (NaN = the pad has no such axis). Sticks without a
    /// setting keep what the automatic mapping gave them.
    /// </summary>
    public static void ApplyAxisLayout(PadAxisLayout layout, ReadOnlySpan<float> raw, ref GamepadState pad)
    {
        if (layout.LeftX is { } lx) pad.LeftX = Read(lx, raw);
        if (layout.LeftY is { } ly) pad.LeftY = Read(ly, raw);
        if (layout.RightX is { } rx) pad.RightX = Read(rx, raw);
        if (layout.RightY is { } ry) pad.RightY = Read(ry, raw);
    }

    private static float Read(PadAxisBinding binding, ReadOnlySpan<float> raw)
    {
        int i = (int)binding.Axis;
        if (binding.Axis == PadAxis.None || i >= raw.Length || float.IsNaN(raw[i])) return 0f;
        return Math.Clamp(binding.Invert ? -raw[i] : raw[i], -1f, 1f);
    }

    public static HidPadLayout LayoutFor(ushort vid) => vid switch
    {
        NintendoVid => HidPadLayout.Nintendo,
        SonyVid => HidPadLayout.Sony,
        _ => HidPadLayout.Generic,
    };

    /// <summary>A friendly name when the device doesn't give a useful one.</summary>
    public static string? KnownName(ushort vid, ushort pid) => (vid, pid) switch
    {
        (NintendoVid, SwitchProPid) => "Switch Pro Controller",
        (NintendoVid, 0x2006) => "Joy-Con (L)",
        (NintendoVid, 0x2007) => "Joy-Con (R)",
        (SonyVid, 0x05C4 or 0x09CC) => "DualShock 4",
        (SonyVid, 0x0CE6) => "DualSense",
        (SonyVid, 0x0DF2) => "DualSense Edge",
        _ => null,
    };

    /// <summary>
    /// Sets the buttons for the pressed HID button numbers (1-based usages). Mapped triggers read as fully
    /// pressed. Buttons 15 to 24 past the layout's own list come through by number (<see cref="GamepadButton.Button15"/>…).
    /// </summary>
    public static void ApplyButtons(HidPadLayout layout, ReadOnlySpan<ushort> pressedUsages, ref GamepadState pad)
    {
        var map = layout switch
        {
            HidPadLayout.Sony => s_sony,
            HidPadLayout.Nintendo => s_nintendo,
            _ => s_generic,
        };
        uint bits = 0;
        float lt = 0, rt = 0;
        foreach (var usage in pressedUsages)
        {
            int i = usage - 1;
            if ((uint)i >= (uint)map.Length)
            {
                if (NumberedPadButtons.For(usage) is { } numbered) bits |= GamepadState.Bit(numbered);
                continue;
            }
            var b = map[i];
            if (b == GamepadButton.LeftTrigger) lt = 1;
            else if (b == GamepadButton.RightTrigger) rt = 1;
            else bits |= GamepadState.Bit(b);
        }
        pad.Buttons = (pad.Buttons & DPadBits) | bits;
        pad.LeftTrigger = lt;
        pad.RightTrigger = rt;
    }

    /// <summary>Bit n-1 for each pressed HID button n (1..64).</summary>
    public static ulong RawMask(ReadOnlySpan<ushort> pressedUsages)
    {
        ulong mask = 0;
        foreach (var u in pressedUsages)
        {
            if (u is >= 1 and <= 64) mask |= 1UL << (u - 1);
        }
        return mask;
    }

    /// <summary>The HID button numbers in <paramref name="mask"/>, lowest first.</summary>
    public static IEnumerable<ushort> Usages(ulong mask)
    {
        for (int i = 0; i < 64; i++)
        {
            if ((mask & (1UL << i)) != 0) yield return (ushort)(i + 1);
        }
    }

    /// <summary>
    /// Buttons from the user's set-up: <paramref name="map"/> gives each gamepad button's HID number;
    /// unlisted buttons do nothing. With a hat the D-pad comes from it (see <see cref="ApplyHat"/>),
    /// otherwise from the D-pad buttons in the map. Buttons 15 to 24 that the map doesn't use come through
    /// by number when held in <paramref name="numbered"/> (the buttons without D-pad copies).
    /// </summary>
    public static void ApplyButtonLayout(IReadOnlyDictionary<GamepadButton, int> map, ulong raw, bool hasHat, ref GamepadState pad, ulong numbered = 0)
    {
        uint bits = 0;
        float lt = 0, rt = 0;
        foreach (var (button, number) in map)
        {
            if (number is >= 1 and <= 64) numbered &= ~(1UL << (number - 1));
        }
        for (int n = NumberedPadButtons.First; n <= NumberedPadButtons.Last; n++)
        {
            if ((numbered & (1UL << (n - 1))) != 0) bits |= GamepadState.Bit(NumberedPadButtons.For(n)!.Value);
        }
        foreach (var (button, number) in map)
        {
            if (number is < 1 or > 64 || (raw & (1UL << (number - 1))) == 0) continue;
            if (button == GamepadButton.LeftTrigger) lt = 1;
            else if (button == GamepadButton.RightTrigger) rt = 1;
            else bits |= GamepadState.Bit(button);
        }
        if (hasHat) bits = (bits & ~DPadBits) | (pad.Buttons & DPadBits);
        pad.Buttons = bits;
        pad.LeftTrigger = lt;
        pad.RightTrigger = rt;
    }

    public static readonly uint DPadBits =
        GamepadState.Bit(GamepadButton.DPadUp) | GamepadState.Bit(GamepadButton.DPadDown) |
        GamepadState.Bit(GamepadButton.DPadLeft) | GamepadState.Bit(GamepadButton.DPadRight);

    /// <summary>
    /// Sets the D-pad from a hat switch. <paramref name="position"/> counts clockwise from up, in
    /// eighths (0 = up, 2 = right…) or quarters when <paramref name="positions"/> is 4; anything else is centred.
    /// </summary>
    public static void ApplyHat(int position, int positions, ref GamepadState pad)
    {
        uint bits = 0;
        if (positions == 4) position = (uint)position < 4 ? position * 2 : -1;
        if ((uint)position < 8)
        {
            if (position is 7 or 0 or 1) bits |= GamepadState.Bit(GamepadButton.DPadUp);
            if (position is 1 or 2 or 3) bits |= GamepadState.Bit(GamepadButton.DPadRight);
            if (position is 3 or 4 or 5) bits |= GamepadState.Bit(GamepadButton.DPadDown);
            if (position is 5 or 6 or 7) bits |= GamepadState.Bit(GamepadButton.DPadLeft);
        }
        pad.Buttons = (pad.Buttons & ~DPadBits) | bits;
    }

    /// <summary>12-bit stick axes for the full (0x30) report.</summary>
    public static HidAxis[] NewFullReportAxes() => [new(0, 4095), new(0, 4095), new(0, 4095), new(0, 4095)];

    /// <summary>
    /// Parses a Switch controller's full input report (0x30, 0x31…: what it sends once a host, such as
    /// Steam, has switched it from simple mode). Byte 0 is the report id. Returns false if too short.
    /// </summary>
    public static bool TryParseNintendoFull(ReadOnlySpan<byte> r, HidAxis[] axes, ref GamepadState pad)
    {
        if (r.Length < 12) return false;
        byte right = r[3], shared = r[4], left = r[5];
        uint b = 0;
        // By position: Nintendo B (bottom) = Xbox A, A (right) = Xbox B, Y (left) = Xbox X, X (top) = Xbox Y.
        if ((right & 0x04) != 0) b |= GamepadState.Bit(GamepadButton.A);
        if ((right & 0x08) != 0) b |= GamepadState.Bit(GamepadButton.B);
        if ((right & 0x01) != 0) b |= GamepadState.Bit(GamepadButton.X);
        if ((right & 0x02) != 0) b |= GamepadState.Bit(GamepadButton.Y);
        if ((right & 0x40) != 0) b |= GamepadState.Bit(GamepadButton.RightShoulder);
        if ((left & 0x40) != 0) b |= GamepadState.Bit(GamepadButton.LeftShoulder);
        if ((shared & 0x01) != 0) b |= GamepadState.Bit(GamepadButton.Back);
        if ((shared & 0x02) != 0) b |= GamepadState.Bit(GamepadButton.Start);
        if ((shared & 0x04) != 0) b |= GamepadState.Bit(GamepadButton.RightThumb);
        if ((shared & 0x08) != 0) b |= GamepadState.Bit(GamepadButton.LeftThumb);
        if ((shared & 0x10) != 0) b |= GamepadState.Bit(GamepadButton.Guide);
        if ((shared & 0x20) != 0) b |= GamepadState.Bit(GamepadButton.Share);
        if ((left & 0x01) != 0) b |= GamepadState.Bit(GamepadButton.DPadDown);
        if ((left & 0x02) != 0) b |= GamepadState.Bit(GamepadButton.DPadUp);
        if ((left & 0x04) != 0) b |= GamepadState.Bit(GamepadButton.DPadRight);
        if ((left & 0x08) != 0) b |= GamepadState.Bit(GamepadButton.DPadLeft);
        pad.Buttons = b;
        pad.LeftTrigger = (left & 0x80) != 0 ? 1 : 0;
        pad.RightTrigger = (right & 0x80) != 0 ? 1 : 0;

        // 12-bit sticks, larger = right / up.
        int lx = r[6] | ((r[7] & 0x0F) << 8), ly = (r[7] >> 4) | (r[8] << 4);
        int rx = r[9] | ((r[10] & 0x0F) << 8), ry = (r[10] >> 4) | (r[11] << 4);
        pad.LeftX = axes[0].Normalize(lx);
        pad.LeftY = axes[1].Normalize(ly);
        pad.RightX = axes[2].Normalize(rx);
        pad.RightY = axes[3].Normalize(ry);
        pad.Connected = true;
        return true;
    }

    /// <summary>Raw HID value → signed when the logical range is signed (HidP returns the bits unextended).</summary>
    public static int SignExtend(uint value, int bitSize, bool signed)
    {
        if (!signed || bitSize is <= 0 or >= 32) return (int)value;
        uint sign = 1u << (bitSize - 1);
        value &= (sign << 1) - 1;
        return (int)((value ^ sign) - sign);
    }
}
