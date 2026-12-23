using System.Runtime.ExceptionServices;
using JoyConEsp.Companion.Core.Protocol;
using JoyConEsp.Companion.Core.Simulation;
using JoyConEsp.Companion.Core.Transport;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Settings;
using JoyConEsp.Companion.Switch;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoyConEsp.Companion.Core.Connection;

/// <summary>
/// Owns the connection to the user's dongle: connects, reconnects after unplug or reboot,
/// recognises the dongle by Bluetooth address, detects boards that need firmware, and lends
/// the port out for flashing.
/// </summary>
/// <remarks>
/// <para>Thread safety: all members are thread-safe. State transitions are serialised; the
/// state properties can be read at any time.</para>
/// <para>Events (including <see cref="StateChanged"/>) are raised one at a time, in order, on a
/// thread-pool thread. Marshal to the UI thread yourself.</para>
/// <para>Auto-connect: when <see cref="PreferredDongleAddress"/> is set, likely ports are probed
/// with HELLO (never the bootloader) at start and whenever ports change. Without it, nothing
/// connects until <see cref="ConnectAsync"/> (onboarding). After a successful
/// <see cref="ConnectAsync"/> the same device is reconnected automatically when it comes back
/// (<see cref="AutoReconnect"/>).</para>
/// </remarks>
public sealed class DongleManager : IDongleManager, IDisposable
{
    private static readonly TimeSpan ScanHandshakeTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan FailedActionReconnectWindow = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RebootGracePeriod = TimeSpan.FromMilliseconds(700);

    private readonly IDeviceDiscovery _discovery;
    private readonly ISerialTransportFactory _factory;
    private readonly CoreOptions _options;
    private readonly ISettingsStore? _settings;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly EventQueue _events;
    private readonly Lock _ctsLock = new();
    private CancellationTokenSource _background;

    private volatile DongleState _state = DongleState.NoDevice;
    private volatile string _stateMessage = "No board selected.";
    private volatile DeviceError? _lastError;
    private volatile DongleConnection? _connection;
    private volatile SerialDeviceCandidate? _device;
    private volatile DeviceInfo? _info;
    private volatile DeviceStatus? _status;
    private volatile string? _preferredAddress;
    private volatile bool _autoReconnect = true;
    private SerialDeviceCandidate? _target;
    private bool _started;
    private bool _busy;
    private bool _userDisconnected;
    private volatile bool _disposed;
    private int _autoConnectRunning;
    private volatile bool _autoConnectAgain;

    /// <summary>Creates the manager. Call <see cref="Start"/> to begin watching.</summary>
    /// <param name="discovery">Port discovery and probing.</param>
    /// <param name="factory">Opens ports (including the simulated one).</param>
    /// <param name="options">Core options.</param>
    /// <param name="settings">Optional: <see cref="AppSettings.LastPortName"/> is used as a hint for which port to try first.</param>
    /// <param name="loggerFactory">Logger factory.</param>
    public DongleManager(
        IDeviceDiscovery discovery,
        ISerialTransportFactory factory,
        CoreOptions? options = null,
        ISettingsStore? settings = null,
        ILoggerFactory? loggerFactory = null)
    {
        _discovery = discovery ?? throw new ArgumentNullException(nameof(discovery));
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _options = options ?? new CoreOptions();
        _settings = settings;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _logger = _loggerFactory.CreateLogger<DongleManager>();
        _events = new EventQueue(_logger);
        _background = new CancellationTokenSource();
    }

    /// <inheritdoc />
    public DongleState State => _state;

    /// <inheritdoc />
    public string StateMessage => _stateMessage;

    /// <inheritdoc />
    public DeviceError? LastError => _lastError;

    /// <inheritdoc />
    public IDongleConnection? Connection => _state == DongleState.Connected ? _connection : null;

    /// <inheritdoc />
    public SerialDeviceCandidate? Device => _device;

    /// <inheritdoc />
    public DeviceInfo? Info => _info;

    /// <inheritdoc />
    public DeviceStatus? Status => _status;

    /// <inheritdoc />
    public string? PreferredDongleAddress
    {
        get => _preferredAddress;
        set
        {
            string? normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToUpperInvariant();
            if (normalized == _preferredAddress)
            {
                return;
            }

            _preferredAddress = normalized;
            if (normalized is not null && _state is DongleState.NoDevice or DongleState.Error or DongleState.NeedsFirmware)
            {
                KickAutoConnect();
            }
        }
    }

    /// <inheritdoc />
    public bool AutoReconnect
    {
        get => _autoReconnect;
        set => _autoReconnect = value;
    }

    /// <inheritdoc />
    public event EventHandler? StateChanged;

    /// <inheritdoc />
    public event EventHandler<DeviceStatus>? StatusChanged;

    /// <inheritdoc />
    public event EventHandler<float>? RumbleChanged;

    /// <inheritdoc />
    public event EventHandler<byte[]>? AmiiboWritten;

    /// <inheritdoc />
    public event EventHandler<DeviceLogEntry>? LogReceived;

    /// <inheritdoc />
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_ctsLock)
        {
            if (_started)
            {
                return;
            }

            _started = true;
        }

        _discovery.DevicesChanged += OnDevicesChanged;
        _ = Task.Run(() =>
        {
            try
            {
                _discovery.StartWatching();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Couldn't start watching for devices");
            }

            KickAutoConnect();
        });
    }

    /// <inheritdoc />
    public async Task<bool> ConnectAsync(SerialDeviceCandidate device, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ObjectDisposedException.ThrowIf(_disposed, this);
        CancelBackgroundWork();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_busy)
            {
                throw new InvalidOperationException("The board is busy (firmware update in progress).");
            }

            _userDisconnected = false;
            return await ConnectLockedAsync(device, _options.Connection.HandshakeTimeout, diagnose: true, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task DisconnectAsync()
    {
        if (_disposed)
        {
            return;
        }

        CancelBackgroundWork();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _userDisconnected = true;
            _target = null;
            await CloseConnectionLockedAsync().ConfigureAwait(false);
            SetState(DongleState.NoDevice, "Disconnected.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void SendInput(in ControllerInput input) => _connection?.SendInput(in input);

    /// <inheritdoc />
    public async Task<T> RunWithPortAsync<T>(SerialDeviceCandidate device, Func<string, CancellationToken, Task<T>> action, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(action);
        ObjectDisposedException.ThrowIf(_disposed, this);

        CancelBackgroundWork();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_busy)
            {
                throw new InvalidOperationException("The board is already busy.");
            }

            _busy = true;
            await CloseConnectionLockedAsync().ConfigureAwait(false);
            _device = device;
            _target = device;
            SetState(DongleState.Busy, $"Working with the board on {Display(device)}…");
        }
        finally
        {
            _gate.Release();
        }

        T result = default!;
        ExceptionDispatchInfo? failure = null;
        try
        {
            result = await action(device.PortName, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ExceptionDispatchInfo.Capture(ex);
        }

        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            _busy = false;
            if (!_disposed)
            {
                CancellationToken bg = BackgroundToken();
                TimeSpan window = failure is null ? _options.RebootReconnectWindow : FailedActionReconnectWindow;
                SetState(DongleState.Connecting, "Waiting for the board to start…");
                try
                {
                    if (!await ReconnectLoopLockedAsync(device, window, bg).ConfigureAwait(false))
                    {
                        await DiagnoseLockedAsync(device, bg).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Superseded by a user action or disposal.
                }
            }
        }
        finally
        {
            _gate.Release();
        }

        failure?.Throw();
        return result;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _discovery.DevicesChanged -= OnDevicesChanged;
        CancelBackgroundWork();
        bool entered = await _gate.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        try
        {
            await CloseConnectionLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            if (entered)
            {
                _gate.Release();
            }
        }

        _events.Complete();
    }

    /// <summary>Starts an asynchronous shutdown without waiting. Prefer <see cref="DisposeAsync"/>.</summary>
    public void Dispose()
    {
        if (!_disposed)
        {
            _ = DisposeAsync().AsTask();
        }
    }

    // ---- Connecting ----------------------------------------------------------------------------

    private async Task<bool> ConnectLockedAsync(SerialDeviceCandidate device, TimeSpan handshakeTimeout, bool diagnose, CancellationToken ct)
    {
        await CloseConnectionLockedAsync().ConfigureAwait(false);
        _device = device;
        SetState(DongleState.Connecting, $"Connecting to {Display(device)}…");
        try
        {
            DongleConnection conn = await OpenConnectionAsync(device, handshakeTimeout, ct).ConfigureAwait(false);
            Attach(conn, device);
            return true;
        }
        catch (ProtocolMismatchException ex)
        {
            HandleMismatch(device, ex);
            return false;
        }
        catch (DeviceException ex) when (ex.Kind == DeviceErrorKind.Timeout && diagnose)
        {
            return await DiagnoseLockedAsync(device, ct).ConfigureAwait(false);
        }
        catch (DeviceException ex)
        {
            SetState(ex.Kind == DeviceErrorKind.PortNotFound ? DongleState.NoDevice : DongleState.Error, ex.Message, ex.ToError());
            return false;
        }
    }

    private async Task<DongleConnection> OpenConnectionAsync(SerialDeviceCandidate device, TimeSpan handshakeTimeout, CancellationToken ct)
    {
        ISerialTransport transport = _factory.Create(device.PortName);
        DongleConnectionOptions options = _options.Connection with { HandshakeTimeout = handshakeTimeout };
        return await DongleConnection.ConnectAsync(transport, _loggerFactory.CreateLogger<DongleConnection>(), options, ct).ConfigureAwait(false);
    }

    private void Attach(DongleConnection conn, SerialDeviceCandidate device)
    {
        conn.StatusChanged += OnConnStatus;
        conn.RumbleChanged += OnConnRumble;
        conn.AmiiboWritten += OnConnAmiiboWritten;
        conn.LogReceived += OnConnLog;
        conn.Closed += OnConnClosed;
        _connection = conn;
        _device = device;
        _target = device;
        _info = conn.Info;
        _status = conn.LastStatus;
        string message = SimulatedDevice.IsSimulated(device)
            ? "Connected to the demo device."
            : $"Connected on {device.PortName} (firmware {conn.Info.FirmwareVersion}).";
        SetState(DongleState.Connected, message);

        if (!conn.IsOpen)
        {
            // It closed between the handshake and subscribing: handle it like any other close.
            _ = Task.Run(() => OnConnectionClosedAsync(conn));
        }
    }

    private void Detach(DongleConnection conn)
    {
        conn.StatusChanged -= OnConnStatus;
        conn.RumbleChanged -= OnConnRumble;
        conn.AmiiboWritten -= OnConnAmiiboWritten;
        conn.LogReceived -= OnConnLog;
        conn.Closed -= OnConnClosed;
        if (ReferenceEquals(_connection, conn))
        {
            _connection = null;
        }
    }

    private async Task CloseConnectionLockedAsync()
    {
        DongleConnection? conn = _connection;
        if (conn is null)
        {
            return;
        }

        Detach(conn);
        _status = null;
        try
        {
            await conn.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Closing the connection failed");
        }
    }

    private void HandleMismatch(SerialDeviceCandidate device, ProtocolMismatchException ex)
    {
        _device = device;
        _info = ex.Info;
        SetState(ex.FirmwareIsNewer ? DongleState.Error : DongleState.NeedsFirmware, ex.Message, ex.ToError());
    }

    /// <summary>Retries HELLO on <paramref name="device"/> until it answers or the window passes.</summary>
    private async Task<bool> ReconnectLoopLockedAsync(SerialDeviceCandidate device, TimeSpan window, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow + window;
        DeviceException? last = null;
        int attempt = 0;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            attempt++;
            if (!IsPresent(device))
            {
                await Task.Delay(300, ct).ConfigureAwait(false);
                continue;
            }

            TimeSpan remaining = deadline - DateTime.UtcNow;
            TimeSpan handshake = remaining < _options.Connection.HandshakeTimeout ? remaining : _options.Connection.HandshakeTimeout;
            if (handshake < TimeSpan.FromMilliseconds(500))
            {
                handshake = TimeSpan.FromMilliseconds(500);
            }

            try
            {
                DongleConnection conn = await OpenConnectionAsync(device, handshake, ct).ConfigureAwait(false);
                Attach(conn, device);
                return true;
            }
            catch (ProtocolMismatchException ex)
            {
                HandleMismatch(device, ex);
                return true; // answered; nothing more to retry
            }
            catch (DeviceException ex)
            {
                last = ex;
                _logger.LogDebug("Reconnect attempt {Attempt} on {Port} failed: {Message}", attempt, device.PortName, ex.Message);
                await Task.Delay(ex.Kind == DeviceErrorKind.Timeout ? 100 : 500, ct).ConfigureAwait(false);
            }
        }

        if (last is not null)
        {
            _lastError = last.ToError();
        }

        return false;
    }

    /// <summary>Works out why <paramref name="device"/> didn't answer HELLO and sets the state accordingly.</summary>
    private async Task<bool> DiagnoseLockedAsync(SerialDeviceCandidate device, CancellationToken ct)
    {
        if (!IsPresent(device))
        {
            SetState(DongleState.NoDevice, "The board isn't plugged in. Plug it in to reconnect.");
            return false;
        }

        DeviceProbeResult probe = await _discovery.ProbeAsync(device, allowBootloader: false, ct).ConfigureAwait(false);
        switch (probe.Outcome)
        {
            case ProbeOutcome.JoyConEsp when probe.Error is null:
                // It answered this time (it was probably still booting).
                try
                {
                    Attach(await OpenConnectionAsync(device, _options.Connection.HandshakeTimeout, ct).ConfigureAwait(false), device);
                    return true;
                }
                catch (ProtocolMismatchException ex)
                {
                    HandleMismatch(device, ex);
                    return false;
                }
                catch (DeviceException ex)
                {
                    SetState(DongleState.Error, "The board answers only now and then. Unplug it, plug it back in and try again.", ex.ToError());
                    return false;
                }

            case ProbeOutcome.JoyConEsp:
                _info = probe.Info;
                SetState(DongleState.Error, probe.Message, probe.Error);
                return false;
            case ProbeOutcome.LegacyJoyConEsp:
            case ProbeOutcome.NoResponse:
            case ProbeOutcome.CompatibleEsp32:
                _info = probe.Info;
                SetState(DongleState.NeedsFirmware, probe.Message, probe.Error ?? new DeviceError(DeviceErrorKind.ProtocolMismatch, probe.Message));
                return false;
            default:
                SetState(DongleState.Error, probe.Message, probe.Error);
                return false;
        }
    }

    // ---- Auto-connect ---------------------------------------------------------------------------

    private void OnDevicesChanged(object? sender, EventArgs e) => KickAutoConnect();

    private void KickAutoConnect()
    {
        if (_disposed || !_started)
        {
            return;
        }

        if (Interlocked.Exchange(ref _autoConnectRunning, 1) == 1)
        {
            _autoConnectAgain = true;
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                do
                {
                    _autoConnectAgain = false;
                    await AutoConnectOnceAsync().ConfigureAwait(false);
                }
                while (_autoConnectAgain && !_disposed);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Auto-connect failed");
            }
            finally
            {
                Volatile.Write(ref _autoConnectRunning, 0);
            }
        });
    }

    private async Task AutoConnectOnceAsync()
    {
        CancellationToken ct = BackgroundToken();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_busy || _userDisconnected || _disposed || _state is DongleState.Connected or DongleState.Busy)
            {
                return;
            }

            IReadOnlyList<SerialDeviceCandidate> devices = _discovery.GetDevices().Where(d => d.PortName.Length > 0).ToList();
            var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. The device we were connected to came back.
            if (_target is { } target && _autoReconnect && FindSame(devices, target) is { } back)
            {
                tried.Add(back.PortName);
                _logger.LogInformation("{Port} is back; reconnecting", back.PortName);
                SetState(DongleState.Connecting, $"Reconnecting to {Display(back)}…");
                if (await ReconnectLoopLockedAsync(back, _options.Connection.HandshakeTimeout + TimeSpan.FromSeconds(2), ct).ConfigureAwait(false))
                {
                    return;
                }

                if (_preferredAddress is null)
                {
                    await DiagnoseLockedAsync(back, ct).ConfigureAwait(false);
                    return;
                }
            }

            // 2. Look for the preferred dongle by Bluetooth address.
            string? preferred = _preferredAddress;
            if (preferred is null)
            {
                if (_state is DongleState.Connecting)
                {
                    SetState(DongleState.NoDevice, "The board isn't plugged in. Plug it in to reconnect.");
                }

                return;
            }

            string? hintPort = _settings?.Current.LastPortName;
            List<SerialDeviceCandidate> candidates = devices
                .Where(d => !tried.Contains(d.PortName))
                .Where(d => d.IsLikelyEsp32 || SimulatedDevice.IsSimulated(d) || string.Equals(d.PortName, hintPort, StringComparison.OrdinalIgnoreCase))
                .Where(d => d.DriverErrorCode is null)
                .OrderBy(d => string.Equals(d.PortName, hintPort, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ToList();

            foreach (SerialDeviceCandidate c in candidates)
            {
                ct.ThrowIfCancellationRequested();
                DongleConnection conn;
                try
                {
                    conn = await OpenConnectionAsync(c, ScanHandshakeTimeout, ct).ConfigureAwait(false);
                }
                catch (ProtocolMismatchException ex) when (Payloads.AddressEquals(ex.Info?.BluetoothAddress, preferred))
                {
                    HandleMismatch(c, ex);
                    return;
                }
                catch (DeviceException ex)
                {
                    _logger.LogDebug("No JoyConESP on {Port}: {Message}", c.PortName, ex.Message);
                    continue;
                }

                if (Payloads.AddressEquals(conn.Info.BluetoothAddress, preferred))
                {
                    Attach(conn, c);
                    return;
                }

                _logger.LogInformation("{Port} has a different JoyConESP ({Address}); skipping", c.PortName, conn.Info.BluetoothAddress);
                await conn.DisposeAsync().ConfigureAwait(false);
            }

            // 3. Not found. If the usual port has a board without the firmware, say so.
            SerialDeviceCandidate? suspect =
                candidates.FirstOrDefault(d => string.Equals(d.PortName, hintPort, StringComparison.OrdinalIgnoreCase)) ??
                (candidates.Count(d => d.IsLikelyEsp32) == 1 ? candidates.First(d => d.IsLikelyEsp32) : null);
            if (suspect is not null)
            {
                DeviceProbeResult probe = await _discovery.ProbeAsync(suspect, allowBootloader: false, ct).ConfigureAwait(false);
                if (probe.Outcome is ProbeOutcome.LegacyJoyConEsp or ProbeOutcome.NoResponse)
                {
                    _device = suspect;
                    _info = probe.Info;
                    SetState(DongleState.NeedsFirmware, probe.Message, probe.Error);
                    return;
                }
            }

            SetState(DongleState.NoDevice, "Plug in your JoyConESP dongle.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private static SerialDeviceCandidate? FindSame(IEnumerable<SerialDeviceCandidate> devices, SerialDeviceCandidate target) =>
        devices.FirstOrDefault(d => d.InstanceId is not null && string.Equals(d.InstanceId, target.InstanceId, StringComparison.OrdinalIgnoreCase)) ??
        devices.FirstOrDefault(d => string.Equals(d.PortName, target.PortName, StringComparison.OrdinalIgnoreCase));

    private bool IsPresent(SerialDeviceCandidate device)
    {
        try
        {
            return _discovery.GetDevices().Any(d => string.Equals(d.PortName, device.PortName, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Device list failed");
            return true; // assume present and let the open fail
        }
    }

    // ---- Connection events ----------------------------------------------------------------------

    private void OnConnStatus(object? sender, DeviceStatus s)
    {
        if (ReferenceEquals(sender, _connection))
        {
            _status = s;
            _events.Post(() => StatusChanged?.Invoke(this, s));
        }
    }

    private void OnConnRumble(object? sender, float amplitude) => _events.Post(() => RumbleChanged?.Invoke(this, amplitude));

    private void OnConnAmiiboWritten(object? sender, byte[] data) => _events.Post(() => AmiiboWritten?.Invoke(this, data));

    private void OnConnLog(object? sender, DeviceLogEntry entry) => _events.Post(() => LogReceived?.Invoke(this, entry));

    private void OnConnClosed(object? sender, DeviceError? error)
    {
        if (sender is DongleConnection conn)
        {
            _ = Task.Run(() => OnConnectionClosedAsync(conn));
        }
    }

    private async Task OnConnectionClosedAsync(DongleConnection conn)
    {
        CancellationToken ct = BackgroundToken();
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (!ReferenceEquals(conn, _connection))
            {
                return; // already replaced or closed by us
            }

            Detach(conn);
            await conn.DisposeAsync().ConfigureAwait(false);
            _status = null;
            SerialDeviceCandidate device = _device ?? SimulatedDevice.Candidate;
            ConnectionCloseReason reason = conn.CloseReason ?? ConnectionCloseReason.Error;
            _logger.LogInformation("Connection to {Port} ended ({Reason})", device.PortName, reason);

            switch (reason)
            {
                case ConnectionCloseReason.Rebooting:
                case ConnectionCloseReason.BoardRestarted:
                    SetState(DongleState.Connecting, "The board is restarting…");
                    if (reason == ConnectionCloseReason.Rebooting)
                    {
                        // The firmware restarts about 300 ms after its ACK; don't catch it before that.
                        await Task.Delay(RebootGracePeriod, ct).ConfigureAwait(false);
                    }

                    if (!await ReconnectLoopLockedAsync(device, _options.RebootReconnectWindow, ct).ConfigureAwait(false))
                    {
                        await DiagnoseLockedAsync(device, ct).ConfigureAwait(false);
                    }

                    break;

                case ConnectionCloseReason.PortLost when !IsPresent(device):
                    _lastError = conn.CloseError;
                    SetState(DongleState.NoDevice, "The board was unplugged. Plug it back in to reconnect.", conn.CloseError);
                    break;

                default:
                    if (!_autoReconnect)
                    {
                        SetState(DongleState.Error, conn.CloseError?.Message ?? "The connection to the board was lost.", conn.CloseError);
                        break;
                    }

                    SetState(DongleState.Connecting, "Lost contact with the board. Reconnecting…", conn.CloseError);
                    if (!await ReconnectLoopLockedAsync(device, _options.RebootReconnectWindow, ct).ConfigureAwait(false))
                    {
                        await DiagnoseLockedAsync(device, ct).ConfigureAwait(false);
                    }

                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // A user action took over.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Handling the closed connection failed");
            SetState(DongleState.Error, "Something went wrong with the connection. Unplug the board and plug it back in.", new DeviceError(DeviceErrorKind.Unknown, ex.Message));
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---- Helpers --------------------------------------------------------------------------------

    private void SetState(DongleState state, string message, DeviceError? error = null)
    {
        bool changed = state != _state || message != _stateMessage;
        _state = state;
        _stateMessage = message;
        if (error is not null || state == DongleState.Connected)
        {
            _lastError = error;
        }

        if (!changed)
        {
            return;
        }

        _logger.LogInformation("Dongle state: {State} — {Message}", state, message);
        _events.Post(() => StateChanged?.Invoke(this, EventArgs.Empty));
    }

    private CancellationToken BackgroundToken()
    {
        lock (_ctsLock)
        {
            return _background.Token;
        }
    }

    private void CancelBackgroundWork()
    {
        CancellationTokenSource old;
        lock (_ctsLock)
        {
            old = _background;
            _background = new CancellationTokenSource();
            if (_disposed)
            {
                _background.Cancel();
            }
        }

        // Not disposed: background work may still hold its token. It owns no timers once cancelled.
        old.Cancel();
    }

    private static string Display(SerialDeviceCandidate device) =>
        SimulatedDevice.IsSimulated(device) ? "the demo device" : device.PortName;
}
