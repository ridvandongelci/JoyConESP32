using System.IO.Ports;
using JoyConEsp.Companion.Device;

namespace JoyConEsp.Companion.Firmware.Flashing;

/// <summary><see cref="IRomTransport"/> over <see cref="SerialPort"/>.</summary>
public sealed class SerialRomTransport : IRomTransport
{
    private SerialPort? _port;
    private int _lastReadTimeoutMs = -2;
    private string _portName = string.Empty;

    /// <inheritdoc />
    public bool IsOpen => _port?.IsOpen == true;

    /// <inheritdoc />
    public int BaudRate => _port?.BaudRate ?? 0;

    /// <inheritdoc />
    public void Open(string portName, int baudRate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        Close();
        _portName = portName;
        var port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            DtrEnable = false,
            RtsEnable = false,
            ReadBufferSize = 64 * 1024,
            WriteBufferSize = 64 * 1024,
            WriteTimeout = 5000,
            ReadTimeout = 100,
        };

        try
        {
            port.Open();
        }
        catch (UnauthorizedAccessException ex)
        {
            port.Dispose();
            throw new DeviceException(DeviceErrorKind.PortBusy, $"{portName} is in use by another program (for example a serial monitor or Arduino IDE). Close it and try again.", ex);
        }
        catch (FileNotFoundException ex)
        {
            port.Dispose();
            throw new DeviceException(DeviceErrorKind.PortNotFound, $"{portName} wasn't found. Check that the board is plugged in.", ex);
        }
        catch (ArgumentException ex)
        {
            port.Dispose();
            throw new DeviceException(DeviceErrorKind.PortNotFound, $"{portName} isn't a valid serial port.", ex);
        }
        catch (IOException ex)
        {
            port.Dispose();
            throw new DeviceException(DeviceErrorKind.DriverProblem, $"{portName} couldn't be opened ({ex.Message}). Unplug the board, plug it back in, and check its USB driver.", ex);
        }

        _port = port;
        _lastReadTimeoutMs = -2;
    }

    /// <inheritdoc />
    public void Close()
    {
        var port = _port;
        _port = null;
        if (port is null)
        {
            return;
        }

        try
        {
            if (port.IsOpen)
            {
                port.DtrEnable = false;
                port.RtsEnable = false;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // The device may already be gone.
        }

        try
        {
            port.Close();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
        }

        port.Dispose();
    }

    /// <inheritdoc />
    public void SetBaudRate(int baudRate) => Guard(() => Port.BaudRate = baudRate);

    /// <inheritdoc />
    public void SetDtr(bool asserted) => Guard(() => Port.DtrEnable = asserted);

    /// <inheritdoc />
    public void SetRts(bool asserted) => Guard(() =>
    {
        var port = Port;
        port.RtsEnable = asserted;

        // usbser.sys (and some bridge drivers) only apply an RTS change together with a DTR
        // change, so re-send the current DTR state, as esptool does on Windows.
        var dtr = port.DtrEnable;
        port.DtrEnable = dtr;
    });

    /// <inheritdoc />
    public void Write(ReadOnlySpan<byte> data)
    {
        var buffer = data.ToArray();
        try
        {
            Port.Write(buffer, 0, buffer.Length);
        }
        catch (TimeoutException ex)
        {
            throw new DeviceException(DeviceErrorKind.Timeout, $"Writing to {_portName} timed out. Unplug the board, plug it back in, and try again.", ex);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            throw Disconnected(ex);
        }
    }

    /// <inheritdoc />
    public int Read(Span<byte> buffer, TimeSpan timeout)
    {
        var port = Port;
        var ms = (int)Math.Clamp(Math.Ceiling(timeout.TotalMilliseconds), 1, int.MaxValue);
        try
        {
            if (ms != _lastReadTimeoutMs)
            {
                port.ReadTimeout = ms;
                _lastReadTimeoutMs = ms;
            }

            var available = port.BytesToRead;
            var count = Math.Min(buffer.Length, Math.Max(1, available));
            var tmp = new byte[count];
            var n = port.Read(tmp, 0, count);
            tmp.AsSpan(0, n).CopyTo(buffer);
            return n;
        }
        catch (TimeoutException)
        {
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            throw Disconnected(ex);
        }
    }

    /// <inheritdoc />
    public void DiscardInput() => Guard(() => Port.DiscardInBuffer());

    /// <inheritdoc />
    public void DiscardOutput() => Guard(() => Port.DiscardOutBuffer());

    /// <inheritdoc />
    public void Dispose() => Close();

    private SerialPort Port => _port is { IsOpen: true } p
        ? p
        : throw new DeviceException(DeviceErrorKind.Disconnected, $"{(_portName.Length > 0 ? _portName : "The serial port")} is closed.");

    private void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            throw Disconnected(ex);
        }
    }

    private DeviceException Disconnected(Exception ex) =>
        new(DeviceErrorKind.Disconnected, $"Lost the connection to {_portName}. Check the USB cable and try again.", ex);
}

/// <summary>Creates <see cref="SerialRomTransport"/> instances.</summary>
public sealed class SerialRomTransportFactory : IRomTransportFactory
{
    /// <inheritdoc />
    public IRomTransport Create() => new SerialRomTransport();
}
