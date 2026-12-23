using System.IO.Ports;
using JoyConEsp.Companion.Device;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoyConEsp.Companion.Core.Transport;

/// <summary>
/// A real COM port: 115200 8N1, no flow control, DTR and RTS kept low so the board's
/// auto-reset circuit doesn't reset it. Reads run on a background loop; removal of the
/// USB device is detected from I/O errors and a once-a-second presence check.
/// </summary>
public sealed class SerialPortTransport : ISerialTransport
{
    /// <summary>The companion protocol's baud rate.</summary>
    public const int DefaultBaudRate = 115200;

    private static readonly TimeSpan PresenceCheckInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(2);

    private readonly ILogger _logger;
    private readonly int _baudRate;
    private readonly ChunkQueue _queue = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private SerialPort? _port;
    private Stream? _stream;
    private Task? _readLoop;
    private Timer? _presenceTimer;
    private Task _portClosed = Task.CompletedTask;
    private int _state; // 0 created, 1 opening/open, 2 closed

    /// <summary>Creates an unopened transport.</summary>
    public SerialPortTransport(string portName, ILogger<SerialPortTransport>? logger = null, int baudRate = DefaultBaudRate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        PortName = portName;
        _logger = logger ?? NullLogger<SerialPortTransport>.Instance;
        _baudRate = baudRate;
    }

    /// <inheritdoc />
    public string PortName { get; }

    /// <inheritdoc />
    public bool IsOpen => Volatile.Read(ref _state) == 1 && _stream is not null;

    /// <inheritdoc />
    public event EventHandler<DeviceError?>? Closed;

    /// <inheritdoc />
    public async Task OpenAsync(CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
        {
            throw new InvalidOperationException("The transport was already opened.");
        }

        SerialPort port;
        try
        {
            port = await Task.Run(() => OpenPort(PortName, _baudRate), ct).ConfigureAwait(false);
        }
        catch
        {
            Volatile.Write(ref _state, 2);
            throw;
        }

        if (ct.IsCancellationRequested || Volatile.Read(ref _state) != 1)
        {
            ClosePortQuietly(port);
            Volatile.Write(ref _state, 2);
            ct.ThrowIfCancellationRequested();
            throw new DeviceException(DeviceErrorKind.Disconnected, $"{PortName} was closed while opening.");
        }

        _port = port;
        _stream = port.BaseStream;
        _logger.LogDebug("Opened {Port} at {Baud} baud", PortName, _baudRate);
        _readLoop = Task.Run(() => ReadLoopAsync(_stream, _cts.Token));
        _presenceTimer = new Timer(_ => CheckPresence(), null, PresenceCheckInterval, PresenceCheckInterval);
    }

    /// <inheritdoc />
    public ValueTask<int> ReadAsync(Memory<byte> buffer, TimeSpan timeout, CancellationToken ct)
    {
        if (Volatile.Read(ref _state) == 0)
        {
            throw new InvalidOperationException("Open the transport first.");
        }

        return _queue.ReadAsync(buffer, timeout, PortName, ct);
    }

    /// <inheritdoc />
    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        Stream stream = _stream is { } s && Volatile.Read(ref _state) == 1
            ? s
            : throw new DeviceException(DeviceErrorKind.Disconnected, $"{PortName} is closed.");

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(data, ct).AsTask().WaitAsync(WriteTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            Fail(new DeviceError(DeviceErrorKind.Timeout, $"Writing to {PortName} timed out."));
            throw new DeviceException(DeviceErrorKind.Timeout, $"Writing to {PortName} timed out.", ex);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or UnauthorizedAccessException)
        {
            var error = new DeviceError(DeviceErrorKind.Disconnected, $"{PortName} was disconnected.");
            Fail(error);
            throw new DeviceException(error.Kind, error.Message, ex);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask CloseAsync()
    {
        Fail(null);
        if (_readLoop is { } loop)
        {
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Read loop on {Port} didn't stop cleanly", PortName);
            }
        }

        try
        {
            // Wait for the driver to release the port so it can be reopened right away.
            await _portClosed.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Closing {Port} is taking long; the driver may be stuck", PortName);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => CloseAsync();

    /// <summary>Maps the exceptions <see cref="SerialPort.Open"/> throws to a friendly <see cref="DeviceException"/>.</summary>
    public static DeviceException MapOpenException(string portName, Exception ex) => ex switch
    {
        DeviceException d => d,
        UnauthorizedAccessException => new DeviceException(
            DeviceErrorKind.PortBusy,
            $"{portName} is in use by another program (close Arduino IDE / serial monitors).",
            ex),
        FileNotFoundException or ArgumentException => new DeviceException(
            DeviceErrorKind.PortNotFound,
            $"{portName} isn't available. Is the board plugged in?",
            ex),
        IOException => new DeviceException(
            DeviceErrorKind.PortNotFound,
            $"{portName} couldn't be opened. Unplug the board, plug it back in and try again.",
            ex),
        _ => new DeviceException(DeviceErrorKind.Unknown, $"{portName} couldn't be opened: {ex.Message}", ex),
    };

    private static SerialPort OpenPort(string portName, int baud)
    {
        var port = new SerialPort(portName, baud, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,

            // Must be false before Open: on ESP32 boards DTR/RTS drive EN and IO0.
            DtrEnable = false,
            RtsEnable = false,
            ReadTimeout = SerialPort.InfiniteTimeout,
            WriteTimeout = (int)WriteTimeout.TotalMilliseconds,
            ReadBufferSize = 16 * 1024,
            WriteBufferSize = 4 * 1024,
        };

        try
        {
            port.Open();
            return port;
        }
        catch (Exception ex)
        {
            port.Dispose();
            throw MapOpenException(portName, ex);
        }
    }

    private async Task ReadLoopAsync(Stream stream, CancellationToken ct)
    {
        byte[] buffer = new byte[4096];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (n > 0)
                {
                    _queue.Enqueue(buffer.AsSpan(0, n).ToArray());
                }
                else
                {
                    await Task.Delay(5, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _state) == 1)
            {
                _logger.LogDebug(ex, "Read from {Port} failed", PortName);
                Fail(new DeviceError(DeviceErrorKind.Disconnected, $"{PortName} was disconnected."));
            }
        }
    }

    private void CheckPresence()
    {
        if (Volatile.Read(ref _state) != 1)
        {
            return;
        }

        try
        {
            string[] names = SerialPort.GetPortNames();
            if (!names.Contains(PortName, StringComparer.OrdinalIgnoreCase))
            {
                _logger.LogInformation("{Port} disappeared (unplugged)", PortName);
                Fail(new DeviceError(DeviceErrorKind.Disconnected, $"{PortName} was unplugged."));
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Port presence check failed");
        }
    }

    private void Fail(DeviceError? reason)
    {
        if (Interlocked.Exchange(ref _state, 2) == 2)
        {
            return;
        }

        _presenceTimer?.Dispose();
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _queue.Complete(new DeviceException(reason?.Kind ?? DeviceErrorKind.Disconnected, reason?.Message ?? $"{PortName} is closed."));
        SerialPort? port = Interlocked.Exchange(ref _port, null);
        _stream = null;
        if (port is not null)
        {
            // Closing a port whose USB device vanished can block inside the driver: don't wait for it here.
            _portClosed = Task.Run(() => ClosePortQuietly(port));
        }

        _logger.LogDebug("Closed {Port}{Reason}", PortName, reason is null ? "" : $": {reason.Message}");
        try
        {
            Closed?.Invoke(this, reason);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A Closed handler for {Port} threw", PortName);
        }
    }

    private static void ClosePortQuietly(SerialPort port)
    {
        try
        {
            port.DtrEnable = false;
            port.RtsEnable = false;
        }
        catch (Exception)
        {
            // The device may already be gone.
        }

        try
        {
            port.Dispose();
        }
        catch (Exception)
        {
            // Nothing useful to do.
        }
    }
}
