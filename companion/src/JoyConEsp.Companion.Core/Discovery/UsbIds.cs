using System.Globalization;
using System.Text.RegularExpressions;
using JoyConEsp.Companion.Device;

namespace JoyConEsp.Companion.Core.Discovery;

/// <summary>VID, PID, interface and serial parsed from a PnP device instance id.</summary>
/// <param name="VendorId">USB vendor id.</param>
/// <param name="ProductId">USB product id.</param>
/// <param name="Interface">Interface number for composite devices (MI_xx), or null.</param>
/// <param name="SerialNumber">The device serial, when the instance id contains a real one.</param>
public readonly record struct UsbDeviceId(ushort VendorId, ushort ProductId, int? Interface, string? SerialNumber);

/// <summary>Parses PnP ids and recognises the USB-serial bridges used on ESP32 boards.</summary>
public static partial class UsbIds
{
    /// <summary>WCH (CH340, CH9102).</summary>
    public const ushort VidWch = 0x1A86;

    /// <summary>Silicon Labs (CP210x).</summary>
    public const ushort VidSiliconLabs = 0x10C4;

    /// <summary>FTDI.</summary>
    public const ushort VidFtdi = 0x0403;

    /// <summary>Espressif (built-in USB-Serial/JTAG of the S3/C3/C6/H2).</summary>
    public const ushort VidEspressif = 0x303A;

    /// <summary>Vendor ids whose devices are shown even without a driver.</summary>
    public static IReadOnlyList<ushort> BridgeVendors { get; } = [VidWch, VidSiliconLabs, VidFtdi, VidEspressif];

    /// <summary>
    /// Parses "USB\VID_1A86&amp;PID_55D4\5434012345", "USB\VID_303A&amp;PID_1001&amp;MI_00\6&amp;..." or
    /// "FTDIBUS\VID_0403+PID_6001+A50285BIA\0000". Returns null when there's no VID/PID.
    /// </summary>
    public static UsbDeviceId? Parse(string? instanceId)
    {
        if (string.IsNullOrEmpty(instanceId))
        {
            return null;
        }

        Match m = VidPidRegex().Match(instanceId);
        if (!m.Success)
        {
            return null;
        }

        ushort vid = ushort.Parse(m.Groups["vid"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        ushort pid = ushort.Parse(m.Groups["pid"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        int? mi = m.Groups["mi"].Success ? int.Parse(m.Groups["mi"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture) : null;

        string? serial = null;
        if (instanceId.StartsWith("FTDIBUS", StringComparison.OrdinalIgnoreCase))
        {
            // FTDIBUS\VID_0403+PID_6001+A50285BIA\0000: FTDI appends the port letter to the serial.
            string[] plus = instanceId.Split('\\')[1].Split('+');
            if (plus.Length >= 3 && plus[2].Length > 1)
            {
                string s = plus[2];
                serial = s.Length == 9 && char.IsAsciiLetterUpper(s[^1]) ? s[..^1] : s;
            }
        }
        else
        {
            string[] parts = instanceId.Split('\\');

            // Windows generates instance ids with '&' when the device has no serial number.
            if (parts.Length >= 3 && mi is null && parts[2].Length > 0 && !parts[2].Contains('&', StringComparison.Ordinal))
            {
                serial = parts[2];
            }
        }

        return new UsbDeviceId(vid, pid, mi, serial);
    }

    /// <summary>Which ESP32 USB-serial bridge a VID:PID is, or Unknown.</summary>
    public static UsbBridgeKind Classify(ushort vid, ushort pid) => (vid, pid) switch
    {
        (VidWch, 0x55D4 or 0x55D3 or 0x55D5 or 0x55D8) => UsbBridgeKind.Ch9102,
        (VidWch, 0x7523 or 0x7522 or 0x5523) => UsbBridgeKind.Ch340,
        (VidSiliconLabs, 0xEA60 or 0xEA70 or 0xEA71) => UsbBridgeKind.Cp210x,
        (VidFtdi, 0x6001 or 0x6010 or 0x6014 or 0x6015) => UsbBridgeKind.Ftdi,
        (VidEspressif, 0x1001) => UsbBridgeKind.EspressifUsbJtag,
        _ => UsbBridgeKind.Unknown,
    };

    /// <summary>A short chip name for UI text ("CH9102", "CP210x").</summary>
    public static string BridgeName(UsbBridgeKind kind) => kind switch
    {
        UsbBridgeKind.Ch9102 => "CH9102",
        UsbBridgeKind.Ch340 => "CH340",
        UsbBridgeKind.Cp210x => "CP210x",
        UsbBridgeKind.Ftdi => "FTDI",
        UsbBridgeKind.EspressifUsbJtag => "Espressif USB",
        _ => "USB-serial",
    };

    /// <summary>Where to get a driver for a bridge with no driver installed.</summary>
    public static string DriverHint(UsbBridgeKind kind) => kind switch
    {
        UsbBridgeKind.Ch9102 or UsbBridgeKind.Ch340 => "Install the WCH CH34x/CH9102 driver (wch-ic.com), then plug the board in again.",
        UsbBridgeKind.Cp210x => "Install the Silicon Labs CP210x driver, then plug the board in again.",
        UsbBridgeKind.Ftdi => "Install the FTDI VCP driver, then plug the board in again.",
        _ => "Windows has no driver for this USB-serial chip. Install its driver, then plug the board in again.",
    };

    /// <summary>"COM4" from "USB-Enhanced-SERIAL CH9102 (COM4)", or null.</summary>
    public static string? PortNameFromFriendlyName(string? friendlyName)
    {
        if (friendlyName is null)
        {
            return null;
        }

        Match m = ComRegex().Match(friendlyName);
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : null;
    }

    /// <summary>Numeric part of "COM12" for sorting (int.MaxValue when absent).</summary>
    public static int PortNumber(string portName) =>
        portName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) &&
        int.TryParse(portName.AsSpan(3), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)
            ? n
            : int.MaxValue;

    [GeneratedRegex(@"VID_(?<vid>[0-9A-F]{4})[&+]PID_(?<pid>[0-9A-F]{4})(?:&MI_(?<mi>[0-9A-F]{2}))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VidPidRegex();

    [GeneratedRegex(@"\((COM\d+)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ComRegex();
}
