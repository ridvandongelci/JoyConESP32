using System.Diagnostics;
using System.Text;
using JoyConEsp.Companion.Core.Amiibo;
using JoyConEsp.Companion.Core.Protocol;
using JoyConEsp.Companion.Core.Transport;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Switch;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoyConEsp.Companion.Core.Simulation;

/// <summary>
/// An in-process fake of the ESPCon firmware that speaks the device side of
/// docs/PROTOCOL.md over an in-memory port. It keeps its state (type, amiibo, colors,
/// pairing) across connections like a real board, reboots on SET_TYPE/REBOOT/FACTORY_RESET,
/// cycles Bluetooth states, sends STATUS/LOG, rumbles while the host holds ZR, and can
/// inject faults through <see cref="Faults"/>.
/// </summary>
/// <remarks>Thread-safe. The board runs on one background loop; public members lock its state.</remarks>
public sealed class SimulatedDongle : IAsyncDisposable, IDisposable
{
    private static readonly string[] SampleLogs =
    [
        "I ({0}) bt_hid: input report rate 66 Hz",
        "I ({0}) jc_imu: motion source: host",
        "D ({0}) bt_hid: sniff interval 15 ms",
        "I ({0}) controller: free heap {1} bytes",
    ];

    private static readonly string SwitchAddress = "98:B6:E9:12:34:56";

    private readonly SimulatedDongleOptions _options;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Task _loop;
    private readonly FrameReader _reader = new();
    private readonly List<byte[]> _outbox = [];

    // Port
    private InMemoryTransport? _attached;
    private InMemoryDuplex? _duplex;
    private bool _pluggedIn = true;

    // Persistent board state
    private ControllerType _type;
    private bool _paired;
    private bool _linkOff;
    private byte[]? _amiibo;
    private bool _amiiboOnReader;
    private bool _wifi;
    private ControllerColors _colors = ControllerColors.Default;
    private byte[] _licence = [];

    // Runtime state
    private TimeSpan _bootStarted = TimeSpan.FromHours(-1);
    private bool _bootAnnounced = true;
    private TimeSpan? _rebootAt;
    private TimeSpan _btPhaseStarted;
    private bool _pairingMode;
    private bool _companion;
    private TimeSpan _lastHostFrame;
    private InputReport _input;
    private TimeSpan _lastInputAt = TimeSpan.FromHours(-1);
    private byte _rumble;
    private TimeSpan _lastRumbleSent;
    private TimeSpan _lastStatusSent;
    private TimeSpan _lastLogSent;
    private string? _lastStatusKey;
    private byte _eventSeq;
    private int _logIndex;
    private uint _reportsSent;
    private uint _reportsFailed;
    private TimeSpan _lastCounterUpdate;
    private bool _gameScanningOverride;
    private long _outgoingCount;
    private long _incomingCount;
    private long _responseCount;
    private bool _replying;

    /// <summary>Creates and powers on the simulated board.</summary>
    public SimulatedDongle(SimulatedDongleOptions? options = null, ILogger<SimulatedDongle>? logger = null)
    {
        _options = options ?? new SimulatedDongleOptions();
        _logger = logger ?? (ILogger)NullLogger.Instance;
        _type = _options.InitialType;
        _paired = _options.StartPaired;
        _pairingMode = !_paired;
        _btPhaseStarted = TimeSpan.Zero;
        _loop = Task.Run(RunAsync);
    }

    /// <summary>Fault injection switches.</summary>
    public SimulatedFaults Faults { get; } = new();

    /// <summary>The options it was created with.</summary>
    public SimulatedDongleOptions Options => _options;

    /// <summary>Raised when <see cref="Unplug"/> or <see cref="PlugIn"/> changes the port's presence.</summary>
    public event EventHandler? PlugStateChanged;

    /// <summary>True while the simulated USB cable is connected.</summary>
    public bool IsPluggedIn
    {
        get
        {
            lock (_lock)
            {
                return _pluggedIn;
            }
        }
    }

    /// <summary>True while a host has the port open.</summary>
    public bool IsAttached
    {
        get
        {
            lock (_lock)
            {
                return _attached is not null;
            }
        }
    }

    /// <summary>True while the firmware is in companion mode.</summary>
    public bool IsCompanionMode => Read(() => _companion);

    /// <summary>Current controller type.</summary>
    public ControllerType ControllerType => Read(() => _type);

    /// <summary>The stored amiibo image, or null.</summary>
    public byte[]? AmiiboData => Read(() => _amiibo?.ToArray());

    /// <summary>True when the amiibo is on the reader.</summary>
    public bool AmiiboOnReader => Read(() => _amiiboOnReader);

    /// <summary>Wi-Fi setting.</summary>
    public bool WifiEnabled => Read(() => _wifi);

    /// <summary>Stored colors.</summary>
    public ControllerColors Colors => Read(() => _colors);

    /// <summary>The last SET_INPUT received.</summary>
    public InputReport LastInput => Read(() => _input);

    /// <summary>SET_INPUT frames received.</summary>
    public int InputReportsReceived { get; private set; }

    /// <summary>Neutral SET_INPUT frames received.</summary>
    public int NeutralInputReportsReceived { get; private set; }

    /// <summary>HELLO frames received.</summary>
    public int HellosReceived { get; private set; }

    /// <summary>BYE frames received.</summary>
    public int ByesReceived { get; private set; }

    /// <summary>Number of reboots so far.</summary>
    public int RebootCount { get; private set; }

    /// <summary>Times each command type was received (including resends).</summary>
    public IReadOnlyDictionary<MessageType, int> CommandCounts => Read(() => new Dictionary<MessageType, int>(_commandCounts));

    private readonly Dictionary<MessageType, int> _commandCounts = [];

    /// <summary>Creates a host-side transport for the simulated port. Open it to "plug in" to the board.</summary>
    public ISerialTransport CreateHostTransport() => new SimulatedPortTransport(this);

    /// <summary>Pulls the simulated USB cable: the open port closes and the port disappears.</summary>
    public void Unplug()
    {
        InMemoryDuplex? duplex;
        lock (_lock)
        {
            if (!_pluggedIn)
            {
                return;
            }

            _pluggedIn = false;
            duplex = _duplex;
            _duplex = null;
            _attached = null;
            _companion = false;
        }

        duplex?.Disconnect(new DeviceError(DeviceErrorKind.Disconnected, $"{SimulatedDevice.PortName} was unplugged."));

        RaisePlugStateChanged();
    }

    /// <summary>Plugs the simulated cable back in; the board powers up and boots.</summary>
    public void PlugIn()
    {
        lock (_lock)
        {
            if (_pluggedIn)
            {
                return;
            }

            _pluggedIn = true;
            StartBootLocked();
        }

        RaisePlugStateChanged();
    }

    /// <summary>Pretends the console wrote game data to the amiibo on the reader (sends AMIIBO_WRITTEN).</summary>
    /// <returns>False when no amiibo is loaded or no host is in companion mode.</returns>
    public bool SimulateGameWrite(byte[]? newImage = null)
    {
        lock (_lock)
        {
            if (_amiibo is null || !_companion)
            {
                return false;
            }

            byte[] image = newImage?.ToArray() ?? _amiibo.ToArray();
            if (newImage is null && image.Length > 0x30)
            {
                image[0x2F]++; // the write counter area in a raw dump
            }

            _amiibo = image;
            SendLocked(MessageType.AmiiboWritten, NextEventSeq(), ToImage540(image));
        }

        return true;
    }

    /// <summary>Forces the "game is scanning for an amiibo" flag on or off.</summary>
    public void SetGameScanning(bool scanning)
    {
        lock (_lock)
        {
            _gameScanningOverride = scanning;
        }
    }

    /// <summary>Resets the board as if its RESET button was pressed.</summary>
    public void PressReset()
    {
        lock (_lock)
        {
            StartBootLocked();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_cts.IsCancellationRequested)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        InMemoryDuplex? duplex;
        lock (_lock)
        {
            duplex = _duplex;
            _duplex = null;
            _attached = null;
        }

        duplex?.Disconnect(new DeviceError(DeviceErrorKind.Disconnected, "The demo device was switched off."));
        _cts.Dispose();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal InMemoryTransport Attach()
    {
        lock (_lock)
        {
            if (!_pluggedIn)
            {
                throw new DeviceException(DeviceErrorKind.PortNotFound, "The demo device is unplugged.");
            }

            if (_attached is not null)
            {
                throw new DeviceException(DeviceErrorKind.PortBusy, "The demo device is already in use.");
            }

            var duplex = new InMemoryDuplex(SimulatedDevice.PortName);
            _duplex = duplex;
            _attached = duplex.Device;
            _reader.Reset();
            return duplex.Host;
        }
    }

    private T Read<T>(Func<T> f)
    {
        lock (_lock)
        {
            return f();
        }
    }

    private void RaisePlugStateChanged()
    {
        EventHandler? h = PlugStateChanged;
        if (h is not null)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    h(this, EventArgs.Empty);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "PlugStateChanged handler threw");
                }
            });
        }
    }

    private TimeSpan Now => _clock.Elapsed;

    // ---- Main loop --------------------------------------------------------------------------

    private async Task RunAsync()
    {
        CancellationToken ct = _cts.Token;
        byte[] buffer = new byte[2048];
        var items = new List<FrameReaderItem>();
        while (!ct.IsCancellationRequested)
        {
            InMemoryTransport? port;
            lock (_lock)
            {
                port = _attached;
            }

            items.Clear();
            if (port is null)
            {
                try
                {
                    await Task.Delay(10, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
            else
            {
                try
                {
                    int n = await port.ReadAsync(buffer, TimeSpan.FromMilliseconds(10), ct).ConfigureAwait(false);
                    if (n > 0)
                    {
                        _reader.Feed(buffer.AsSpan(0, n), items);
                    }
                    else if (_reader.HasPending)
                    {
                        _reader.FlushIdle(items);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (DeviceException)
                {
                    lock (_lock)
                    {
                        if (ReferenceEquals(_attached, port))
                        {
                            _attached = null;
                            _duplex = null;
                            _companion = false;
                            _input = default;
                        }
                    }

                    continue;
                }
            }

            List<byte[]> toSend;
            lock (_lock)
            {
                foreach (FrameReaderItem item in items)
                {
                    if (item.Frame is { } f)
                    {
                        HandleFrameLocked(f);
                    }
                    else if (item.Text is { } t)
                    {
                        HandleTextLocked(t);
                    }
                }

                TickLocked();
                toSend = [.. _outbox];
                _outbox.Clear();
            }

            if (port is not null && toSend.Count > 0)
            {
                foreach (byte[] chunk in toSend)
                {
                    try
                    {
                        await port.WriteAsync(chunk, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is DeviceException or OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }
    }

    // ---- Time-driven behaviour --------------------------------------------------------------

    private bool BootingLocked => Now - _bootStarted < _options.BootDelay;

    private void StartBootLocked()
    {
        _bootStarted = Now;
        _bootAnnounced = false;
        _rebootAt = null;
        _companion = false;
        _input = default;
        _rumble = 0;
        _btPhaseStarted = Now + _options.BootDelay;
        _pairingMode = !_paired;
        _linkOff = false; // not saved: a restart connects again
        _reportsSent = 0;
        _reportsFailed = 0;
        RebootCount++;
    }

    private void TickLocked()
    {
        TimeSpan now = Now;
        if (_rebootAt is { } at && now >= at)
        {
            StartBootLocked();
        }

        if (BootingLocked || !_pluggedIn)
        {
            return;
        }

        if (!_bootAnnounced)
        {
            _bootAnnounced = true;
            SendTextLocked(
                "ets Jun  8 2016 00:22:57\r\n\r\n" +
                "rst:0xc (SW_CPU_RESET),boot:0x13 (SPI_FAST_FLASH_BOOT)\r\n" +
                "configsip: 0, SPIWP:0xee\r\n" +
                "I (31) boot: ESP-IDF v5.5 2nd stage bootloader\r\n" +
                $"I (512) app_main: JoyConESP {_options.FirmwareVersion} ({_type})\r\n" +
                "\nJoyConESP console ready, type 'help'\n");
        }

        UpdateCountersLocked(now);

        if (_options.Firmware != SimulatedFirmware.Current || !_companion)
        {
            return;
        }

        if (now - _lastHostFrame >= _options.KeepaliveTimeout)
        {
            _logger.LogDebug("Simulator: keepalive expired, back to text mode");
            _companion = false;
            _input = default;
            return;
        }

        // Host input expiry and rumble on ZR.
        bool inputApplied = now - _lastInputAt < _options.InputTimeout;
        bool zr = inputApplied && (_input.Buttons & (uint)SwitchButton.ZR) != 0;
        byte rumble = zr && CurrentBtStateLocked() == BluetoothState.Connected ? _options.ZrRumbleAmplitude : (byte)0;
        if (rumble != _rumble && now - _lastRumbleSent >= TimeSpan.FromMilliseconds(10))
        {
            _rumble = rumble;
            _lastRumbleSent = now;
            SendLocked(MessageType.Rumble, NextEventSeq(), Payloads.EncodeRumble(rumble));
        }

        DeviceStatus status = BuildStatusLocked();
        string key = StatusKey(status);
        bool changed = key != _lastStatusKey && now - _lastStatusSent >= TimeSpan.FromMilliseconds(20);
        if (changed || now - _lastStatusSent >= _options.StatusInterval)
        {
            SendStatusLocked(status, NextEventSeq());
        }

        if (_options.LogInterval > TimeSpan.Zero && now - _lastLogSent >= _options.LogInterval)
        {
            _lastLogSent = now;
            string text = string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                SampleLogs[_logIndex++ % SampleLogs.Length],
                (uint)UptimeLocked().TotalMilliseconds,
                FreeHeap);
            DeviceLogLevel level = text[0] == 'D' ? DeviceLogLevel.Debug : DeviceLogLevel.Info;
            SendLocked(MessageType.Log, NextEventSeq(), Payloads.EncodeLog(level, text));
        }
    }

    private void UpdateCountersLocked(TimeSpan now)
    {
        if (CurrentBtStateLocked() == BluetoothState.Connected)
        {
            int reports = (int)((now - _lastCounterUpdate).TotalMilliseconds / 15);
            if (reports > 0)
            {
                _reportsSent += (uint)reports;
                if (Random.Shared.Next(400) == 0)
                {
                    _reportsFailed++;
                }

                _lastCounterUpdate = now;
            }
        }
        else
        {
            _lastCounterUpdate = now;
        }
    }

    private const uint FreeHeap = 118_432;

    private TimeSpan UptimeLocked() => _bootStarted < TimeSpan.Zero ? Now : Now - _bootStarted;

    private BluetoothState CurrentBtStateLocked()
    {
        TimeSpan t = Now - _btPhaseStarted;
        if (t < TimeSpan.FromMilliseconds(500))
        {
            return BluetoothState.Starting;
        }

        if (_linkOff)
        {
            return BluetoothState.Off;
        }

        if (_pairingMode)
        {
            // Pretend the user opens Change Grip/Order a moment later.
            if (t >= _options.BluetoothConnectDelay + TimeSpan.FromSeconds(1))
            {
                _pairingMode = false;
                _paired = true;
                return BluetoothState.Connected;
            }

            return BluetoothState.Pairing;
        }

        return t >= _options.BluetoothConnectDelay ? BluetoothState.Connected : BluetoothState.Reconnecting;
    }

    private DeviceStatus BuildStatusLocked()
    {
        BluetoothState bt = CurrentBtStateLocked();
        bool connected = bt == BluetoothState.Connected;
        var flags = DeviceStatusFlags.None;
        if (connected)
        {
            flags |= DeviceStatusFlags.RumbleEnabled;
        }

        if (_amiibo is not null)
        {
            flags |= DeviceStatusFlags.AmiiboLoaded;
        }

        if (_amiibo is not null && _amiiboOnReader)
        {
            flags |= DeviceStatusFlags.AmiiboOnReader;
        }

        bool scanning = _gameScanningOverride ||
            (_options.SimulateGameScanning && connected && (Now - _btPhaseStarted).TotalSeconds % 30 is >= 20 and < 26);
        if (connected && scanning)
        {
            flags |= DeviceStatusFlags.GameScanningForAmiibo;
        }

        if (_wifi)
        {
            flags |= DeviceStatusFlags.WifiOn;
        }

        if (_paired)
        {
            flags |= DeviceStatusFlags.Paired;
        }

        if (_colors.Custom)
        {
            flags |= DeviceStatusFlags.CustomColors;
        }

        if (Now - _lastInputAt < _options.InputTimeout)
        {
            flags |= DeviceStatusFlags.HostInputActive;
        }

        byte lights = bt switch
        {
            BluetoothState.Connected => 0x01,
            BluetoothState.Pairing => 0xF0,
            BluetoothState.Reconnecting => 0x10,
            _ => 0x00,
        };

        return new DeviceStatus
        {
            BluetoothState = bt,
            ControllerType = _type,
            PlayerLights = lights,
            InputMode = connected ? (scanning ? (byte)0x31 : (byte)0x30) : (byte)0,
            Flags = flags,
            HostAddress = _paired ? SwitchAddress : null,
            Uptime = UptimeLocked(),
            ReportsSent = _reportsSent,
            ReportsFailed = _reportsFailed,
            FreeHeap = FreeHeap,
            Rumble = _rumble / 255f,
        };
    }

    private static string StatusKey(DeviceStatus s) =>
        $"{s.BluetoothState}|{s.ControllerType}|{s.PlayerLights}|{s.InputMode}|{(ushort)s.Flags}|{s.HostAddress}|{s.Rumble}";

    private void SendStatusLocked(DeviceStatus status, byte seq)
    {
        _lastStatusSent = Now;
        _lastStatusKey = StatusKey(status);
        SendLocked(MessageType.Status, seq, Payloads.EncodeStatus(status));
    }

    // ---- Incoming ---------------------------------------------------------------------------

    private void HandleTextLocked(string line)
    {
        if (BootingLocked || _options.Firmware == SimulatedFirmware.Silent || Faults.Silent || _companion)
        {
            return;
        }

        string cmd = line.Trim();
        if (cmd.Length == 0)
        {
            return;
        }

        if (cmd.Equals("help", StringComparison.OrdinalIgnoreCase) || cmd == "?")
        {
            SendTextLocked(
                "commands:\n" +
                "  press <btn> | release <btn> | stick <l|r> <x> <y>\n" +
                "  amiibo load <hex> | amiibo tap | amiibo remove | amiibo clear\n" +
                "  pair                          forget console, enter pairing mode\n" +
                "  type <pro|left|right>         change controller type (reboots, re-pair)\n" +
                "  status | reboot | help\n");
        }
        else if (cmd.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            SendTextLocked($"bt={CurrentBtStateLocked()} type={_type} amiibo={(_amiibo is null ? "none" : "loaded")}\n");
        }
        else
        {
            SendTextLocked("unknown command, try 'help'\n");
        }
    }

    private void HandleFrameLocked(Frame f)
    {
        _replying = true;
        try
        {
            HandleFrameCoreLocked(f);
        }
        finally
        {
            _replying = false;
        }
    }

    private void HandleFrameCoreLocked(Frame f)
    {
        if (BootingLocked || Faults.Silent || _options.Firmware != SimulatedFirmware.Current)
        {
            return; // booting, hung, or firmware without the protocol
        }

        int dropIn = Faults.DropEveryNthIncoming;
        if (dropIn > 0 && ++_incomingCount % dropIn == 0)
        {
            return;
        }

        _commandCounts[f.Type] = _commandCounts.GetValueOrDefault(f.Type) + 1;

        if (f.Type == MessageType.Hello)
        {
            HellosReceived++;
            HelloMessage hello;
            try
            {
                hello = Payloads.DecodeHello(f.Payload);
            }
            catch (ProtocolException)
            {
                Ack(f, AckStatus.BadLength);
                return;
            }

            SendLocked(MessageType.HelloResp, f.Seq, Payloads.EncodeHelloResponse(BuildInfoLocked()));
            if (hello.ProtocolVersion == _options.ProtocolVersion)
            {
                if (!_companion)
                {
                    _logger.LogDebug("Simulator: entering companion mode");
                }

                _companion = true;
                _lastHostFrame = Now;
                _lastStatusKey = null; // send a fresh STATUS soon
            }

            return;
        }

        if (!_companion)
        {
            return; // text mode ignores every frame except HELLO
        }

        _lastHostFrame = Now;
        switch (f.Type)
        {
            case MessageType.Ping:
                SendLocked(MessageType.Pong, f.Seq, Payloads.EncodePong((uint)UptimeLocked().TotalMilliseconds));
                break;
            case MessageType.GetStatus:
                SendStatusLocked(BuildStatusLocked(), f.Seq);
                break;
            case MessageType.Bye:
                ByesReceived++;
                Ack(f, AckStatus.Ok);
                _companion = false;
                _input = default;
                break;
            case MessageType.SetInput:
                if (Payloads.TryDecodeInput(f.Payload, out InputReport report))
                {
                    _input = report;
                    _lastInputAt = Now;
                    InputReportsReceived++;
                    if (report.IsNeutral)
                    {
                        NeutralInputReportsReceived++;
                    }
                }

                break;
            case MessageType.ClearInput:
                _input = default;
                _lastInputAt = TimeSpan.FromHours(-1);
                Ack(f, AckStatus.Ok);
                break;
            case MessageType.AmiiboLoad:
                HandleAmiiboLoadLocked(f);
                break;
            case MessageType.AmiiboPresent:
                if (f.Payload.Length != 1)
                {
                    Ack(f, AckStatus.BadLength);
                }
                else if (_amiibo is null)
                {
                    Ack(f, AckStatus.NotFound);
                }
                else
                {
                    _amiiboOnReader = f.Payload[0] != 0;
                    Ack(f, AckStatus.Ok);
                }

                break;
            case MessageType.AmiiboClear:
                _amiibo = null;
                _amiiboOnReader = false;
                Ack(f, AckStatus.Ok);
                break;
            case MessageType.AmiiboRead:
                if (_amiibo is null)
                {
                    Ack(f, AckStatus.NotFound);
                }
                else
                {
                    SendLocked(MessageType.AmiiboData, f.Seq, ToImage540(_amiibo));
                }

                break;
            case MessageType.SetLink:
                if (f.Payload.Length != 1)
                {
                    Ack(f, AckStatus.BadLength);
                }
                else if (f.Payload[0] > 1)
                {
                    Ack(f, AckStatus.BadArgument);
                }
                else
                {
                    bool off = f.Payload[0] == 0;
                    if (off != _linkOff)
                    {
                        _linkOff = off;
                        _btPhaseStarted = Now - TimeSpan.FromMilliseconds(500); // reconnects after the usual delay
                    }

                    Ack(f, AckStatus.Ok);
                }

                break;
            case MessageType.Pair:
                _linkOff = false;
                _paired = false;
                _pairingMode = true;
                _btPhaseStarted = Now - TimeSpan.FromMilliseconds(500);
                Ack(f, AckStatus.Ok);
                break;
            case MessageType.SetType:
                if (f.Payload.Length != 1)
                {
                    Ack(f, AckStatus.BadLength);
                }
                else if (f.Payload[0] is < 1 or > 3)
                {
                    Ack(f, AckStatus.BadArgument);
                }
                else
                {
                    var newType = (ControllerType)f.Payload[0];
                    if (newType != _type)
                    {
                        _type = newType;
                        _paired = false; // the new type has to be paired again
                    }

                    Ack(f, AckStatus.Ok);
                    _rebootAt ??= Now + TimeSpan.FromMilliseconds(300);
                }

                break;
            case MessageType.Reboot:
                Ack(f, AckStatus.Ok);
                _rebootAt ??= Now + TimeSpan.FromMilliseconds(300);
                break;
            case MessageType.FactoryReset:
                _type = ControllerType.Pro;
                _paired = false;
                _amiibo = null;
                _amiiboOnReader = false;
                _wifi = false;
                _colors = ControllerColors.Default;
                Ack(f, AckStatus.Ok);
                _rebootAt ??= Now + TimeSpan.FromMilliseconds(300);
                break;
            case MessageType.SetWifi:
                if (f.Payload.Length != 1)
                {
                    Ack(f, AckStatus.BadLength);
                }
                else
                {
                    _wifi = f.Payload[0] != 0;
                    Ack(f, AckStatus.Ok);
                }

                break;
            case MessageType.SetColors:
                if (f.Payload.Length != Payloads.ColorsLength)
                {
                    Ack(f, AckStatus.BadLength);
                }
                else
                {
                    _colors = Payloads.DecodeColors(f.Payload);
                    Ack(f, AckStatus.Ok);
                }

                break;
            case MessageType.GetColors:
                SendLocked(MessageType.Colors, f.Seq, Payloads.EncodeColors(_colors));
                break;
            case MessageType.SetLicence:
                if (_options.ChipId is null)
                {
                    Ack(f, AckStatus.Unsupported);
                }
                else if (f.Payload.Length > ProtocolConstants.LicenceMaxSize)
                {
                    Ack(f, AckStatus.BadLength);
                }
                else
                {
                    _licence = f.Payload.ToArray();
                    Ack(f, AckStatus.Ok);
                }

                break;
            case MessageType.GetLicence:
                if (_options.ChipId is null)
                {
                    Ack(f, AckStatus.Unsupported);
                }
                else
                {
                    SendLocked(MessageType.Licence, f.Seq, _licence);
                }

                break;
            default:
                Ack(f, AckStatus.Unsupported);
                break;
        }
    }

    private void HandleAmiiboLoadLocked(Frame f)
    {
        if (f.Payload.Length < 1 + ProtocolConstants.AmiiboMinSize || f.Payload.Length > 1 + ProtocolConstants.AmiiboMaxSize)
        {
            Ack(f, AckStatus.BadLength);
            return;
        }

        (bool place, byte[] data) = Payloads.DecodeAmiiboLoad(f.Payload);
        if (AmiiboParser.Inspect(data).LooksDecrypted)
        {
            Ack(f, AckStatus.BadArgument);
            return;
        }

        _amiibo = data;
        _amiiboOnReader = place;
        Ack(f, AckStatus.Ok);
    }

    private DeviceInfo BuildInfoLocked() => new()
    {
        ProtocolVersion = _options.ProtocolVersion,
        FirmwareVersion = _options.FirmwareVersion,
        BuildId = "51a7ed0c0ffee123",
        IdfVersion = "v5.5.7",
        BluetoothAddress = _options.BluetoothAddress,
        ControllerType = _type,
        Capabilities = (DeviceCapabilities)0x7F | (_options.ChipId is null ? 0 : DeviceCapabilities.Licence),
        MaxPayload = ProtocolConstants.MaxPayload,
        InputTimeoutMs = (int)_options.InputTimeout.TotalMilliseconds,
        ChipId = _options.ChipId,
    };

    private static byte[] ToImage540(byte[] data)
    {
        byte[] image = new byte[ProtocolConstants.AmiiboImageSize];
        data.AsSpan(0, Math.Min(data.Length, image.Length)).CopyTo(image);
        return image;
    }

    // ---- Outgoing ---------------------------------------------------------------------------

    private byte NextEventSeq() => _eventSeq++;

    private void Ack(Frame f, AckStatus status) => SendLocked(MessageType.Ack, f.Seq, Payloads.EncodeAck(f.Type, status));

    private void SendLocked(MessageType type, byte seq, byte[] payload)
    {
        if (Faults.Silent || _attached is null)
        {
            return;
        }

        long n = ++_outgoingCount;
        int drop = Faults.DropEveryNthOutgoing;
        if (drop > 0 && n % drop == 0)
        {
            return;
        }

        int dropResponse = Faults.DropEveryNthResponse;
        if (_replying && type != MessageType.AmiiboWritten && dropResponse > 0 && ++_responseCount % dropResponse == 0)
        {
            return;
        }

        int inject = Faults.InjectTextEveryNth;
        if (inject > 0 && n % inject == 0 && Faults.InjectedText is { Length: > 0 } text)
        {
            _outbox.Add(Encoding.UTF8.GetBytes(text + "\n"));
        }

        byte[] frame = FrameEncoder.Encode(type, seq, payload);
        int corrupt = Faults.CorruptCrcEveryNthOutgoing;
        if (corrupt > 0 && n % corrupt == 0)
        {
            int i = frame.Length - 2; // last encoded byte (part of the CRC)
            frame[i] = frame[i] == 0xFF ? (byte)0xFE : (byte)(frame[i] + 1);
        }

        _outbox.Add(frame);
    }

    private void SendTextLocked(string text)
    {
        if (Faults.Silent || _attached is null || _options.Firmware == SimulatedFirmware.Silent)
        {
            return;
        }

        _outbox.Add(Encoding.UTF8.GetBytes(text));
    }

    /// <summary>The host end of the simulated port.</summary>
    private sealed class SimulatedPortTransport : ISerialTransport
    {
        private readonly SimulatedDongle _dongle;
        private InMemoryTransport? _inner;

        public SimulatedPortTransport(SimulatedDongle dongle) => _dongle = dongle;

        public string PortName => SimulatedDevice.PortName;

        public bool IsOpen => _inner?.IsOpen ?? false;

        public event EventHandler<DeviceError?>? Closed;

        public async Task OpenAsync(CancellationToken ct)
        {
            if (_inner is not null)
            {
                throw new InvalidOperationException("The transport was already opened.");
            }

            InMemoryTransport inner = _dongle.Attach();
            inner.Closed += (_, e) => Closed?.Invoke(this, e);
            _inner = inner;
            await inner.OpenAsync(ct).ConfigureAwait(false);
        }

        public ValueTask<int> ReadAsync(Memory<byte> buffer, TimeSpan timeout, CancellationToken ct) =>
            (_inner ?? throw new InvalidOperationException("Open the transport first.")).ReadAsync(buffer, timeout, ct);

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) =>
            (_inner ?? throw new DeviceException(DeviceErrorKind.Disconnected, "The demo device isn't open.")).WriteAsync(data, ct);

        public ValueTask CloseAsync() => _inner?.CloseAsync() ?? ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => CloseAsync();
    }
}
