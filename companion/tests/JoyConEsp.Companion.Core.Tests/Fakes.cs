using JoyConEsp.Companion.Core.Discovery;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Firmware;

namespace JoyConEsp.Companion.Core.Tests;

internal sealed class FakeEnumerator : ISerialPortEnumerator
{
    private volatile IReadOnlyList<SerialDeviceCandidate> _devices = [];

    public int Calls;

    public IReadOnlyList<SerialDeviceCandidate> Devices
    {
        get => _devices;
        set => _devices = value;
    }

    public IReadOnlyList<SerialDeviceCandidate> Enumerate()
    {
        Interlocked.Increment(ref Calls);
        return _devices;
    }
}

internal sealed class FakeFlasher : IFirmwareFlasher
{
    public Func<string, ChipInfo>? Detect { get; init; }

    public int DetectCalls;

    public Task<ChipInfo> DetectChipAsync(string portName, CancellationToken ct)
    {
        Interlocked.Increment(ref DetectCalls);
        return Task.FromResult(Detect!(portName));
    }

    public Task FlashAsync(string portName, FirmwarePackage package, IProgress<FlashProgress>? progress, CancellationToken ct) =>
        throw new NotSupportedException();
}
