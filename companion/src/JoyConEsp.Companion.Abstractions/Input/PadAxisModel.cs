using System.Text.Json.Serialization;

namespace JoyConEsp.Companion.Input;

/// <summary>
/// The HID axes a game controller can report its sticks on: Generic Desktop usages 0x30–0x37, and the
/// Simulation page's rudder, throttle, accelerator and brake (some Bluetooth pads send a stick there).
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<PadAxis>))]
public enum PadAxis
{
    /// <summary>No axis: that stick direction stays centred.</summary>
    None,
    X,
    Y,
    Z,
    Rx,
    Ry,
    Rz,
    Slider,
    Dial,
    Rudder,
    Throttle,
    Accelerator,
    Brake,
}

/// <summary>
/// Which HID axis drives one stick direction. The axis reads −1..1 the HID way (towards its maximum is +1,
/// so most pads read +1 for right and for down); <see cref="Invert"/> flips it so that +1 means right or up.
/// </summary>
public sealed record PadAxisBinding(PadAxis Axis, bool Invert);

/// <summary>
/// Which HID axes a gamepad model reports its sticks on, set up by the user on the Gamepad tab
/// ("push right, left, up, down"). Saved per model (<see cref="PadAxesSnapshot.DeviceKey"/>). A stick
/// left null keeps the automatic mapping.
/// </summary>
public sealed class PadAxisLayout
{
    /// <summary>The controller's name when it was set up, for the settings file and the UI.</summary>
    public string? Name { get; set; }

    public PadAxisBinding? LeftX { get; set; }
    public PadAxisBinding? LeftY { get; set; }
    public PadAxisBinding? RightX { get; set; }
    public PadAxisBinding? RightY { get; set; }

    [JsonIgnore] public bool HasLeft => LeftX is not null && LeftY is not null;
    [JsonIgnore] public bool HasRight => RightX is not null && RightY is not null;
    [JsonIgnore] public bool IsEmpty => LeftX is null && LeftY is null && RightX is null && RightY is null;

    /// <summary>True if any stick reads <paramref name="axis"/>.</summary>
    public bool Uses(PadAxis axis) => axis != PadAxis.None && (LeftX?.Axis == axis || LeftY?.Axis == axis || RightX?.Axis == axis || RightY?.Axis == axis);

    public PadAxisLayout Clone() => (PadAxisLayout)MemberwiseClone();
}

/// <summary>
/// The raw axes of the HID gamepad in use right now, for the stick set-up. <see cref="Values"/> is indexed
/// by <see cref="PadAxis"/> (the HID way, −1..1, see <see cref="PadAxisBinding"/>); NaN where the pad has no such axis.
/// </summary>
public sealed record PadAxesSnapshot(string DeviceKey, string Name, float[] Values)
{
    public float this[PadAxis axis] => Values[(int)axis];

    public bool Has(PadAxis axis) => axis != PadAxis.None && !float.IsNaN(Values[(int)axis]);

    /// <summary>"VID:PID" in hex, e.g. "054C:0CE6".</summary>
    public static string KeyFor(ushort vendorId, ushort productId) => $"{vendorId:X4}:{productId:X4}";

    public static float[] EmptyValues()
    {
        var v = new float[Enum.GetValues<PadAxis>().Length];
        Array.Fill(v, float.NaN);
        return v;
    }
}
