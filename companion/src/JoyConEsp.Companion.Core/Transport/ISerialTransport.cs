using JoyConEsp.Companion.Device;

namespace JoyConEsp.Companion.Core.Transport;

/// <summary>
/// A byte pipe to the board: a real serial port or an in-memory stand-in.
/// <see cref="ReadAsync"/> is meant for a single reader; <see cref="WriteAsync"/> is thread-safe.
/// </summary>
public interface ISerialTransport : IAsyncDisposable
{
    /// <summary>"COM4", or <see cref="Simulation.SimulatedDevice.PortName"/>.</summary>
    string PortName { get; }

    /// <summary>True between a successful <see cref="OpenAsync"/> and the close.</summary>
    bool IsOpen { get; }

    /// <summary>Raised once when the transport closes, with the reason (null for a normal close).</summary>
    event EventHandler<DeviceError?>? Closed;

    /// <summary>Opens the port. Throws <see cref="DeviceException"/> (PortBusy, PortNotFound, AccessDenied…).</summary>
    Task OpenAsync(CancellationToken ct);

    /// <summary>
    /// Waits up to <paramref name="timeout"/> for data and copies it into <paramref name="buffer"/>.
    /// Returns 0 when nothing arrived in time. Throws <see cref="DeviceException"/>
    /// (Disconnected) once the port is closed or gone.
    /// </summary>
    ValueTask<int> ReadAsync(Memory<byte> buffer, TimeSpan timeout, CancellationToken ct);

    /// <summary>Writes all of <paramref name="data"/>. Throws <see cref="DeviceException"/> when the port is gone.</summary>
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct);

    /// <summary>Closes the port. Idempotent.</summary>
    ValueTask CloseAsync();
}

/// <summary>Creates transports by port name (routes the simulated port to the simulator).</summary>
public interface ISerialTransportFactory
{
    /// <summary>Creates an unopened transport for <paramref name="portName"/>.</summary>
    ISerialTransport Create(string portName);
}
