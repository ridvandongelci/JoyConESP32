using JoyConEsp.Companion.Device;

namespace JoyConEsp.Companion.Core.Transport;

/// <summary>
/// Two connected in-memory transports, like the two ends of a USB cable. Used by the
/// simulator and tests. Closing either end closes both.
/// </summary>
public sealed class InMemoryDuplex
{
    /// <summary>Creates a connected pair. Both ends start closed until opened, except the device end, which is open.</summary>
    public InMemoryDuplex(string portName)
    {
        Host = new InMemoryTransport(portName, "host");
        Device = new InMemoryTransport(portName, "device");
        Host.Peer = Device;
        Device.Peer = Host;
        Device.MarkOpen();
    }

    /// <summary>The app's end.</summary>
    public InMemoryTransport Host { get; }

    /// <summary>The (simulated) board's end.</summary>
    public InMemoryTransport Device { get; }

    /// <summary>Closes both ends as if the cable was pulled.</summary>
    public void Disconnect(DeviceError? reason = null)
    {
        reason ??= new DeviceError(DeviceErrorKind.Disconnected, $"{Host.PortName} was unplugged.");
        Host.CloseFromPeer(reason);
        Device.CloseFromPeer(reason);
    }
}

/// <summary>One end of an <see cref="InMemoryDuplex"/>. Thread-safe for writes.</summary>
public sealed class InMemoryTransport : ISerialTransport
{
    private readonly string _side;
    private readonly ChunkQueue _queue = new();
    private int _state; // 0 created, 1 open, 2 closed

    internal InMemoryTransport(string portName, string side)
    {
        PortName = portName;
        _side = side;
    }

    /// <inheritdoc />
    public string PortName { get; }

    /// <inheritdoc />
    public bool IsOpen => Volatile.Read(ref _state) == 1;

    /// <inheritdoc />
    public event EventHandler<DeviceError?>? Closed;

    /// <summary>Optional hook that sees (and may change or drop) every outgoing chunk. Return null to drop.</summary>
    public Func<byte[], byte[]?>? OutgoingFilter { get; set; }

    /// <summary>Total bytes written by this end.</summary>
    public long BytesWritten => Interlocked.Read(ref _bytesWritten);

    private long _bytesWritten;

    internal InMemoryTransport? Peer { get; set; }

    /// <inheritdoc />
    public Task OpenAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _state, 1, 0) == 2)
        {
            throw new DeviceException(DeviceErrorKind.PortNotFound, $"{PortName} isn't available.");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<int> ReadAsync(Memory<byte> buffer, TimeSpan timeout, CancellationToken ct) =>
        _queue.ReadAsync(buffer, timeout, PortName, ct);

    /// <inheritdoc />
    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsOpen)
        {
            throw new DeviceException(DeviceErrorKind.Disconnected, $"{PortName} is closed.");
        }

        byte[]? chunk = data.ToArray();
        Interlocked.Add(ref _bytesWritten, chunk.Length);
        chunk = OutgoingFilter is { } f ? f(chunk) : chunk;
        if (chunk is { Length: > 0 } && Peer is { } peer && Volatile.Read(ref peer._state) != 2)
        {
            peer._queue.Enqueue(chunk);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Delivers bytes to this end as if the peer had sent them (tests).</summary>
    public void InjectReceived(ReadOnlySpan<byte> data) => _queue.Enqueue(data.ToArray());

    /// <inheritdoc />
    public ValueTask CloseAsync()
    {
        // A normal close of either end ends the session for both, like closing the port.
        if (CloseCore(null))
        {
            Peer?.CloseFromPeer(new DeviceError(DeviceErrorKind.Disconnected, $"The {_side} closed {PortName}."));
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => CloseAsync();

    internal void MarkOpen() => Volatile.Write(ref _state, 1);

    internal void CloseFromPeer(DeviceError? reason) => CloseCore(reason);

    private bool CloseCore(DeviceError? reason)
    {
        if (Interlocked.Exchange(ref _state, 2) == 2)
        {
            return false;
        }

        _queue.Complete(new DeviceException(reason?.Kind ?? DeviceErrorKind.Disconnected, reason?.Message ?? $"{PortName} is closed."));
        Closed?.Invoke(this, reason);
        return true;
    }

    /// <inheritdoc />
    public override string ToString() => $"{PortName} ({_side} end)";
}
