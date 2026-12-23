using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.App.Services;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Settings;
using JoyConEsp.Companion.Switch;
using JoyConEsp.Companion.Updates;

namespace JoyConEsp.Companion.App.ViewModels;

public enum ConnectionKind
{
    Off,
    Warning,
    Ok,
    Pairing,
}

/// <summary>One of the four player LEDs.</summary>
public sealed partial class PlayerLed : ObservableObject
{
    [ObservableProperty] private bool _isOn;
    [ObservableProperty] private bool _isFlashing;
}

/// <summary>
/// The app-wide live state (board, Switch, capture, profile, updates) as bindable
/// properties on the UI thread. Title bar, dashboard, device page and tray all read it.
/// </summary>
public sealed partial class AppStatus : ObservableObject
{
    private readonly IDongleManager _dongle;
    private readonly IInputEngine _engine;
    private readonly ISettingsStore _settings;
    private readonly ProfileManager _profiles;
    private readonly IAppUpdateService _appUpdates;
    private readonly FirmwareUpdateState _firmwareUpdates;
    private readonly IUiDispatcher _ui;

    public AppStatus(IDongleManager dongle, IInputEngine engine, ISettingsStore settings, ProfileManager profiles,
        IAppUpdateService appUpdates, FirmwareUpdateState firmwareUpdates, IUiDispatcher ui)
    {
        _dongle = dongle;
        _engine = engine;
        _settings = settings;
        _profiles = profiles;
        _appUpdates = appUpdates;
        _firmwareUpdates = firmwareUpdates;
        _ui = ui;

        for (int i = 0; i < 4; i++) Leds.Add(new PlayerLed());

        _dongle.StateChanged += (_, _) => _ui.Post(RefreshDevice);
        _dongle.StatusChanged += (_, _) => _ui.Post(RefreshDevice);
        _engine.CaptureStateChanged += (_, _) => _ui.Post(RefreshCapture);
        _settings.Saved += (_, _) => _ui.Post(() => { RefreshCapture(); RefreshUpdates(); });
        _profiles.ActiveChanged += (_, _) => _ui.Post(RefreshProfile);
        _appUpdates.StateChanged += (_, _) => _ui.Post(RefreshUpdates);
        _firmwareUpdates.Changed += (_, _) => _ui.Post(RefreshUpdates);

        RefreshDevice();
        RefreshCapture();
        RefreshProfile();
        RefreshUpdates();
    }

    public ObservableCollection<PlayerLed> Leds { get; } = [];

    // Board
    [ObservableProperty] private DongleState _dongleState;
    [ObservableProperty] private string _stateMessage = "";
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _needsFirmware;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _hasError;
    [ObservableProperty] private string? _errorHelp;
    [ObservableProperty] private DeviceInfo? _info;
    [ObservableProperty] private DeviceStatus? _status;
    [ObservableProperty] private string _portName = "";
    [ObservableProperty] private string _firmwareVersion = "—";
    [ObservableProperty] private ControllerType _controllerType = ControllerType.Pro;
    [ObservableProperty] private string _controllerName = "Pro Controller";

    // Title-bar pill
    [ObservableProperty] private string _connectionText = "No dongle";
    [ObservableProperty] private ConnectionKind _connectionKind;

    // Switch
    [ObservableProperty] private string _bluetoothText = "—";
    /// <summary>A word or two for the Switch link, for tight spaces (the Dashboard's status card).</summary>
    [ObservableProperty] private string _switchShortText = "—";
    /// <summary>The board's own state (USB), for the Dashboard's status card.</summary>
    [ObservableProperty] private string _boardText = "Not plugged in";
    [ObservableProperty] private BluetoothState? _bluetoothState;
    [ObservableProperty] private int? _playerNumber;
    [ObservableProperty] private bool _isSwitchConnected;
    /// <summary>Linked to the Switch and the Switch has set the controller up (see <see cref="DeviceStatus.IsSetUp"/>).</summary>
    [ObservableProperty] private bool _isSwitchSetUp;
    [ObservableProperty] private bool _isPairing;
    [ObservableProperty] private bool _isPaired;
    [ObservableProperty] private bool _isReconnectPaused;
    /// <summary>Disconnected from the Switch on request (stays off until Connect).</summary>
    [ObservableProperty] private bool _isLinkOff;
    /// <summary>The board is linked to the Switch, pairing or looking for it, so Disconnect makes sense.</summary>
    [ObservableProperty] private bool _canDisconnect;
    [ObservableProperty] private string _inputModeText = "—";

    // Amiibo on the board
    [ObservableProperty] private bool _amiiboLoaded;
    [ObservableProperty] private bool _amiiboOnReader;
    [ObservableProperty] private bool _gameScanning;
    [ObservableProperty] private bool _wifiOn;

    // Stats
    [ObservableProperty] private string _uptimeText = "—";
    [ObservableProperty] private string _reportsSentText = "—";
    [ObservableProperty] private string _reportsFailedText = "—";
    [ObservableProperty] private string _freeHeapText = "—";

    // Capture
    [ObservableProperty] private CaptureState _captureState;
    [ObservableProperty] private bool _isCapturing;
    [ObservableProperty] private string _captureText = "Capture off";
    [ObservableProperty] private string _hotkeyText = Hotkey.DefaultCaptureToggle.ToString();
    [ObservableProperty] private string _captureModeText = "";

    // Profile
    [ObservableProperty] private string _activeProfileName = "";
    [ObservableProperty] private Guid _activeProfileId;

    // Updates
    [ObservableProperty] private bool _appUpdateReady;
    [ObservableProperty] private string? _appUpdateVersion;
    [ObservableProperty] private bool _firmwareUpdateAvailable;
    [ObservableProperty] private string? _firmwareUpdateVersion;

    /// <summary>Two-way: what the user wants (the engine decides the actual state).</summary>
    public bool CaptureEnabled
    {
        get => _engine.CaptureEnabled;
        set
        {
            if (_engine.CaptureEnabled == value) return;
            _engine.CaptureEnabled = value;
            OnPropertyChanged();
            RefreshCapture();
        }
    }

    [RelayCommand]
    private void ToggleCapture() => CaptureEnabled = !CaptureEnabled;

    private void RefreshDevice()
    {
        var state = _dongle.State;
        var status = _dongle.Status;
        var info = _dongle.Info;

        DongleState = state;
        StateMessage = _dongle.StateMessage;
        IsConnected = state == DongleState.Connected;
        NeedsFirmware = state == DongleState.NeedsFirmware;
        IsBusy = state == DongleState.Busy;
        HasError = state == DongleState.Error;
        ErrorHelp = _dongle.LastError is { } err ? HelpText.ForError(err.Kind) : null;
        Info = info;
        Status = IsConnected ? status : null;
        PortName = _dongle.Device?.PortName ?? "";
        FirmwareVersion = info?.FirmwareVersion ?? "—";
        ControllerType = status?.ControllerType ?? info?.ControllerType ?? ControllerType.Pro;
        ControllerName = HelpText.ControllerName(ControllerType);

        var s = Status;
        BluetoothState = s?.BluetoothState;
        PlayerNumber = s?.BluetoothState == Device.BluetoothState.Connected ? s.PlayerNumber : null;
        IsSwitchConnected = s?.BluetoothState == Device.BluetoothState.Connected;
        IsSwitchSetUp = s?.IsSetUp == true;
        IsPairing = s?.BluetoothState == Device.BluetoothState.Pairing;
        IsPaired = s?.Has(DeviceStatusFlags.Paired) == true;
        IsReconnectPaused = s?.Has(DeviceStatusFlags.ReconnectPaused) == true;
        IsLinkOff = s?.BluetoothState == Device.BluetoothState.Off;
        CanDisconnect = s is not null && s.BluetoothState is Device.BluetoothState.Connected or Device.BluetoothState.Pairing or Device.BluetoothState.Reconnecting;
        BluetoothText = s is null ? (IsConnected ? "Starting…" : "—") : HelpText.BluetoothText(s.BluetoothState, s.Flags, s.PlayerNumber, s.IsSetUp);
        InputModeText = s is null || !IsSwitchConnected ? "—" : HelpText.InputModeText(s.InputMode);
        SwitchShortText = s is null ? "—"
            : IsReconnectPaused ? "Asleep"
            : s.BluetoothState switch
            {
                Device.BluetoothState.Starting => "Starting…",
                Device.BluetoothState.Pairing => "Waiting to pair",
                Device.BluetoothState.Reconnecting => "Looking for it…",
                Device.BluetoothState.Connected when !s.IsSetUp => "Setting up…",
                Device.BluetoothState.Connected => "Connected",
                Device.BluetoothState.Off => "Disconnected",
                _ => s.BluetoothState.ToString(),
            };
        BoardText = state switch
        {
            DongleState.Connected => string.IsNullOrEmpty(PortName) || PortName == "SIMULATED" ? "Connected" : $"Connected on {PortName}",
            DongleState.Connecting => "Connecting…",
            DongleState.NeedsFirmware => "Needs firmware",
            DongleState.Busy => "Installing firmware…",
            DongleState.Error => "Problem — see Device",
            _ => "Not plugged in",
        };
        AmiiboLoaded = s?.Has(DeviceStatusFlags.AmiiboLoaded) == true;
        AmiiboOnReader = s?.Has(DeviceStatusFlags.AmiiboOnReader) == true;
        GameScanning = s?.Has(DeviceStatusFlags.GameScanningForAmiibo) == true;
        WifiOn = s?.Has(DeviceStatusFlags.WifiOn) == true;

        byte lights = s?.PlayerLights ?? 0;
        for (int i = 0; i < 4; i++)
        {
            Leds[i].IsOn = (lights & (1 << i)) != 0;
            Leds[i].IsFlashing = (lights & (0x10 << i)) != 0;
        }

        UptimeText = s is null ? "—" : FormatUptime(s.Uptime);
        ReportsSentText = s is null ? "—" : s.ReportsSent.ToString("N0");
        ReportsFailedText = s is null ? "—" : s.ReportsFailed.ToString("N0");
        FreeHeapText = s is null ? "—" : $"{s.FreeHeap / 1024.0:N1} KB";

        (ConnectionText, ConnectionKind) = state switch
        {
            DongleState.Connecting => ("Connecting…", ConnectionKind.Warning),
            DongleState.NeedsFirmware => ("Needs firmware", ConnectionKind.Warning),
            DongleState.Busy => ("Installing firmware…", ConnectionKind.Warning),
            DongleState.Error => ("Board problem", ConnectionKind.Warning),
            DongleState.Connected when s is null => ("Connected", ConnectionKind.Ok),
            DongleState.Connected when IsReconnectPaused => ("Switch asleep", ConnectionKind.Warning),
            DongleState.Connected => s!.BluetoothState switch
            {
                Device.BluetoothState.Connected when !IsSwitchSetUp => ("Setting up…", ConnectionKind.Pairing),
                Device.BluetoothState.Connected => (PlayerNumber is int p ? $"Connected · Player {p}" : "Connected", ConnectionKind.Ok),
                Device.BluetoothState.Pairing => ("Pairing…", ConnectionKind.Pairing),
                Device.BluetoothState.Reconnecting => ("Looking for Switch…", ConnectionKind.Warning),
                Device.BluetoothState.Off => ("Switch disconnected", ConnectionKind.Off),
                _ => ("Starting…", ConnectionKind.Warning),
            },
            _ => ("No dongle", ConnectionKind.Off),
        };

        RefreshUpdates();
    }

    private void RefreshCapture()
    {
        CaptureState = _engine.CaptureState;
        IsCapturing = CaptureState == CaptureState.Active;
        var cs = _settings.Current.Capture;
        HotkeyText = cs.ToggleHotkey.ToString();
        CaptureModeText = cs.Mode == CaptureMode.Global ? "Captures in every app" : "Captures only while this window is focused";
        CaptureText = CaptureState switch
        {
            CaptureState.Active => "Capturing",
            CaptureState.Suspended => "Capture paused",
            _ => "Capture off",
        };
        OnPropertyChanged(nameof(CaptureEnabled));
    }

    private void RefreshProfile()
    {
        ActiveProfileName = _profiles.Active.Name;
        ActiveProfileId = _profiles.Active.Id;
    }

    private void RefreshUpdates()
    {
        AppUpdateReady = _appUpdates.State == AppUpdateState.ReadyToApply;
        AppUpdateVersion = _appUpdates.Available?.Version;
        FirmwareUpdateAvailable = _firmwareUpdates.UpdateAvailable && !_firmwareUpdates.IsSkipped && IsConnected;
        FirmwareUpdateVersion = _firmwareUpdates.AvailableVersion;
    }

    private static string FormatUptime(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : t.TotalMinutes >= 1 ? $"{t.Minutes} min {t.Seconds} s" : $"{t.Seconds} s";
}
