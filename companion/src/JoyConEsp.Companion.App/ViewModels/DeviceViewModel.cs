using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.App.Services;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Firmware;
using JoyConEsp.Companion.Settings;
using JoyConEsp.Companion.Switch;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.ViewModels;

/// <summary>A controller type the user can pick.</summary>
public sealed record ControllerTypeOption(ControllerType Type, string Name, string Description);

/// <summary>A colour preset for the controller shell.</summary>
public sealed record ColorPreset(string Name, string Body, string Buttons, string LeftGrip, string RightGrip);

/// <summary>A log level the viewer can filter on.</summary>
public sealed record LogLevelOption(string Name, DeviceLogLevel MaxLevel);

/// <summary>One line in the device log viewer.</summary>
public sealed record DeviceLogLine(string Time, string Level, DeviceLogLevel RawLevel, string Text)
{
    public bool IsError => RawLevel == DeviceLogLevel.Error;
    public bool IsWarning => RawLevel == DeviceLogLevel.Warning;
}

/// <summary>
/// Device page: firmware (installed, bundled, online; update, reinstall, from file),
/// controller type, colours, pairing, Wi-Fi, restart, factory reset and the live log.
/// </summary>
public sealed partial class DeviceViewModel : ObservableObject, IPageViewModel
{
    private const int MaxVisibleLogLines = 2000;

    private readonly IDongleManager _dongle;
    private readonly IFirmwareService _firmware;
    private readonly FirmwareUpdateState _updates;
    private readonly DeviceLogBuffer _log;
    private readonly ISettingsStore _settings;
    private readonly IDialogService _dialogs;
    private readonly INotificationService _notify;
    private readonly IAppShell _shell;
    private readonly IUiDispatcher _ui;
    private readonly ILogger<DeviceViewModel> _logger;
    private readonly Queue<DeviceLogEntry> _pendingLog = new();
    private readonly object _pendingLock = new();
    private readonly DispatcherTimer _logTimer;
    private bool _syncingType;
    private bool _syncingWifi;
    private bool _colorsLoaded;
    private bool _visible;

    public DeviceViewModel(AppStatus status, IDongleManager dongle, IFirmwareService firmware, FirmwareUpdateState updates,
        FirmwareInstallService installer, DeviceLogBuffer log, ISettingsStore settings, IDialogService dialogs,
        INotificationService notify, IAppShell shell, IUiDispatcher ui, ControllerLinkService link, ILogger<DeviceViewModel> logger)
    {
        Link = link;
        Status = status;
        Installer = installer;
        _dongle = dongle;
        _firmware = firmware;
        _updates = updates;
        _log = log;
        _settings = settings;
        _dialogs = dialogs;
        _notify = notify;
        _shell = shell;
        _ui = ui;
        _logger = logger;

        ControllerTypes =
        [
            new(ControllerType.Pro, "Pro Controller", "Both sticks and all buttons. Best for most games."),
            new(ControllerType.LeftJoyCon, "Joy-Con (L)", "A single left Joy-Con, held sideways in some games."),
            new(ControllerType.RightJoyCon, "Joy-Con (R)", "A single right Joy-Con. Has the IR/NFC side used by amiibo."),
        ];
        LogLevels =
        [
            new("All messages", DeviceLogLevel.Verbose),
            new("Info and above", DeviceLogLevel.Info),
            new("Warnings and errors", DeviceLogLevel.Warning),
            new("Errors only", DeviceLogLevel.Error),
        ];
        _selectedLogLevel = LogLevels[1];

        ColorPresets =
        [
            new("Classic grey", "#828282", "#0F0F0F", "#828282", "#828282"),
            new("Neon red & blue", "#1E1E1E", "#0F0F0F", "#0AB9E6", "#FF3C28"),
            new("Black", "#323232", "#FFFFFF", "#323232", "#323232"),
            new("White", "#E6E6E6", "#323232", "#E6E6E6", "#E6E6E6"),
            new("Neon green", "#1EDC00", "#0F0F0F", "#1EDC00", "#1EDC00"),
            new("Neon pink", "#FF3278", "#0F0F0F", "#FF3278", "#FF3278"),
            new("Neon yellow", "#E6FF00", "#0F0F0F", "#E6FF00", "#E6FF00"),
            new("Pastel purple", "#B7A6E0", "#28283C", "#B7A6E0", "#B7A6E0"),
        ];

        _logTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _logTimer.Tick += (_, _) => FlushLog();

        _log.EntryAdded += OnLogEntry;
        _log.Cleared += (_, _) => _ui.Post(() => { lock (_pendingLock) _pendingLog.Clear(); LogLines.Clear(); });
        _updates.Changed += (_, _) => _ui.Post(RefreshFirmware);
        _dongle.StateChanged += (_, _) => _ui.Post(OnDongleStateChanged);
        Status.PropertyChanged += (_, e) =>
        {
            // Only when the board's type really changes: the status arrives several times a second, and
            // re-selecting the board's type on each one undid a click on another card before it was asked.
            if (e.PropertyName is nameof(AppStatus.ControllerType) or nameof(AppStatus.IsConnected)) RefreshType();
            if (e.PropertyName is nameof(AppStatus.WifiOn) or nameof(AppStatus.Status)) RefreshWifi();
            if (e.PropertyName is nameof(AppStatus.IsLinkOff) or nameof(AppStatus.CanDisconnect))
            {
                DisconnectCommand.NotifyCanExecuteChanged();
                ConnectCommand.NotifyCanExecuteChanged();
            }
        };
        Installer.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(FirmwareInstallService.IsInstalling)) NotifyCommandsChanged();
        };

        RefreshDevice();
        RefreshFirmware();
        RefreshFromStatus();
    }

    public AppStatus Status { get; }

    public FirmwareInstallService Installer { get; }

    // ---- Board info ----
    [ObservableProperty] private string _boardName = "—";
    [ObservableProperty] private string _bluetoothAddress = "—";
    [ObservableProperty] private string _buildText = "—";
    [ObservableProperty] private string _capabilitiesText = "—";
    [ObservableProperty] private bool _hasDevice;
    [ObservableProperty] private string? _driverUrl;

    // ---- Firmware ----
    [ObservableProperty] private string _bundledVersionText = "—";
    [ObservableProperty] private string _onlineVersionText = "Not checked yet";
    [ObservableProperty] private bool _updateAvailable;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InstallUpdateText))]
    private string? _updateVersion;

    public string InstallUpdateText => $"Install {UpdateVersion}";
    [ObservableProperty] private bool _isCheckingForUpdates;
    [ObservableProperty] private string _firmwareSummary = "";
    [ObservableProperty] private bool _showInstallResult;
    [ObservableProperty] private string? _downloadText;

    public bool DeveloperMode => _settings.Current.DeveloperMode;

    // ---- Controller type ----
    public IReadOnlyList<ControllerTypeOption> ControllerTypes { get; }
    [ObservableProperty] private ControllerTypeOption? _selectedControllerType;

    // ---- Colours ----
    public IReadOnlyList<ColorPreset> ColorPresets { get; }
    [ObservableProperty] private bool _supportsColors;
    [ObservableProperty] private bool _useCustomColors;
    [ObservableProperty] private string _bodyHex = "#323232";
    [ObservableProperty] private string _buttonsHex = "#FFFFFF";
    [ObservableProperty] private string _leftGripHex = "#323232";
    [ObservableProperty] private string _rightGripHex = "#323232";
    [ObservableProperty] private bool _colorsDirty;
    [ObservableProperty] private string? _colorsError;

    // ---- Wi-Fi ----
    [ObservableProperty] private bool _supportsWifi;
    [ObservableProperty] private bool _wifiEnabled;
    [ObservableProperty] private bool _supportsFactoryReset;

    // ---- Log ----
    public ObservableCollection<DeviceLogLine> LogLines { get; } = [];
    public IReadOnlyList<LogLevelOption> LogLevels { get; }
    [ObservableProperty] private LogLevelOption _selectedLogLevel;
    [ObservableProperty] private bool _logPaused;
    [ObservableProperty] private string _logFilterText = "";
    [ObservableProperty] private bool _autoScroll = true;

    /// <summary>Raised after new lines are appended, so the view can scroll to the end.</summary>
    public event EventHandler? LogAppended;

    public bool CanUseBoard => Status.IsConnected && !Installer.IsInstalling;

    public bool CanInstall => _dongle.Device is not null && !Installer.IsInstalling
        && _dongle.State is DongleState.Connected or DongleState.NeedsFirmware or DongleState.Error;

    public void OnNavigatedTo()
    {
        _visible = true;
        _settings.Saved += OnSettingsSaved;
        OnPropertyChanged(nameof(DeveloperMode));
        ReloadLog();
        _logTimer.Start();
        RefreshDevice();
        RefreshFirmware();
        if (Status.IsConnected && !_colorsLoaded) _ = LoadColorsAsync();
    }

    public void OnNavigatedFrom()
    {
        _visible = false;
        _settings.Saved -= OnSettingsSaved;
        _logTimer.Stop();
    }

    private void OnSettingsSaved(object? sender, EventArgs e) => _ui.Post(() => OnPropertyChanged(nameof(DeveloperMode)));

    private void OnDongleStateChanged()
    {
        RefreshDevice();
        RefreshFirmware();
        if (!Status.IsConnected) _colorsLoaded = false;
        else if (_visible && !_colorsLoaded) _ = LoadColorsAsync();
        NotifyCommandsChanged();
    }

    private void NotifyCommandsChanged()
    {
        OnPropertyChanged(nameof(CanUseBoard));
        OnPropertyChanged(nameof(CanInstall));
        InstallUpdateCommand.NotifyCanExecuteChanged();
        ReinstallCommand.NotifyCanExecuteChanged();
        InstallFromFileCommand.NotifyCanExecuteChanged();
        ApplyColorsCommand.NotifyCanExecuteChanged();
        StartPairingCommand.NotifyCanExecuteChanged();
        DisconnectCommand.NotifyCanExecuteChanged();
        ConnectCommand.NotifyCanExecuteChanged();
        RestartCommand.NotifyCanExecuteChanged();
        FactoryResetCommand.NotifyCanExecuteChanged();
    }

    private void RefreshDevice()
    {
        var dev = _dongle.Device;
        var info = _dongle.Info;
        HasDevice = dev is not null;
        BoardName = dev is null ? "No board" : $"{HelpText.BridgeName(dev.Bridge)} on {dev.PortName}";
        DriverUrl = dev is { DriverErrorCode: not null } ? HelpText.DriverUrl(dev.Bridge) : null;
        BluetoothAddress = info?.BluetoothAddress ?? "—";
        BuildText = info is null ? "—" : $"{info.BuildId} · ESP-IDF {info.IdfVersion} · protocol v{info.ProtocolVersion}";
        CapabilitiesText = info is null ? "—" : DescribeCapabilities(info.Capabilities);
        SupportsColors = info?.Capabilities.HasFlag(DeviceCapabilities.CustomColors) == true;
        SupportsWifi = info?.Capabilities.HasFlag(DeviceCapabilities.Wifi) == true;
        SupportsFactoryReset = info?.Capabilities.HasFlag(DeviceCapabilities.FactoryReset) == true;
    }

    private static string DescribeCapabilities(DeviceCapabilities caps)
    {
        var parts = new List<string>();
        if (caps.HasFlag(DeviceCapabilities.Amiibo)) parts.Add("amiibo");
        if (caps.HasFlag(DeviceCapabilities.AmiiboReadBack)) parts.Add("amiibo save sync");
        if (caps.HasFlag(DeviceCapabilities.MotionInput)) parts.Add("motion");
        if (caps.HasFlag(DeviceCapabilities.CustomColors)) parts.Add("custom colours");
        if (caps.HasFlag(DeviceCapabilities.Wifi)) parts.Add("Wi-Fi page");
        if (caps.HasFlag(DeviceCapabilities.FactoryReset)) parts.Add("factory reset");
        return parts.Count == 0 ? "Basic controller" : string.Join(", ", parts);
    }

    private void RefreshFirmware()
    {
        FirmwarePackage? bundled = null;
        try { bundled = _firmware.GetBundledPackage(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not read the bundled firmware"); }
        BundledVersionText = bundled is null ? "Not available (reinstall the app)" : bundled.Version;
        OnlineVersionText = _updates.OnlineRelease is { } r ? r.Version
            : _updates.LastOnlineCheck is { } t ? $"Nothing newer (checked {t:t})"
            : _settings.Current.CheckForUpdates ? "Not checked yet" : "Online checks are off";
        UpdateAvailable = _updates.UpdateAvailable;
        UpdateVersion = _updates.AvailableVersion;

        FirmwareSummary = _dongle.State switch
        {
            DongleState.Connected when UpdateAvailable => $"Version {_updates.InstalledVersion} is installed. Version {UpdateVersion} is available.",
            DongleState.Connected => $"Version {_updates.InstalledVersion} is installed and up to date.",
            DongleState.NeedsFirmware => "This board doesn't have JoyConESP firmware yet, or it's too old for this app.",
            DongleState.Busy => "Installing…",
            DongleState.Error => "The board isn't responding. Reinstalling the firmware often fixes it.",
            DongleState.Connecting => "Connecting…",
            _ => "Plug in your board to see its firmware.",
        };
        NotifyCommandsChanged();
    }

    private void RefreshFromStatus()
    {
        RefreshType();
        RefreshWifi();
    }

    private void RefreshType()
    {
        _syncingType = true;
        try { SelectedControllerType = ControllerTypes.FirstOrDefault(o => o.Type == Status.ControllerType); }
        finally { _syncingType = false; }
    }

    private void RefreshWifi()
    {
        _syncingWifi = true;
        try { WifiEnabled = Status.WifiOn; }
        finally { _syncingWifi = false; }
    }

    // =====================================================================
    // Firmware
    // =====================================================================

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        IsCheckingForUpdates = true;
        try
        {
            var release = await _updates.CheckOnlineAsync().ConfigureAwait(true);
            RefreshFirmware();
            if (_updates.UpdateAvailable)
                _notify.Notify("Firmware update available", $"Version {_updates.AvailableVersion} can be installed.", NotifyKind.Info);
            else if (release is null && _updates.LastOnlineCheck is null)
                _notify.Notify("Couldn't check for updates", "You seem to be offline. The firmware that came with the app still works.", NotifyKind.Warning);
            else
                _notify.Notify("Firmware is up to date", "No newer firmware is available.", NotifyKind.Success);
        }
        finally
        {
            IsCheckingForUpdates = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallUpdateAsync()
    {
        if (_dongle.Device is not { } device) return;
        if (Status.IsSwitchConnected && !await _dialogs.ConfirmAsync("Install firmware update?",
                "The controller disconnects from the Switch for about a minute while the board restarts. Your settings and pairing are kept.",
                "Install", "Not now").ConfigureAwait(true))
            return;

        FirmwarePackage package;
        try
        {
            DownloadText = "Getting the firmware…";
            var progress = new Progress<double>(p => DownloadText = $"Downloading firmware… {p:P0}");
            package = await _updates.GetPackageForUpdateAsync(progress, CancellationToken.None).ConfigureAwait(true);
        }
        catch (FirmwarePackageException ex)
        {
            DownloadText = null;
            await _dialogs.ShowErrorAsync("The update was refused", HelpText.ForReject(ex.Reason), ex.Message).ConfigureAwait(true);
            return;
        }
        catch (Exception ex)
        {
            DownloadText = null;
            await _dialogs.ShowErrorAsync("Couldn't get the update", HelpText.ForException(ex), ex.Message).ConfigureAwait(true);
            return;
        }
        DownloadText = null;
        await RunInstallAsync(device, package).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task ReinstallAsync()
    {
        if (_dongle.Device is not { } device) return;
        var package = _updates.LocalPackage ?? _firmware.GetBundledPackage();
        if (package is null)
        {
            await _dialogs.ShowErrorAsync("No firmware available",
                "The firmware that comes with the app is missing. Check for updates while online, or reinstall the app.").ConfigureAwait(true);
            return;
        }
        if (!await _dialogs.ConfirmAsync("Reinstall firmware?",
                $"Version {package.Version} will be written to the board on {device.PortName}. This takes about a minute. Your Switch pairing is kept unless the board was erased.",
                "Reinstall", "Cancel").ConfigureAwait(true))
            return;
        await RunInstallAsync(device, package).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallFromFileAsync()
    {
        if (_dongle.Device is not { } device) return;
        var files = _dialogs.PickFiles("Choose a firmware package", "JoyConESP firmware (*.jcfw)|*.jcfw", multiple: false);
        if (files.Length == 0) return;

        FirmwarePackage package;
        bool dev = _settings.Current.DeveloperMode;
        try
        {
            package = _firmware.OpenPackage(files[0], allowUntrusted: dev);
        }
        catch (FirmwarePackageException ex)
        {
            string help = HelpText.ForReject(ex.Reason);
            if (ex.Reason == FirmwareRejectReason.UntrustedKey && !dev)
                help += " Developers can allow their own builds by turning on Developer mode in Settings.";
            await _dialogs.ShowErrorAsync("This firmware package can't be used", help, ex.Message).ConfigureAwait(true);
            return;
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("This file couldn't be opened", HelpText.ForException(ex), ex.Message).ConfigureAwait(true);
            return;
        }

        if (!package.IsTrusted)
        {
            if (!await _dialogs.ConfirmAsync("Install unofficial firmware?",
                    $"This package (version {package.Version}) is signed with a key the app doesn't know ({package.KeyId}). Only install firmware you built yourself or got from someone you trust. You can always reinstall the official firmware afterwards.",
                    "Install anyway", "Cancel", destructive: true).ConfigureAwait(true))
                return;
        }
        else if (_updates.InstalledVersion is { } installed && _firmware.IsNewer(installed, package.Version))
        {
            if (!await _dialogs.ConfirmAsync("Install older firmware?",
                    $"The board has version {installed}, which is newer than {package.Version}. Older firmware may not support every feature of this app.",
                    "Install older version", "Cancel").ConfigureAwait(true))
                return;
        }
        else if (!await _dialogs.ConfirmAsync("Install firmware?",
                     $"Version {package.Version} will be written to the board on {device.PortName}. This takes about a minute.",
                     "Install", "Cancel").ConfigureAwait(true))
        {
            return;
        }

        await RunInstallAsync(device, package).ConfigureAwait(true);
    }

    private async Task RunInstallAsync(SerialDeviceCandidate device, FirmwarePackage package)
    {
        ShowInstallResult = false;
        bool ok = await Installer.InstallAsync(device, package).ConfigureAwait(true);
        ShowInstallResult = true;
        _updates.Refresh();
        RefreshFirmware();
        if (ok)
            _notify.Notify("Firmware installed", $"Version {package.Version} is on your board.", NotifyKind.Success, important: true);
        else if (Installer.ErrorText is { } err)
            _notify.Notify(err, Installer.ErrorHelp ?? "", NotifyKind.Warning, important: true);
    }

    [RelayCommand]
    private async Task CancelInstallAsync()
    {
        if (!Installer.IsInstalling) return;
        if (Installer.IsWriting)
        {
            bool stop = await _dialogs.ConfirmAsync("Stop installing?",
                "The board is being written right now. If you stop, it won't have working firmware until you install again. That's safe — it can't be damaged, and you can install any time.",
                "Stop installing", "Keep going", destructive: true).ConfigureAwait(true);
            if (!stop) return;
        }
        Installer.Cancel();
    }

    [RelayCommand]
    private void DismissInstallResult()
    {
        ShowInstallResult = false;
        Installer.Reset();
    }

    [RelayCommand]
    private void CopyInstallError()
    {
        var text = $"{Installer.ErrorText}\r\n{Installer.ErrorHelp}\r\n\r\n{Installer.ErrorDetails}";
        TrySetClipboard(text);
    }

    [RelayCommand]
    private void OpenDriverPage()
    {
        if (DriverUrl is { } url) AppInfo.OpenExternal(url);
    }

    [RelayCommand]
    private void SetUpDongle() => _shell.StartOnboarding();

    // =====================================================================
    // Controller type
    // =====================================================================

    /// <summary>Clicking a card asks to switch straight away (like the Dashboard); cancelling shows the board's type again.</summary>
    partial void OnSelectedControllerTypeChanged(ControllerTypeOption? value)
    {
        if (_syncingType || value is null || value.Type == Status.ControllerType || !CanUseBoard) return;
        _ = ChangeControllerTypeAsync(value.Type);
    }

    private async Task ChangeControllerTypeAsync(ControllerType type)
    {
        if (!await Link.ChangeTypeAsync(type).ConfigureAwait(true)) RefreshType();
    }

    // =====================================================================
    // Colours
    // =====================================================================

    private async Task LoadColorsAsync()
    {
        if (!SupportsColors || _dongle.Connection is not { } conn) return;
        try
        {
            var c = await conn.GetColorsAsync().ConfigureAwait(true);
            ApplyColorsToFields(c);
            _colorsLoaded = true;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Could not read controller colours");
        }
    }

    private void ApplyColorsToFields(ControllerColors c)
    {
        UseCustomColors = c.Custom;
        BodyHex = ColorUtil.ToHex(c.Body);
        ButtonsHex = ColorUtil.ToHex(c.Buttons);
        LeftGripHex = ColorUtil.ToHex(c.LeftGrip);
        RightGripHex = ColorUtil.ToHex(c.RightGrip);
        ColorsDirty = false;
        ColorsError = null;
    }

    partial void OnUseCustomColorsChanged(bool value) => MarkColorsDirty();
    partial void OnBodyHexChanged(string value) => MarkColorsDirty();
    partial void OnButtonsHexChanged(string value) => MarkColorsDirty();
    partial void OnLeftGripHexChanged(string value) => MarkColorsDirty();
    partial void OnRightGripHexChanged(string value) => MarkColorsDirty();

    private void MarkColorsDirty()
    {
        ColorsDirty = true;
        ColorsError = null;
        ApplyColorsCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void UsePreset(ColorPreset? preset)
    {
        if (preset is null) return;
        BodyHex = preset.Body;
        ButtonsHex = preset.Buttons;
        LeftGripHex = preset.LeftGrip;
        RightGripHex = preset.RightGrip;
        UseCustomColors = true;
    }

    private bool CanApplyColors() => CanUseBoard && SupportsColors && ColorsDirty;

    [RelayCommand(CanExecute = nameof(CanApplyColors))]
    private async Task ApplyColorsAsync()
    {
        if (_dongle.Connection is not { } conn) return;
        if (!ColorUtil.TryParseHex(BodyHex, out uint body) || !ColorUtil.TryParseHex(ButtonsHex, out uint buttons)
            || !ColorUtil.TryParseHex(LeftGripHex, out uint left) || !ColorUtil.TryParseHex(RightGripHex, out uint right))
        {
            ColorsError = "Each colour must be a hex value like #FF3C28.";
            return;
        }
        try
        {
            await conn.SetColorsAsync(new ControllerColors(UseCustomColors, body, buttons, left, right)).ConfigureAwait(true);
            ColorsDirty = false;
            ApplyColorsCommand.NotifyCanExecuteChanged();
            _notify.Notify("Colours saved", "The Switch shows the new colours the next time the controller connects.", NotifyKind.Success);
        }
        catch (Exception ex)
        {
            await ShowFailureAsync("Couldn't save the colours", ex).ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private void ResetColors()
    {
        ApplyColorsToFields(ControllerColors.Default);
        ColorsDirty = true;
        ApplyColorsCommand.NotifyCanExecuteChanged();
    }

    // =====================================================================
    // Switch, Wi-Fi, restart, reset
    // =====================================================================

    /// <summary>Connect, disconnect and controller type changes (shared with the Dashboard and the tray).</summary>
    public ControllerLinkService Link { get; }

    private bool CanDisconnect() => CanUseBoard && Status.CanDisconnect;

    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    private Task DisconnectAsync() => Link.DisconnectAsync();

    private bool CanConnect() => CanUseBoard && Status.IsLinkOff;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private Task ConnectAsync() => Link.ConnectAsync();

    [RelayCommand(CanExecute = nameof(CanUseBoard))]
    private async Task StartPairingAsync()
    {
        if (_dongle.Connection is not { } conn) return;
        try
        {
            await conn.StartPairingAsync().ConfigureAwait(true);
            _notify.Notify("Pairing", "On the Switch, open Controllers › Change Grip/Order and keep that screen open.", NotifyKind.Info);
        }
        catch (Exception ex)
        {
            await ShowFailureAsync("Couldn't start pairing", ex).ConfigureAwait(true);
        }
    }

    partial void OnWifiEnabledChanged(bool value)
    {
        if (_syncingWifi) return;
        _ = SetWifiAsync(value);
    }

    private async Task SetWifiAsync(bool enabled)
    {
        if (_dongle.Connection is not { } conn) return;
        try
        {
            await conn.SetWifiEnabledAsync(enabled).ConfigureAwait(true);
            _notify.Notify(enabled ? "Wi-Fi page on" : "Wi-Fi page off",
                enabled ? "The board's own Wi-Fi setup page is available. It shares the radio with Bluetooth, so turn it off while playing." : "Bluetooth now has the radio to itself.",
                NotifyKind.Info);
        }
        catch (Exception ex)
        {
            await ShowFailureAsync("Couldn't change Wi-Fi", ex).ConfigureAwait(true);
            _syncingWifi = true;
            try { WifiEnabled = Status.WifiOn; }
            finally { _syncingWifi = false; }
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseBoard))]
    private async Task RestartAsync()
    {
        if (_dongle.Connection is not { } conn) return;
        try
        {
            await conn.RebootAsync().ConfigureAwait(true);
            _notify.Notify("Restarting the board", "It reconnects by itself in a few seconds.", NotifyKind.Info);
        }
        catch (Exception ex)
        {
            await ShowFailureAsync("Couldn't restart the board", ex).ConfigureAwait(true);
        }
    }

    private bool CanFactoryReset() => CanUseBoard && SupportsFactoryReset;

    [RelayCommand(CanExecute = nameof(CanFactoryReset))]
    private async Task FactoryResetAsync()
    {
        if (_dongle.Connection is not { } conn) return;
        bool ok = await _dialogs.ConfirmAsync("Reset the board?",
            "This forgets the Switch pairing, the controller type, colours, Wi-Fi settings and the amiibo stored on the board. The firmware stays installed. Your profiles and amiibo library on this PC aren't touched.",
            "Reset board", "Cancel", destructive: true).ConfigureAwait(true);
        if (!ok) return;
        try
        {
            await conn.FactoryResetAsync().ConfigureAwait(true);
            _notify.Notify("Board reset", "It restarts with default settings. Pair it again from Change Grip/Order on the Switch.", NotifyKind.Success);
        }
        catch (Exception ex)
        {
            await ShowFailureAsync("Couldn't reset the board", ex).ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private void CopyBoardInfo()
    {
        var info = _dongle.Info;
        var sb = new StringBuilder();
        sb.AppendLine($"Board: {BoardName}");
        sb.AppendLine($"State: {_dongle.State} — {_dongle.StateMessage}");
        if (info is not null)
        {
            sb.AppendLine($"Firmware: {info.FirmwareVersion} ({info.BuildId}), ESP-IDF {info.IdfVersion}, protocol {info.ProtocolVersion}");
            sb.AppendLine($"Bluetooth address: {info.BluetoothAddress}");
            sb.AppendLine($"Controller: {info.ControllerType}");
            sb.AppendLine($"Capabilities: {info.Capabilities}");
        }
        sb.AppendLine($"App: {AppInfo.Version}");
        TrySetClipboard(sb.ToString());
        _notify.Notify("Copied", "Board details are on the clipboard.", NotifyKind.Success);
    }

    private async Task ShowFailureAsync(string title, Exception ex)
    {
        _logger.LogWarning(ex, "{Title}", title);
        string details = ex is DeviceException de ? $"{de.Kind}: {de.Message}" : ex.Message;
        await _dialogs.ShowErrorAsync(title, HelpText.ForException(ex), details).ConfigureAwait(true);
    }

    // =====================================================================
    // Log viewer
    // =====================================================================

    private void OnLogEntry(object? sender, DeviceLogEntry e)
    {
        if (!_visible || LogPaused) return;
        lock (_pendingLock)
        {
            _pendingLog.Enqueue(e);
            while (_pendingLog.Count > MaxVisibleLogLines) _pendingLog.Dequeue();
        }
    }

    private void FlushLog()
    {
        List<DeviceLogEntry> batch;
        lock (_pendingLock)
        {
            if (_pendingLog.Count == 0) return;
            batch = [.. _pendingLog];
            _pendingLog.Clear();
        }
        bool added = false;
        foreach (var e in batch)
        {
            if (!Matches(e)) continue;
            LogLines.Add(ToLine(e));
            added = true;
        }
        while (LogLines.Count > MaxVisibleLogLines) LogLines.RemoveAt(0);
        if (added) LogAppended?.Invoke(this, EventArgs.Empty);
    }

    private bool Matches(DeviceLogEntry e)
    {
        var level = e.Level == DeviceLogLevel.Raw ? DeviceLogLevel.Info : e.Level;
        if (level > SelectedLogLevel.MaxLevel) return false;
        return string.IsNullOrWhiteSpace(LogFilterText) || e.Text.Contains(LogFilterText.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static DeviceLogLine ToLine(DeviceLogEntry e) =>
        new(e.Timestamp.ToLocalTime().ToString("HH:mm:ss.fff"), DeviceLogBuffer.LevelLetter(e.Level), e.Level, e.Text);

    private void ReloadLog()
    {
        lock (_pendingLock) _pendingLog.Clear();
        LogLines.Clear();
        foreach (var e in _log.Snapshot().Where(Matches).TakeLast(MaxVisibleLogLines)) LogLines.Add(ToLine(e));
        LogAppended?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSelectedLogLevelChanged(LogLevelOption value) => ReloadLog();

    partial void OnLogFilterTextChanged(string value) => ReloadLog();

    partial void OnLogPausedChanged(bool value)
    {
        if (!value) ReloadLog();
    }

    [RelayCommand]
    private void CopyLog()
    {
        var text = string.Join(Environment.NewLine, LogLines.Select(l => $"{l.Time} {l.Level} {l.Text}"));
        if (TrySetClipboard(text)) _notify.Notify("Copied", $"{LogLines.Count} log lines are on the clipboard.", NotifyKind.Success);
    }

    [RelayCommand]
    private async Task SaveLogAsync()
    {
        var path = _dialogs.PickSaveFile("Save board log", "Text files (*.txt)|*.txt", $"joyconesp-board-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        if (path is null) return;
        try
        {
            var lines = _log.Snapshot().Select(DeviceLogBuffer.Format);
            await File.WriteAllLinesAsync(path, lines).ConfigureAwait(true);
            _notify.Notify("Log saved", Path.GetFileName(path), NotifyKind.Success, onClick: () => AppInfo.RevealInExplorer(path));
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("Couldn't save the log", HelpText.ForException(ex), ex.Message).ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private void ClearLog() => _log.Clear();

    private bool TrySetClipboard(string text)
    {
        try
        {
            Clipboard.SetText(text);
            return true;
        }
        catch (Exception ex)
        {
            // The clipboard can be locked by another app for a moment.
            _logger.LogInformation(ex, "Clipboard unavailable");
            _notify.Notify("Couldn't copy", "Another app is using the clipboard. Try again.", NotifyKind.Warning);
            return false;
        }
    }
}
