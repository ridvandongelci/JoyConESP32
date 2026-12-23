using JoyConEsp.Companion.Device;

namespace JoyConEsp.Companion.Core.Discovery;

/// <summary>Lists the serial ports (and driverless USB-serial bridges) Windows knows about.</summary>
public interface ISerialPortEnumerator
{
    /// <summary>Takes a fresh snapshot. May take ~100 ms (WMI). Never throws.</summary>
    IReadOnlyList<SerialDeviceCandidate> Enumerate();
}
