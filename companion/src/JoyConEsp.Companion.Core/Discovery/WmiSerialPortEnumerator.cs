using System.IO.Ports;
using System.Management;
using JoyConEsp.Companion.Device;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoyConEsp.Companion.Core.Discovery;

/// <summary>
/// Enumerates COM ports through WMI (Win32_PnPEntity) so each port comes with its USB
/// VID/PID, serial number and driver status. Falls back to <see cref="SerialPort.GetPortNames"/>
/// when WMI is unavailable, and adds any port WMI missed.
/// </summary>
public sealed class WmiSerialPortEnumerator : ISerialPortEnumerator
{
    /// <summary>The "Ports (COM &amp; LPT)" device class.</summary>
    public const string PortsClassGuid = "{4d36e978-e325-11ce-bfc1-08002be10318}";

    private readonly ILogger _logger;
    private bool _wmiWarningLogged;

    /// <summary>Creates the enumerator.</summary>
    public WmiSerialPortEnumerator(ILogger<WmiSerialPortEnumerator>? logger = null) =>
        _logger = logger ?? NullLogger<WmiSerialPortEnumerator>.Instance;

    /// <inheritdoc />
    public IReadOnlyList<SerialDeviceCandidate> Enumerate()
    {
        var result = new List<SerialDeviceCandidate>();
        try
        {
            result.AddRange(QueryWmi());
        }
        catch (Exception ex)
        {
            if (!_wmiWarningLogged)
            {
                _wmiWarningLogged = true;
                _logger.LogWarning(ex, "WMI device query failed; falling back to the plain COM port list");
            }
        }

        try
        {
            foreach (string name in SerialPort.GetPortNames().Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!result.Any(c => string.Equals(c.PortName, name, StringComparison.OrdinalIgnoreCase)))
                {
                    result.Add(new SerialDeviceCandidate { PortName = name.ToUpperInvariant(), FriendlyName = name.ToUpperInvariant() });
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "SerialPort.GetPortNames failed");
        }

        return Sort(result);
    }

    /// <summary>Known ESP32 bridges first, then by COM number; driverless entries last in each group.</summary>
    public static IReadOnlyList<SerialDeviceCandidate> Sort(IEnumerable<SerialDeviceCandidate> candidates) =>
        candidates
            .OrderBy(c => c.IsLikelyEsp32 ? 0 : 1)
            .ThenBy(c => c.PortName.Length == 0 ? int.MaxValue : UsbIds.PortNumber(c.PortName))
            .ThenBy(c => c.PortName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private List<SerialDeviceCandidate> QueryWmi()
    {
        string vendorFilter = string.Join(
            " OR ",
            UsbIds.BridgeVendors.Select(v => $"DeviceID LIKE 'USB\\\\VID_{v:X4}%'"));
        string query =
            "SELECT DeviceID, Name, ClassGuid, ConfigManagerErrorCode FROM Win32_PnPEntity " +
            $"WHERE ClassGuid = '{PortsClassGuid}' OR {vendorFilter}";

        var ports = new List<SerialDeviceCandidate>();
        var driverless = new List<SerialDeviceCandidate>();
        using var searcher = new ManagementObjectSearcher(query);
        searcher.Options.Timeout = TimeSpan.FromSeconds(5);
        using ManagementObjectCollection results = searcher.Get();
        foreach (ManagementBaseObject baseObj in results)
        {
            using ManagementBaseObject obj = baseObj;
            string? deviceId = obj["DeviceID"] as string;
            string? name = obj["Name"] as string;
            string? classGuid = obj["ClassGuid"] as string;
            int errorCode = obj["ConfigManagerErrorCode"] is uint code ? (int)code : 0;
            bool isPortsClass = string.Equals(classGuid, PortsClassGuid, StringComparison.OrdinalIgnoreCase);

            UsbDeviceId? usb = UsbIds.Parse(deviceId);
            string? portName = isPortsClass ? UsbIds.PortNameFromFriendlyName(name) : null;
            if (isPortsClass && portName is null && name?.Contains("LPT", StringComparison.OrdinalIgnoreCase) == true)
            {
                continue; // printer port
            }

            string? serial = usb?.SerialNumber;
            if (usb is { Interface: not null } && serial is null && baseObj is ManagementObject mo)
            {
                serial = TryGetParentSerial(mo);
            }

            var bridge = usb is { } u ? UsbIds.Classify(u.VendorId, u.ProductId) : UsbBridgeKind.Unknown;
            var candidate = new SerialDeviceCandidate
            {
                PortName = portName ?? "",
                FriendlyName = string.IsNullOrWhiteSpace(name) ? (portName ?? "USB-serial device") : name.Trim(),
                VendorId = usb?.VendorId,
                ProductId = usb?.ProductId,
                InstanceId = deviceId,
                SerialNumber = serial,
                Bridge = bridge,
                DriverErrorCode = errorCode != 0 ? errorCode : null,
            };

            if (portName is not null)
            {
                ports.Add(candidate);
            }
            else if (errorCode != 0 && usb is { } id && (id.Interface ?? 0) == 0)
            {
                driverless.Add(candidate);
            }
        }

        // A driverless entry only matters if the same chip has no working COM port.
        foreach (SerialDeviceCandidate d in driverless)
        {
            if (!ports.Any(p => p.VendorId == d.VendorId && p.ProductId == d.ProductId && p.DriverErrorCode is null))
            {
                ports.Add(d);
            }
        }

        return ports;
    }

    private string? TryGetParentSerial(ManagementObject device)
    {
        try
        {
            using ManagementBaseObject inParams = device.GetMethodParameters("GetDeviceProperties");
            inParams["devicePropertyKeys"] = new[] { "DEVPKEY_Device_Parent" };
            using ManagementBaseObject? outParams = device.InvokeMethod("GetDeviceProperties", inParams, null);
            if (outParams?["deviceProperties"] is ManagementBaseObject[] { Length: > 0 } props)
            {
                string? parent = props[0]["Data"] as string;
                foreach (ManagementBaseObject p in props)
                {
                    p.Dispose();
                }

                return UsbIds.Parse(parent)?.SerialNumber;
            }
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "Couldn't read the parent device of a composite USB device");
        }

        return null;
    }
}
