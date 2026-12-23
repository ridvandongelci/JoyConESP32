using System.Diagnostics;
using JoyConEsp.Companion.Core.Discovery;
using JoyConEsp.Companion.Device;
using Xunit.Abstractions;

namespace JoyConEsp.Companion.Core.Tests.Discovery;

/// <summary>Runs the real WMI query (read-only: no port is opened).</summary>
public class WmiEnumeratorTests(ITestOutputHelper output)
{
    [Fact]
    public void Enumerates_without_throwing()
    {
        var sw = Stopwatch.StartNew();
        IReadOnlyList<SerialDeviceCandidate> devices = new WmiSerialPortEnumerator().Enumerate();
        output.WriteLine($"{devices.Count} device(s) in {sw.ElapsedMilliseconds} ms");
        foreach (SerialDeviceCandidate d in devices)
        {
            output.WriteLine($"{d.PortName,-6} {d.Bridge,-16} {d.VendorId:X4}:{d.ProductId:X4} sn={d.SerialNumber} err={d.DriverErrorCode} {d.FriendlyName} [{d.InstanceId}]");
            Assert.False(string.IsNullOrWhiteSpace(d.FriendlyName));
        }
    }
}
