using System.Collections.Concurrent;
using System.Threading.Channels;
using JoyConEsp.Companion.Core.Protocol;
using JoyConEsp.Companion.Core.Transport;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Switch;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoyConEsp.Companion.Core.Connection;

/// <summary>
/// One companion-protocol session on an open transport (docs/PROTOCOL.md).
/// </summary>
/// <remarks>
/// <para>Thread safety: every public member may be called from any thread. Commands may run
/// concurrently; each gets its own sequence number and is retried on timeout with the same one.</para>
/// <para>Events are raised one at a time, in the order the frames arrived, on a thread-pool
/// thread. Handlers never block the serial reader, and may call back into the connection
/// (even <see cref="DisposeAsync"/>).</para>
/// <para>Background loops: a reader, a keepalive (PING when idle, close after 3 s of silence)
/// and an input sender that coalesces <see cref="SendInput"/> calls.</para>
/// </remarks>
public sealed class DongleConnection : IDongleConnection
{
    /// <summary>The companion protocol version this app speaks.</summary>
    public const byte SupportedProtocolVersion = ProtocolConstants.ProtocolVersion;

    private readonly ISerialTransport _transport;
    private readonly ILogger _logger;
    private readonly DongleConnectionOptions _options;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<byte, PendingRequest> _pending = new();
    private readonly EventQueue _events;
    private readonly FrameReader _reader = new();
    private readonly TaskCompletionSource _closedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<bool> _inputSignal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });

    private readonly Lock _inputLock = new();
    private ControllerInput _latestInput;
    private int _seq;
    private int _inputSeq;
    private long _lastTx;
    private long _lastRx;
    private int _state; // 0 open, 1 closing, 2 closed
    private bool _handshakeDone;
    private DeviceInfo? _info;
    private DeviceStatus? _lastStatus;
    private Task _readLoop = Task.CompletedTask;
    private Task _keepaliveLoop = Task.CompletedTask;
    private Task _inputLoop = Task.CompletedTask;
    private long _framesReceived;
    private long _framesSent;
    private long _inputReportsSent;
    private long _retries;

    private DongleConnection(ISerialTransport transport, ILogger logger, DongleConnectionOptions options)
    {
        _transport = transport;
        _logger = logger;
        _options = options;
        _time = options.TimeProvider;
        _events = new EventQueue(logger);
        _lastRx = _lastTx = _time.GetTimestamp();
    }

    /// <inheritdoc />
    public string PortName => _transport.PortName;

    /// <inheritdoc />
    public DeviceInfo Info => _info ?? throw new InvalidOperationException("The handshake hasn't completed.");

    /// <inheritdoc />
    public DeviceStatus? LastStatus => Volatile.Read(ref _lastStatus);

    /// <inheritdoc />
    public bool IsOpen => Volatile.Read(ref _state) == 0;

    /// <summary>Why the connection closed, or null while open.</summary>
    public ConnectionCloseReason? CloseReason { get; private set; }

    /// <summary>The error that closed the connection, or null for a normal close.</summary>
    public DeviceError? CloseError { get; private set; }

    /// <summary>Completes once the connection is fully closed.</summary>
    public Task Completion => _closedTcs.Task;

    /// <summary>Valid frames received.</summary>
    public long FramesReceived => Interlocked.Read(ref _framesReceived);

    /// <summary>Frames written (including resends and SET_INPUT).</summary>
    public long FramesSent => Interlocked.Read(ref _framesSent);

    /// <summary>SET_INPUT frames written.</summary>
    public long InputReportsSent => Interlocked.Read(ref _inputReportsSent);

    /// <summary>Commands resent after a timeout.</summary>
    public long Retries => Interlocked.Read(ref _retries);

    /// <summary>Received chunks that failed COBS/CRC checks (became text).</summary>
    public long BadFrames => _reader.BadFrames;

    /// <inheritdoc />
    public event EventHandler<DeviceStatus>? StatusChanged;

    /// <inheritdoc />
    public event EventHandler<float>? RumbleChanged;

    /// <inheritdoc />
    public event EventHandler<byte[]>? AmiiboWritten;

    /// <inheritdoc />
    public event EventHandler<DeviceLogEntry>? LogReceived;

    /// <inheritdoc />
    public event EventHandler<DeviceError?>? Closed;

    /// <summary>
    /// Opens <paramref name="transport"/> if needed, sends HELLO every 500 ms until HELLO_RESP
    /// arrives, then starts the session. The connection owns the transport from here on:
    /// it closes it on failure and on dispose.
    /// </summary>
    /// <exception cref="ProtocolMismatchException">The firmware speaks another protocol version.</exception>
    /// <exception cref="DeviceException">Timeout (no answer), or a port error.</exception>
    public static Task<DongleConnection> ConnectAsync(ISerialTransport transport, ILogger? logger, CancellationToken ct) =>
        ConnectAsync(transport, logger, null, ct);

    /// <inheritdoc cref="ConnectAsync(ISerialTransport, ILogger?, CancellationToken)"/>
    public static async Task<DongleConnection> ConnectAsync(
        ISerialTransport transport,
        ILogger? logger,
        DongleConnectionOptions? options,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(transport);
        logger ??= NullLogger.Instance;
        options ??= DongleConnectionOptions.Default;

        if (!transport.IsOpen)
        {
            try
            {
                await transport.OpenAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await transport.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        var connection = new DongleConnection(transport, logger, options);
        connection._readLoop = Task.Run(connection.ReadLoopAsync);
        try
        {
            await connection.HandshakeAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var error = ex is DeviceException d ? d.ToError() : null;
            await connection.CloseCoreAsync(ConnectionCloseReason.HandshakeFailed, error, sendBye: false, raiseClosed: false).ConfigureAwait(false);
            await connection.WaitForLoopsAsync().ConfigureAwait(false);
            throw;
        }

        connection._keepaliveLoop = Task.Run(connection.KeepaliveLoopAsync);
        connection._inputLoop = Task.Run(connection.InputLoopAsync);

        try
        {
            await connection.GetStatusAsync(ct).ConfigureAwait(false);
        }
        catch (DeviceException ex)
        {
            logger.LogDebug(ex, "Initial GET_STATUS failed; waiting for the periodic STATUS");
        }

        return connection;
    }

    // ---- Input -----------------------------------------------------------------------------

    /// <inheritdoc />
    public void SendInput(in ControllerInput input)
    {
        if (Volatile.Read(ref _state) != 0)
        {
            return;
        }

        lock (_inputLock)
        {
            _latestInput = input;
        }

        _inputSignal.Writer.TryWrite(true);
    }

    /// <inheritdoc />
    public async Task ClearInputAsync(CancellationToken ct = default)
    {
        SendInput(ControllerInput.Neutral);
        await CommandAsync(MessageType.ClearInput, [], ct).ConfigureAwait(false);
    }

    // ---- Commands --------------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<DeviceStatus> GetStatusAsync(CancellationToken ct = default)
    {
        Frame f = await RequestAsync(MessageType.GetStatus, [], MessageType.Status, _options.ResponseTimeout, ct).ConfigureAwait(false);
        return Payloads.DecodeStatus(f.Payload);
    }

    /// <inheritdoc />
    public async Task LoadAmiiboAsync(byte[] data, bool placeOnReader, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length is < ProtocolConstants.AmiiboMinSize or > ProtocolConstants.AmiiboMaxSize)
        {
            throw new DeviceException(DeviceErrorKind.Rejected, "Wrong size: an amiibo dump is 540 bytes.");
        }

        byte[] payload = Payloads.EncodeAmiiboLoad(data, placeOnReader);
        Frame f = await RequestAsync(MessageType.AmiiboLoad, payload, MessageType.Ack, _options.AmiiboLoadTimeout, ct).ConfigureAwait(false);
        EnsureAckOk(MessageType.AmiiboLoad, f);
    }

    /// <inheritdoc />
    public Task SetAmiiboOnReaderAsync(bool onReader, CancellationToken ct = default) =>
        CommandAsync(MessageType.AmiiboPresent, Payloads.EncodeBool(onReader), ct);

    /// <inheritdoc />
    public Task ClearAmiiboAsync(CancellationToken ct = default) => CommandAsync(MessageType.AmiiboClear, [], ct);

    /// <inheritdoc />
    public async Task<byte[]?> ReadAmiiboAsync(CancellationToken ct = default)
    {
        Frame f = await RequestAsync(MessageType.AmiiboRead, [], MessageType.AmiiboData, _options.ResponseTimeout, ct).ConfigureAwait(false);
        if (f.Type == MessageType.Ack)
        {
            AckMessage ack = Payloads.DecodeAck(f.Payload);
            if (ack.Status == AckStatus.NotFound)
            {
                return null;
            }

            EnsureAckOk(MessageType.AmiiboRead, f);
            throw new DeviceException(DeviceErrorKind.Unknown, "The board answered AMIIBO_READ without data.");
        }

        return Payloads.DecodeAmiiboImage(f.Payload);
    }

    /// <inheritdoc />
    public Task StartPairingAsync(CancellationToken ct = default) => CommandAsync(MessageType.Pair, [], ct);

    /// <inheritdoc />
    public Task SetLinkEnabledAsync(bool enabled, CancellationToken ct = default) =>
        CommandAsync(MessageType.SetLink, Payloads.EncodeBool(enabled), ct);

    /// <inheritdoc />
    public Task SetControllerTypeAsync(ControllerType type, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(type))
        {
            throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown controller type.");
        }

        return RebootingCommandAsync(MessageType.SetType, Payloads.EncodeSetType(type), ct);
    }

    /// <inheritdoc />
    public Task RebootAsync(CancellationToken ct = default) => RebootingCommandAsync(MessageType.Reboot, [], ct);

    /// <inheritdoc />
    public Task FactoryResetAsync(CancellationToken ct = default) => RebootingCommandAsync(MessageType.FactoryReset, [], ct);

    /// <inheritdoc />
    public Task SetWifiEnabledAsync(bool enabled, CancellationToken ct = default) =>
        CommandAsync(MessageType.SetWifi, Payloads.EncodeBool(enabled), ct);

    /// <inheritdoc />
    public async Task<ControllerColors> GetColorsAsync(CancellationToken ct = default)
    {
        Frame f = await RequestAsync(MessageType.GetColors, [], MessageType.Colors, _options.ResponseTimeout, ct).ConfigureAwait(false);
        if (f.Type == MessageType.Ack)
        {
            EnsureAckOk(MessageType.GetColors, f);
            throw new DeviceException(DeviceErrorKind.Unknown, "The board answered GET_COLORS without colors.");
        }

        return Payloads.DecodeColors(f.Payload);
    }

    /// <inheritdoc />
    public Task SetColorsAsync(ControllerColors colors, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(colors);
        return CommandAsync(MessageType.SetColors, Payloads.EncodeColors(colors), ct);
    }

    /// <inheritdoc />
    public async Task<byte[]> GetLicenceAsync(CancellationToken ct = default)
    {
        Frame f = await RequestAsync(MessageType.GetLicence, [], MessageType.Licence, _options.ResponseTimeout, ct).ConfigureAwait(false);
        if (f.Type == MessageType.Ack)
        {
            EnsureAckOk(MessageType.GetLicence, f);
            throw new DeviceException(DeviceErrorKind.Unknown, "The board answered GET_LICENCE without a licence.");
        }

        return f.Payload.ToArray();
    }

    /// <inheritdoc />
    public Task SetLicenceAsync(byte[] data, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length > ProtocolConstants.LicenceMaxSize)
        {
            throw new ArgumentException($"A licence can be at most {ProtocolConstants.LicenceMaxSize} bytes.", nameof(data));
        }

        return CommandAsync(MessageType.SetLicence, data, ct);
    }

    /// <summary>Sends PING and returns the board's uptime.</summary>
    public async Task<TimeSpan> PingAsync(CancellationToken ct = default)
    {
        Frame f = await RequestAsync(MessageType.Ping, [], MessageType.Pong, _options.ResponseTimeout, ct).ConfigureAwait(false);
        EnsureAckOk(MessageType.Ping, f);
        return TimeSpan.FromMilliseconds(Payloads.DecodePong(f.Payload));
    }

    // ---- Lifetime --------------------------------------------------------------------------

    /// <summary>Sends BYE (best effort), stops the loops, closes the port and raises <see cref="Closed"/> once.</summary>
    public async ValueTask DisposeAsync()
    {
        await CloseCoreAsync(ConnectionCloseReason.Disposed, null, sendBye: true, raiseClosed: true).ConfigureAwait(false);
        await WaitForLoopsAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    /// <inheritdoc />
    public override string ToString() => _info is null ? PortName : $"{PortName} ({_info.BluetoothAddress}, firmware {_info.FirmwareVersion})";

    private async Task WaitForLoopsAsync()
    {
        try
        {
            await Task.WhenAll(_readLoop, _keepaliveLoop, _inputLoop).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Connection loops on {Port} didn't stop cleanly", PortName);
        }
    }

    private async Task CloseCoreAsync(ConnectionCloseReason reason, DeviceError? error, bool sendBye, bool raiseClosed)
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
        {
            await _closedTcs.Task.ConfigureAwait(false);
            return;
        }

        CloseReason = reason;
        CloseError = error;
        if (reason is ConnectionCloseReason.Disposed or ConnectionCloseReason.HandshakeFailed)
        {
            _logger.LogDebug("Closing connection on {Port} ({Reason})", PortName, reason);
        }
        else
        {
            _logger.LogInformation("Connection on {Port} closed: {Reason} {Message}", PortName, reason, error?.Message);
        }

        try
        {
            if (sendBye && _handshakeDone && _transport.IsOpen)
            {
                try
                {
                    using var byeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
                    await RequestCoreAsync(MessageType.Bye, [], MessageType.Ack, _options.ResponseTimeout, 1, allowWhileClosing: true, byeCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is DeviceException or OperationCanceledException)
                {
                    _logger.LogDebug("BYE wasn't acknowledged: {Message}", ex.Message);
                }
            }

            await _cts.CancelAsync().ConfigureAwait(false);
            var closedError = new DeviceException(error?.Kind ?? DeviceErrorKind.Disconnected, error?.Message ?? "The connection to the board closed.");
            foreach (PendingRequest p in _pending.Values)
            {
                p.TrySetException(closedError);
            }

            _inputSignal.Writer.TryComplete();
            try
            {
                await _transport.CloseAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Closing {Port} failed", PortName);
            }
        }
        finally
        {
            Volatile.Write(ref _state, 2);
            if (raiseClosed)
            {
                _events.Post(() => Closed?.Invoke(this, error));
            }

            _events.Complete();
            _closedTcs.TrySetResult();
        }
    }

    private void CloseInBackground(ConnectionCloseReason reason, DeviceError? error)
    {
        if (Volatile.Read(ref _state) != 0)
        {
            return;
        }

        _ = Task.Run(() => CloseCoreAsync(reason, error, sendBye: false, raiseClosed: true));
    }

    // ---- Handshake -------------------------------------------------------------------------

    private async Task HandshakeAsync(CancellationToken ct)
    {
        TimeSpan total = _options.HandshakeTimeout;
        int attempts = Math.Max(1, (int)Math.Ceiling(total / ProtocolConstants.HelloInterval));
        Frame f;
        try
        {
            f = await RequestCoreAsync(MessageType.Hello, Payloads.EncodeHello(), MessageType.HelloResp, ProtocolConstants.HelloInterval, attempts, allowWhileClosing: false, ct).ConfigureAwait(false);
        }
        catch (DeviceException ex) when (ex.Kind == DeviceErrorKind.Timeout)
        {
            throw new DeviceException(DeviceErrorKind.Timeout, $"No ESPCon firmware answered on {PortName}.", ex);
        }

        if (f.Type != MessageType.HelloResp)
        {
            EnsureAckOk(MessageType.Hello, f);
            throw new DeviceException(DeviceErrorKind.ProtocolMismatch, "The board answered HELLO in an unexpected way. Update the firmware.");
        }

        byte proto = Payloads.PeekProtocolVersion(f.Payload);
        DeviceInfo? info = null;
        try
        {
            info = Payloads.DecodeHelloResponse(f.Payload);
        }
        catch (ProtocolException ex)
        {
            if (proto == SupportedProtocolVersion)
            {
                throw new DeviceException(DeviceErrorKind.ProtocolMismatch, "The board's answer to HELLO was incomplete. Update the firmware.", ex);
            }
        }

        if (proto != SupportedProtocolVersion)
        {
            string fw = info?.FirmwareVersion is { Length: > 0 } v ? $" ({v})" : "";
            string message = proto > SupportedProtocolVersion
                ? $"The board runs newer firmware{fw} than this app understands. Update the app."
                : $"The board runs older firmware{fw}. Update the firmware.";
            _logger.LogWarning("Protocol mismatch on {Port}: firmware speaks v{Device}, app speaks v{App}", PortName, proto, SupportedProtocolVersion);
            throw new ProtocolMismatchException(proto, info, message);
        }

        _info = info!;
        _handshakeDone = true;
        _logger.LogInformation(
            "Connected to ESPCon {Firmware} ({Address}, {Type}) on {Port}",
            _info.FirmwareVersion,
            _info.BluetoothAddress,
            _info.ControllerType,
            PortName);
    }

    // ---- Requests --------------------------------------------------------------------------

    private async Task CommandAsync(MessageType type, byte[] payload, CancellationToken ct)
    {
        Frame f = await RequestAsync(type, payload, MessageType.Ack, _options.ResponseTimeout, ct).ConfigureAwait(false);
        EnsureAckOk(type, f);
    }

    private async Task RebootingCommandAsync(MessageType type, byte[] payload, CancellationToken ct)
    {
        try
        {
            await CommandAsync(type, payload, ct).ConfigureAwait(false);
        }
        catch (DeviceException ex) when (ex.Kind == DeviceErrorKind.Timeout)
        {
            // The ACK may have been lost while the board was already restarting. The reconnect will tell.
            _logger.LogWarning("No ACK for {Command}; assuming the board is restarting", type);
        }

        SendInput(ControllerInput.Neutral);
        _ = Task.Run(() => CloseCoreAsync(
            ConnectionCloseReason.Rebooting,
            new DeviceError(DeviceErrorKind.Disconnected, "The board is restarting."),
            sendBye: false,
            raiseClosed: true));
    }

    private Task<Frame> RequestAsync(MessageType type, byte[] payload, MessageType responseType, TimeSpan timeout, CancellationToken ct) =>
        RequestCoreAsync(type, payload, responseType, timeout, Math.Max(1, _options.Attempts), allowWhileClosing: false, ct);

    private async Task<Frame> RequestCoreAsync(
        MessageType type,
        byte[] payload,
        MessageType responseType,
        TimeSpan timeout,
        int attempts,
        bool allowWhileClosing,
        CancellationToken ct)
    {
        int state = Volatile.Read(ref _state);
        if (state == 2 || (state == 1 && !allowWhileClosing))
        {
            throw new DeviceException(CloseError?.Kind ?? DeviceErrorKind.Disconnected, CloseError?.Message ?? "The board isn't connected.");
        }

        var pending = new PendingRequest(type, responseType);
        byte seq = RegisterPending(pending);
        byte[] frame = FrameEncoder.Encode(type, seq, payload);
        try
        {
            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                await WriteFrameAsync(frame, type, seq, ct).ConfigureAwait(false);
                try
                {
                    return await pending.Task.WaitAsync(timeout, _time, ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    if (attempt < attempts)
                    {
                        Interlocked.Increment(ref _retries);
                        if (type != MessageType.Hello)
                        {
                            _logger.LogWarning("No answer to {Command} (seq {Seq}) on {Port}, resending ({Attempt}/{Attempts})", type, seq, PortName, attempt + 1, attempts);
                        }
                    }
                }
            }

            throw new DeviceException(DeviceErrorKind.Timeout, $"The board didn't answer ({Describe(type)}).");
        }
        finally
        {
            _pending.TryRemove(new KeyValuePair<byte, PendingRequest>(seq, pending));
        }
    }

    private byte RegisterPending(PendingRequest pending)
    {
        for (int i = 0; i < 256; i++)
        {
            byte seq = (byte)Interlocked.Increment(ref _seq);
            if (_pending.TryAdd(seq, pending))
            {
                return seq;
            }
        }

        throw new InvalidOperationException("Too many commands in flight.");
    }

    private async Task WriteFrameAsync(byte[] frame, MessageType type, byte seq, CancellationToken ct)
    {
        try
        {
            await _transport.WriteAsync(frame, ct).ConfigureAwait(false);
        }
        catch (DeviceException ex)
        {
            CloseInBackground(ConnectionCloseReason.PortLost, ex.ToError());
            throw;
        }

        Interlocked.Exchange(ref _lastTx, _time.GetTimestamp());
        Interlocked.Increment(ref _framesSent);
        if (_logger.IsEnabled(LogLevel.Trace) || (_logger.IsEnabled(LogLevel.Debug) && !IsChatty(type)))
        {
            _logger.Log(IsChatty(type) ? LogLevel.Trace : LogLevel.Debug, "→ {Type} seq={Seq} ({Length} bytes)", type, seq, frame.Length);
        }
    }

    private static void EnsureAckOk(MessageType command, Frame frame)
    {
        if (frame.Type != MessageType.Ack)
        {
            return;
        }

        AckMessage ack = Payloads.DecodeAck(frame.Payload);
        if (ack.Status != AckStatus.Ok)
        {
            throw new DeviceException(DeviceErrorKind.Rejected, AckMessages.Describe(command, ack.Status))
            {
                AckStatus = (byte)ack.Status,
            };
        }
    }

    private static bool IsChatty(MessageType t) =>
        t is MessageType.SetInput or MessageType.Ping or MessageType.Pong or MessageType.Status or MessageType.Log or MessageType.Rumble;

    private static string Describe(MessageType t) => t switch
    {
        MessageType.Hello => "handshake",
        MessageType.GetStatus => "status",
        MessageType.AmiiboLoad => "load amiibo",
        MessageType.AmiiboPresent => "place amiibo",
        MessageType.AmiiboClear => "clear amiibo",
        MessageType.AmiiboRead => "read amiibo",
        MessageType.Pair => "pairing",
        MessageType.SetType => "change controller type",
        MessageType.SetLink => "connect or disconnect",
        MessageType.FactoryReset => "factory reset",
        MessageType.SetWifi => "Wi-Fi setting",
        MessageType.SetColors or MessageType.GetColors => "colors",
        MessageType.SetLicence or MessageType.GetLicence => "licence",
        _ => t.ToString(),
    };

    // ---- Loops -----------------------------------------------------------------------------

    private async Task ReadLoopAsync()
    {
        CancellationToken ct = _cts.Token;
        byte[] buffer = new byte[4096];
        var items = new List<FrameReaderItem>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await _transport.ReadAsync(buffer, _options.TextFlushDelay, ct).ConfigureAwait(false);
                items.Clear();
                if (n == 0)
                {
                    if (!_reader.HasPending)
                    {
                        continue;
                    }

                    _reader.FlushIdle(items);
                }
                else
                {
                    _reader.Feed(buffer.AsSpan(0, n), items);
                }

                foreach (FrameReaderItem item in items)
                {
                    if (item.Frame is { } frame)
                    {
                        HandleFrame(frame);
                    }
                    else if (item.Text is { } text)
                    {
                        HandleText(text);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (DeviceException ex)
        {
            CloseInBackground(ConnectionCloseReason.PortLost, ex.ToError());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error reading from {Port}", PortName);
            CloseInBackground(ConnectionCloseReason.Error, new DeviceError(DeviceErrorKind.Unknown, "Reading from the board failed."));
        }
    }

    private void HandleFrame(Frame frame)
    {
        Interlocked.Exchange(ref _lastRx, _time.GetTimestamp());
        Interlocked.Increment(ref _framesReceived);
        if (_logger.IsEnabled(LogLevel.Trace) || (_logger.IsEnabled(LogLevel.Debug) && !IsChatty(frame.Type)))
        {
            _logger.Log(IsChatty(frame.Type) ? LogLevel.Trace : LogLevel.Debug, "← {Frame}", frame);
        }

        if (_pending.TryGetValue(frame.Seq, out PendingRequest? pending) &&
            (frame.Type == pending.ResponseType || frame.Type == MessageType.Ack))
        {
            pending.TrySetResult(frame);
        }

        try
        {
            switch (frame.Type)
            {
                case MessageType.Status:
                    DeviceStatus status = Payloads.DecodeStatus(frame.Payload);
                    Volatile.Write(ref _lastStatus, status);
                    _events.Post(() => StatusChanged?.Invoke(this, status));
                    break;
                case MessageType.Rumble:
                    float amp = Payloads.DecodeRumble(frame.Payload);
                    _events.Post(() => RumbleChanged?.Invoke(this, amp));
                    break;
                case MessageType.AmiiboWritten:
                    byte[] image = Payloads.DecodeAmiiboImage(frame.Payload);
                    _logger.LogInformation("The console wrote to the amiibo on {Port}", PortName);
                    _events.Post(() => AmiiboWritten?.Invoke(this, image));
                    break;
                case MessageType.Log:
                    LogMessage log = Payloads.DecodeLog(frame.Payload);
                    var entry = new DeviceLogEntry(_time.GetUtcNow(), log.Level, log.Text);
                    _events.Post(() => LogReceived?.Invoke(this, entry));
                    break;
            }
        }
        catch (ProtocolException ex)
        {
            _logger.LogDebug("Ignoring malformed {Type}: {Message}", frame.Type, ex.Message);
        }
    }

    private void HandleText(string text)
    {
        var entry = new DeviceLogEntry(_time.GetUtcNow(), DeviceLogLevel.Raw, text);
        _events.Post(() => LogReceived?.Invoke(this, entry));

        // Boot messages mean the board restarted and is back in text mode.
        if (_handshakeDone && IsBootBanner(text))
        {
            CloseInBackground(ConnectionCloseReason.BoardRestarted, new DeviceError(DeviceErrorKind.Disconnected, "The board restarted."));
        }
    }

    /// <summary>True for lines the board prints only while booting.</summary>
    internal static bool IsBootBanner(string text) =>
        text.StartsWith("rst:", StringComparison.Ordinal) ||
        text.Contains("JoyConESP console ready", StringComparison.OrdinalIgnoreCase);

    private async Task KeepaliveLoopAsync()
    {
        CancellationToken ct = _cts.Token;
        TimeSpan tick = TimeSpan.FromMilliseconds(Math.Clamp(_options.KeepaliveInterval.TotalMilliseconds / 5, 10, 100));
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(tick, _time, ct).ConfigureAwait(false);
                if (_time.GetElapsedTime(Interlocked.Read(ref _lastRx)) >= _options.ReceiveTimeout)
                {
                    CloseInBackground(ConnectionCloseReason.Timeout, new DeviceError(DeviceErrorKind.Timeout, "The board stopped answering."));
                    return;
                }

                if (_time.GetElapsedTime(Interlocked.Read(ref _lastTx)) >= _options.KeepaliveInterval)
                {
                    byte seq = (byte)Interlocked.Increment(ref _seq);
                    try
                    {
                        await WriteFrameAsync(FrameEncoder.Encode(MessageType.Ping, seq, []), MessageType.Ping, seq, ct).ConfigureAwait(false);
                    }
                    catch (DeviceException)
                    {
                        return; // the connection is closing
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task InputLoopAsync()
    {
        CancellationToken ct = _cts.Token;
        InputReport lastSent = default;
        bool lastSentNeutral = true;
        long lastSentAt = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TimeSpan wait = lastSentNeutral
                    ? Timeout.InfiniteTimeSpan
                    : _options.InputRepeatInterval - _time.GetElapsedTime(lastSentAt);
                if (!await WaitForInputAsync(wait, ct).ConfigureAwait(false))
                {
                    return; // closed
                }

                InputReport report = CurrentReport();
                bool repeatDue = !lastSentNeutral && _time.GetElapsedTime(lastSentAt) >= _options.InputRepeatInterval;
                if (report == lastSent && !repeatDue)
                {
                    continue;
                }

                if (report.IsNeutral && lastSentNeutral)
                {
                    lastSent = report;
                    continue;
                }

                TimeSpan since = lastSentAt == 0 ? TimeSpan.MaxValue : _time.GetElapsedTime(lastSentAt);
                if (since < _options.MinInputInterval)
                {
                    // Timers run on a millisecond tick and can wake a little early: wait until the
                    // full interval has really passed.
                    do
                    {
                        TimeSpan left = _options.MinInputInterval - since;
                        await Task.Delay(left < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : left, _time, ct).ConfigureAwait(false);
                        since = _time.GetElapsedTime(lastSentAt);
                    }
                    while (since < _options.MinInputInterval);
                    report = CurrentReport(); // coalesce whatever arrived meanwhile
                    if (report.IsNeutral && lastSentNeutral)
                    {
                        lastSent = report;
                        continue;
                    }
                }

                byte seq = (byte)Interlocked.Increment(ref _inputSeq);
                try
                {
                    await WriteFrameAsync(FrameEncoder.Encode(MessageType.SetInput, seq, Payloads.EncodeInput(report)), MessageType.SetInput, seq, ct).ConfigureAwait(false);
                }
                catch (DeviceException)
                {
                    return;
                }

                Interlocked.Increment(ref _inputReportsSent);
                lastSent = report;
                lastSentNeutral = report.IsNeutral;
                lastSentAt = _time.GetTimestamp();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private InputReport CurrentReport()
    {
        ControllerInput input;
        lock (_inputLock)
        {
            input = _latestInput;
        }

        return InputReport.FromInput(input);
    }

    /// <summary>Waits for a <see cref="SendInput"/> signal or the timeout. False when the connection closed.</summary>
    private async ValueTask<bool> WaitForInputAsync(TimeSpan timeout, CancellationToken ct)
    {
        ChannelReader<bool> reader = _inputSignal.Reader;
        if (reader.TryRead(out _))
        {
            return true;
        }

        if (timeout != Timeout.InfiniteTimeSpan && timeout <= TimeSpan.Zero)
        {
            return true;
        }

        if (timeout == Timeout.InfiniteTimeSpan)
        {
            bool more = await reader.WaitToReadAsync(ct).ConfigureAwait(false);
            reader.TryRead(out _);
            return more;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            bool more = await reader.WaitToReadAsync(timeoutCts.Token).ConfigureAwait(false);
            reader.TryRead(out _);
            return more;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return true; // timed out: time to repeat
        }
    }

    private sealed class PendingRequest
    {
        private readonly TaskCompletionSource<Frame> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public PendingRequest(MessageType command, MessageType responseType)
        {
            Command = command;
            ResponseType = responseType;
        }

        public MessageType Command { get; }

        public MessageType ResponseType { get; }

        public Task<Frame> Task => _tcs.Task;

        public void TrySetResult(Frame f) => _tcs.TrySetResult(f);

        public void TrySetException(Exception ex) => _tcs.TrySetException(ex);
    }
}
