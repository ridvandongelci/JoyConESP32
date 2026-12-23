namespace JoyConEsp.Companion.Firmware.Flashing;

/// <summary>
/// The raw serial link to the board, as the ROM flasher needs it. The production
/// implementation is <see cref="SerialRomTransport"/>; tests substitute a simulated ROM.
/// Methods are synchronous and are called from one thread at a time.
/// </summary>
public interface IRomTransport : IDisposable
{
    /// <summary>True between <see cref="Open"/> and <see cref="Close"/>.</summary>
    bool IsOpen { get; }

    /// <summary>The current host-side baud rate.</summary>
    int BaudRate { get; }

    /// <summary>Opens the port (8N1, no flow control, DTR and RTS deasserted). Throws <see cref="Device.DeviceException"/>.</summary>
    void Open(string portName, int baudRate);

    /// <summary>Closes the port. Safe to call when already closed.</summary>
    void Close();

    /// <summary>Changes the host-side baud rate of the open port.</summary>
    void SetBaudRate(int baudRate);

    /// <summary>Sets DTR (true = asserted, which pulls IO0 low on the usual auto-reset circuit).</summary>
    void SetDtr(bool asserted);

    /// <summary>Sets RTS (true = asserted, which pulls EN low, holding the chip in reset).</summary>
    void SetRts(bool asserted);

    /// <summary>Writes all bytes. Throws <see cref="Device.DeviceException"/> on failure.</summary>
    void Write(ReadOnlySpan<byte> data);

    /// <summary>
    /// Reads whatever is available, waiting up to <paramref name="timeout"/> for at least one byte.
    /// Returns 0 on timeout. Throws <see cref="Device.DeviceException"/> if the port fails (for example, unplugged).
    /// </summary>
    int Read(Span<byte> buffer, TimeSpan timeout);

    /// <summary>Discards unread input.</summary>
    void DiscardInput();

    /// <summary>Discards unsent output.</summary>
    void DiscardOutput();
}

/// <summary>Creates transports; one per flashing session.</summary>
public interface IRomTransportFactory
{
    /// <summary>Creates a new, closed transport.</summary>
    IRomTransport Create();
}
