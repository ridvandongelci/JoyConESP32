using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.App.Services;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Firmware;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Settings;
using JoyConEsp.Companion.Switch;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.ViewModels.Onboarding;

public enum CheckKind
{
    None,
    Ready,
    UpdateOffered,
    InstallRequired,
    Blocked,
    Retry,
}

public enum PairState
{
    Idle,
    Waiting,
    Reconnecting,
    Connected,
    NotConnected,
}

/// <summary>
/// The setup wizard: welcome → connect board → check → install firmware →
/// controller type → pair with the Switch → choose controls → done.
/// Created fresh each time setup runs.
/// </summary>
public sealed partial class OnboardingViewModel : ObservableObject, IDisposable
{
    private readonly IDeviceDiscovery _discovery;
    private readonly IDongleManager _dongle;
    private readonly IFirmwareService _firmware;
    private readonly ProfileManager _profiles;
    private readonly IInputEngine _engine;
    private readonly ISettingsStore _settings;
    private readonly StartupRegistration _startup;
    private readonly IAppShell _shell;
    private readonly IDialogService _dialogs;
    private readonly LiveInputMonitor _live;
    private readonly IUiDispatcher _ui;
    private readonly ILogger<OnboardingViewModel> _log;
    private CancellationTokenSource? _probeCts;
    private IDisposable? _liveSubscription;
    private bool _disposed;

    public OnboardingViewModel(IDeviceDiscovery discovery, IDongleManager dongle, IFirmwareService firmware, FirmwareInstallService installer,
        ProfileManager profiles, IInputEngine engine, ISettingsStore settings, StartupRegistration startup, IAppShell shell,
        IDialogService dialogs, LiveInputMonitor live, AppStatus status, IUiDispatcher ui, ILogger<OnboardingViewModel> log)
    {
        _discovery = discovery;
        _dongle = dongle;
        _firmware = firmware;
        Installer = installer;
        _profiles = profiles;
        _engine = engine;
        _settings = settings;
        _startup = startup;
        _shell = shell;
        _dialogs = dialogs;
        _live = live;
        Status = status;
        _ui = ui;
        _log = log;

        Steps =
        [
            new(OnboardingStep.Welcome, "Welcome"),
            new(OnboardingStep.Connect, "Connect board"),
            new(OnboardingStep.Check, "Check board"),
            new(OnboardingStep.Install, "Install firmware"),
            new(OnboardingStep.ControllerType, "Controller type"),
            new(OnboardingStep.Pair, "Pair with Switch"),
            new(OnboardingStep.Controls, "Choose controls"),
            new(OnboardingStep.Done, "Done"),
        ];

        CanCloseSetup = settings.Current.OnboardingCompleted;
        StartWithWindows = settings.Current.StartWithWindows;
        MinimizeToTray = settings.Current.MinimizeToTray;
        CaptureGlobal = settings.Current.Capture.Mode == CaptureMode.Global;
        HotkeyText = settings.Current.Capture.ToggleHotkey.ToString();

        _discovery.DevicesChanged += OnDevicesChanged;
        Status.PropertyChanged += OnStatusPropertyChanged;
        Installer.PropertyChanged += OnInstallerPropertyChanged;
        _live.Updated += OnLiveUpdated;
    }

    public ObservableCollection<StepIndicator> Steps { get; }
    public AppStatus Status { get; }
    public FirmwareInstallService Installer { get; }

    [ObservableProperty] private OnboardingStep _step;
    [ObservableProperty] private bool _canCloseSetup;
    [ObservableProperty] private string? _welcomeMessage;

    // ---- Connect ------------------------------------------------------------------
    public ObservableCollection<DeviceItem> Devices { get; } = [];
    [ObservableProperty] private DeviceItem? _selectedDevice;
    [ObservableProperty] private bool _hasDevices;

    // ---- Check ----------------------------------------------------------------------
    [ObservableProperty] private bool _isProbing;
    [ObservableProperty] private CheckKind _checkKind;
    [ObservableProperty] private string _checkTitle = "";
    [ObservableProperty] private string _checkMessage = "";
    [ObservableProperty] private bool _showBootHelp;
    [ObservableProperty] private string? _checkDetail;

    // ---- Install --------------------------------------------------------------------
    [ObservableProperty] private FirmwarePackage? _package;
    [ObservableProperty] private string _packageVersion = "—";
    [ObservableProperty] private string _releaseNotes = "";
    [ObservableProperty] private bool _packageTrusted = true;
    [ObservableProperty] private string _signatureText = "";
    [ObservableProperty] private bool _isCheckingOnline;
    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private double _downloadProgress;
    [ObservableProperty] private string? _onlineMessage;
    [ObservableProperty] private bool _showInstallBootHelp;

    // ---- Controller type ----------------------------------------------------------
    [ObservableProperty] private ControllerType _selectedType = ControllerType.Pro;
    [ObservableProperty] private bool _isRestarting;
    [ObservableProperty] private string? _typeMessage;

    // ---- Pair -------------------------------------------------------------------------
    [ObservableProperty] private PairState _pairState;
    [ObservableProperty] private string _pairTitle = "";
    [ObservableProperty] private string _pairMessage = "";

    // ---- Controls ---------------------------------------------------------------------
    public ObservableCollection<ProfileCard> ProfileCards { get; } = [];
    [ObservableProperty] private ProfileCard? _selectedProfile;
    [ObservableProperty] private string _hotkeyText = "";
    [ObservableProperty] private bool _captureGlobal;
    [ObservableProperty] private string _pressedText = "Nothing pressed";
    [ObservableProperty] private double _testLeftX;
    [ObservableProperty] private double _testLeftY;
    [ObservableProperty] private double _testRightX;
    [ObservableProperty] private double _testRightY;

    // ---- Done -------------------------------------------------------------------------
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private bool _minimizeToTray;
    [ObservableProperty] private string _summaryBoard = "";
    [ObservableProperty] private string _summaryFirmware = "";
    [ObservableProperty] private string _summaryController = "";
    [ObservableProperty] private string _summarySwitch = "";
    [ObservableProperty] private string _summaryProfile = "";

    public bool IsBusy => IsProbing || Installer.IsInstalling || IsRestarting || IsDownloading;

    public string NextText => Step switch
    {
        OnboardingStep.Welcome => "Get started",
        OnboardingStep.Check when CheckKind == CheckKind.UpdateOffered => "Update (recommended)",
        OnboardingStep.Check when CheckKind == CheckKind.InstallRequired => "Continue",
        OnboardingStep.Install when !Installer.Succeeded => "Install firmware",
        OnboardingStep.ControllerType when _dongle.Info is { } i && i.ControllerType != SelectedType => "Apply and continue",
        OnboardingStep.Done => "Finish",
        _ => "Next",
    };

    public bool ShowSkipInstall => Step == OnboardingStep.Check && CheckKind == CheckKind.UpdateOffered && !IsProbing;

    public bool ShowNext => Step != OnboardingStep.Welcome &&
                            !(Step == OnboardingStep.Check && CheckKind is CheckKind.Blocked or CheckKind.Retry or CheckKind.None) &&
                            !(Step == OnboardingStep.Install && Installer.ErrorText is not null && !Installer.IsInstalling);

    public void Start() => GoTo(OnboardingStep.Welcome);

    // =================================================================================
    // Navigation
    // =================================================================================

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private async Task NextAsync()
    {
        switch (Step)
        {
            case OnboardingStep.Welcome:
                GoTo(OnboardingStep.Connect);
                break;
            case OnboardingStep.Connect:
                GoTo(OnboardingStep.Check);
                break;
            case OnboardingStep.Check:
                GoTo(CheckKind == CheckKind.Ready ? OnboardingStep.ControllerType : OnboardingStep.Install);
                break;
            case OnboardingStep.Install:
                if (Installer.Succeeded) GoTo(OnboardingStep.ControllerType);
                else await InstallAsync().ConfigureAwait(true);
                break;
            case OnboardingStep.ControllerType:
                if (await ApplyControllerTypeAsync().ConfigureAwait(true)) GoTo(OnboardingStep.Pair);
                break;
            case OnboardingStep.Pair:
                GoTo(OnboardingStep.Controls);
                break;
            case OnboardingStep.Controls:
                GoTo(OnboardingStep.Done);
                break;
            case OnboardingStep.Done:
                await FinishAsync().ConfigureAwait(true);
                break;
        }
    }

    private bool CanGoNext() => !IsBusy && Step switch
    {
        OnboardingStep.Connect => SelectedDevice is { HasDriverProblem: false },
        OnboardingStep.Check => CheckKind is CheckKind.Ready or CheckKind.UpdateOffered or CheckKind.InstallRequired,
        OnboardingStep.Install => Package is not null || Installer.Succeeded,
        OnboardingStep.ControllerType => _dongle.State == DongleState.Connected,
        _ => true,
    };

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void Back()
    {
        var target = Step switch
        {
            OnboardingStep.Connect => OnboardingStep.Welcome,
            OnboardingStep.Check => OnboardingStep.Connect,
            OnboardingStep.Install => OnboardingStep.Check,
            OnboardingStep.ControllerType => OnboardingStep.Connect,
            OnboardingStep.Pair => OnboardingStep.ControllerType,
            OnboardingStep.Controls => OnboardingStep.Pair,
            OnboardingStep.Done => OnboardingStep.Controls,
            _ => Step,
        };
        GoTo(target);
    }

    private bool CanGoBack() => !IsBusy && Step != OnboardingStep.Welcome;

    [RelayCommand]
    private void SkipInstall() => GoTo(OnboardingStep.ControllerType);

    [RelayCommand]
    private void SkipPairing() => GoTo(OnboardingStep.Controls);

    [RelayCommand]
    private void ChooseAnotherBoard() => GoTo(OnboardingStep.Connect);

    [RelayCommand]
    private void CloseSetup()
    {
        if (IsBusy) return;
        _shell.FinishOnboarding();
    }

    [RelayCommand]
    private static void OpenUrl(string? url)
    {
        if (!string.IsNullOrWhiteSpace(url)) AppInfo.OpenExternal(url);
    }

    [RelayCommand]
    private void TryDemo()
    {
        if (_discovery is JoyConEsp.Companion.Core.Discovery.DeviceDiscovery real && !real.IncludeSimulatedDevice)
        {
            real.IncludeSimulatedDevice = true; // demo mode on request; real boards are still listed
        }

        var sim = SafeDevices().FirstOrDefault(d => d.PortName == "SIMULATED");
        if (sim is null)
        {
            WelcomeMessage = "Demo mode isn't available in this build. Start the app with --demo to try it without hardware.";
            return;
        }
        RefreshDevices();
        SelectedDevice = Devices.FirstOrDefault(d => d.IsSimulated) ?? new DeviceItem(sim, false);
        GoTo(OnboardingStep.Check);
    }

    private void GoTo(OnboardingStep step)
    {
        if (_disposed) return;
        var previous = Step;
        Step = step;
        foreach (var s in Steps)
            s.State = s.Step < step ? StepState.Done : s.Step == step ? StepState.Current : StepState.Upcoming;

        if (previous == OnboardingStep.Controls && step != OnboardingStep.Controls)
        {
            _liveSubscription?.Dispose();
            _liveSubscription = null;
        }

        switch (step)
        {
            case OnboardingStep.Connect:
                EnterConnect();
                break;
            case OnboardingStep.Check:
                _ = ProbeAsync();
                break;
            case OnboardingStep.Install:
                EnterInstall();
                break;
            case OnboardingStep.ControllerType:
                SelectedType = _dongle.Info?.ControllerType ?? ControllerType.Pro;
                TypeMessage = _dongle.State == DongleState.Connected ? null : "Waiting for the board to connect…";
                break;
            case OnboardingStep.Pair:
                _ = EnterPairAsync();
                break;
            case OnboardingStep.Controls:
                EnterControls();
                break;
            case OnboardingStep.Done:
                EnterDone();
                break;
        }
        RefreshCommands();
    }

    private void RefreshCommands()
    {
        NextCommand.NotifyCanExecuteChanged();
        BackCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(NextText));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(ShowSkipInstall));
        OnPropertyChanged(nameof(ShowNext));
    }

    partial void OnCheckKindChanged(CheckKind value) => RefreshCommands();
    partial void OnIsProbingChanged(bool value) => RefreshCommands();
    partial void OnIsRestartingChanged(bool value) => RefreshCommands();
    partial void OnIsDownloadingChanged(bool value) => RefreshCommands();
    partial void OnPackageChanged(FirmwarePackage? value) => RefreshCommands();
    partial void OnSelectedDeviceChanged(DeviceItem? value) => RefreshCommands();
    partial void OnSelectedTypeChanged(ControllerType value) => OnPropertyChanged(nameof(NextText));

    // =================================================================================
    // Step 2: connect
    // =================================================================================

    private void EnterConnect()
    {
        try
        {
            _discovery.StartWatching();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not watch for USB changes");
        }
        RefreshDevices();
    }

    private IReadOnlyList<SerialDeviceCandidate> SafeDevices()
    {
        try
        {
            return _discovery.GetDevices();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Listing serial ports failed");
            return [];
        }
    }

    [RelayCommand]
    private void RefreshDevices()
    {
        var list = SafeDevices();
        string? keep = SelectedDevice?.Port;
        string? remembered = _settings.Current.LastPortName;
        Devices.Clear();
        foreach (var d in list.OrderBy(d => d.PortName == "SIMULATED").ThenByDescending(d => d.IsLikelyEsp32).ThenBy(d => d.PortName, StringComparer.OrdinalIgnoreCase))
            Devices.Add(new DeviceItem(d, d.PortName == remembered));
        HasDevices = Devices.Count > 0;

        var realLikely = Devices.Where(d => d.IsLikelyEsp32 && !d.IsSimulated).ToList();
        SelectedDevice = Devices.FirstOrDefault(d => d.Port == keep)
                         ?? Devices.FirstOrDefault(d => d.IsRemembered)
                         ?? (realLikely.Count == 1 ? realLikely[0] : null);
    }

    private void OnDevicesChanged(object? sender, EventArgs e) => _ui.Post(() =>
    {
        if (Step == OnboardingStep.Connect) RefreshDevices();
    });

    // =================================================================================
    // Step 3: check
    // =================================================================================

    [RelayCommand]
    private Task RetryProbe() => ProbeAsync();

    private async Task ProbeAsync()
    {
        if (SelectedDevice is null)
        {
            GoTo(OnboardingStep.Connect);
            return;
        }
        _probeCts?.Cancel();
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _probeCts = cts;
        var device = SelectedDevice.Candidate;

        IsProbing = true;
        CheckKind = CheckKind.None;
        ShowBootHelp = false;
        CheckDetail = null;
        CheckTitle = "Checking your board…";
        CheckMessage = "This takes a few seconds. The board may restart.";

        try
        {
            // The manager may hold the port: release it while probing.
            if (_dongle.Device?.PortName == device.PortName && _dongle.State is DongleState.Connected or DongleState.Connecting or DongleState.NeedsFirmware)
                await _dongle.DisconnectAsync().ConfigureAwait(true);

            var probe = await _discovery.ProbeAsync(device, allowBootloader: true, cts.Token).ConfigureAwait(true);
            _log.LogInformation("Probe {Port}: {Outcome} — {Message}", device.PortName, probe.Outcome, probe.Message);
            await ShowProbeResultAsync(probe).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            if (_disposed) return;
            CheckKind = CheckKind.Retry;
            CheckTitle = "The check took too long";
            CheckMessage = "Unplug the board, plug it back in, then try again.";
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Probe failed");
            CheckKind = CheckKind.Retry;
            CheckTitle = "The board couldn't be checked";
            CheckMessage = HelpText.ForException(ex);
        }
        finally
        {
            IsProbing = false;
        }
    }

    private async Task ShowProbeResultAsync(DeviceProbeResult r)
    {
        var best = SafeBestPackage();
        switch (r.Outcome)
        {
            case ProbeOutcome.JoyConEsp:
            {
                string installed = r.Info?.FirmwareVersion ?? "?";
                if (r.Info is not null) _dongle.PreferredDongleAddress = r.Info.BluetoothAddress;
                bool connected = false;
                try
                {
                    connected = await _dongle.ConnectAsync(r.Device).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Connecting after the probe failed");
                }

                if (best is not null && _firmware.IsNewer(best.Version, installed))
                {
                    CheckKind = CheckKind.UpdateOffered;
                    CheckTitle = "A firmware update is available";
                    CheckMessage = $"Your board has JoyConESP firmware {installed}. Version {best.Version} is recommended: it has the latest fixes and features.";
                }
                else
                {
                    CheckKind = CheckKind.Ready;
                    CheckTitle = "Your board is ready";
                    CheckMessage = $"It already has the latest JoyConESP firmware ({installed}). No installation needed.";
                }
                if (!connected) CheckDetail = "The app will connect to the board in a moment.";
                break;
            }
            case ProbeOutcome.LegacyJoyConEsp:
                CheckKind = CheckKind.InstallRequired;
                CheckTitle = "This board needs a firmware update";
                CheckMessage = "It runs an older JoyConESP firmware from before the companion app existed. Update it to continue — your pairing with the Switch may need to be done again.";
                break;
            case ProbeOutcome.CompatibleEsp32:
                CheckKind = CheckKind.InstallRequired;
                CheckTitle = "Ready to install";
                CheckMessage = $"Found {(r.Chip is null ? "an ESP32" : r.Chip.Description)} with Bluetooth Classic. The JoyConESP firmware will be installed; anything else on the board will be replaced.";
                break;
            case ProbeOutcome.IncompatibleChip:
                CheckKind = CheckKind.Blocked;
                CheckTitle = "This board can't work with a Switch";
                CheckMessage = $"It has {(r.Chip is null ? "a chip" : "an " + HelpText.ChipName(r.Chip.Family))} without Bluetooth Classic. The Switch needs Bluetooth Classic, which only the original ESP32 has (ESP32-WROOM-32, ESP32-WROVER, ESP32-DevKitC and similar boards). ESP32-S2, S3, C3, C6 and H2 boards won't work.";
                break;
            case ProbeOutcome.NoResponse:
                CheckKind = CheckKind.Retry;
                ShowBootHelp = true;
                CheckTitle = "The board didn't answer";
                CheckMessage = "Some boards can't switch into install mode by themselves. Put it into install mode by hand, then click Retry:";
                break;
            default:
                CheckKind = CheckKind.Retry;
                CheckTitle = "The board's port couldn't be opened";
                CheckMessage = r.Error is { } e ? HelpText.ForError(e.Kind) : r.Message;
                break;
        }
        RefreshCommands();
    }

    private FirmwarePackage? SafeBestPackage()
    {
        try
        {
            return _firmware.GetBestLocalPackage();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Reading local firmware failed");
            return null;
        }
    }

    // =================================================================================
    // Step 4: install
    // =================================================================================

    private void EnterInstall()
    {
        if (!Installer.IsInstalling) Installer.Reset();
        ShowInstallBootHelp = false;
        OnlineMessage = null;
        SetPackage(SafeBestPackage());
        if (Package is null)
            OnlineMessage = "No firmware came with this copy of the app. Click “Check online” to download it.";
    }

    private void SetPackage(FirmwarePackage? p)
    {
        Package = p;
        PackageVersion = p?.Version ?? "—";
        ReleaseNotes = string.IsNullOrWhiteSpace(p?.ReleaseNotes) ? "No release notes." : p!.ReleaseNotes.Trim();
        PackageTrusted = p?.IsTrusted ?? true;
        SignatureText = p is null ? "" : p.IsTrusted
            ? "Signed by the JoyConESP project — verified"
            : $"Developer build — signed by an unknown key ({p.KeyId}). Only install it if you built it yourself.";
    }

    [RelayCommand]
    private async Task CheckOnlineAsync()
    {
        IsCheckingOnline = true;
        OnlineMessage = "Checking for newer firmware…";
        try
        {
            var release = await _firmware.CheckForUpdateAsync(_settings.Current.UpdateChannel, CancellationToken.None).ConfigureAwait(true);
            if (release is null)
            {
                OnlineMessage = "Couldn't reach the update server, or nothing newer is published. The firmware that came with the app works fine offline.";
                return;
            }
            if (Package is not null && !_firmware.IsNewer(release.Version, Package.Version))
            {
                OnlineMessage = $"You already have the newest firmware ({Package.Version}).";
                return;
            }

            IsDownloading = true;
            DownloadProgress = 0;
            OnlineMessage = $"Downloading firmware {release.Version}…";
            var progress = new Progress<double>(p => DownloadProgress = p);
            var pkg = await _firmware.DownloadAsync(release, progress, CancellationToken.None).ConfigureAwait(true);
            SetPackage(pkg);
            OnlineMessage = $"Downloaded and verified firmware {pkg.Version}.";
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Online firmware check failed");
            OnlineMessage = HelpText.ForException(ex);
        }
        finally
        {
            IsDownloading = false;
            IsCheckingOnline = false;
        }
    }

    [RelayCommand]
    private Task RetryInstall() => InstallAsync();

    private async Task InstallAsync()
    {
        if (Package is null || SelectedDevice is null || Installer.IsInstalling) return;
        ShowInstallBootHelp = false;
        RefreshCommands();
        bool ok = await Installer.InstallAsync(SelectedDevice.Candidate, Package).ConfigureAwait(true);
        RefreshCommands();
        if (!ok)
        {
            ShowInstallBootHelp = Installer.ErrorKind == DeviceErrorKind.BootloaderNoSync;
            return;
        }

        // The firmware service waits for the new firmware; make sure the manager is connected to it.
        await EnsureConnectedAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(true);
        if (_dongle.Info is { } info) _dongle.PreferredDongleAddress = info.BluetoothAddress;
        RefreshCommands();
        await Task.Delay(1200).ConfigureAwait(true);
        if (Step == OnboardingStep.Install && !_disposed) GoTo(OnboardingStep.ControllerType);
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

    private void OnInstallerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FirmwareInstallService.IsInstalling) or nameof(FirmwareInstallService.Succeeded) or nameof(FirmwareInstallService.ErrorText))
            _ui.Post(RefreshCommands);
    }

    private async Task<bool> EnsureConnectedAsync(TimeSpan timeout, Func<bool>? extra = null)
    {
        var started = DateTime.UtcNow;
        bool triedConnect = false;
        while (DateTime.UtcNow - started < timeout && !_disposed)
        {
            if (_dongle.State == DongleState.Connected && (extra?.Invoke() ?? true)) return true;
            if (!triedConnect && _dongle.State is DongleState.NoDevice or DongleState.Error && SelectedDevice is not null &&
                DateTime.UtcNow - started > TimeSpan.FromSeconds(4))
            {
                triedConnect = true;
                try
                {
                    await _dongle.ConnectAsync(SelectedDevice.Candidate).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    _log.LogDebug(ex, "Reconnect attempt failed");
                }
            }
            await Task.Delay(250).ConfigureAwait(true);
        }
        return _dongle.State == DongleState.Connected && (extra?.Invoke() ?? true);
    }

    // =================================================================================
    // Step 5: controller type
    // =================================================================================

    private async Task<bool> ApplyControllerTypeAsync()
    {
        var conn = _dongle.Connection;
        if (conn is null)
        {
            TypeMessage = "The board isn't connected. Check the cable; the app reconnects by itself.";
            return false;
        }
        if (conn.Info.ControllerType == SelectedType) return true;

        IsRestarting = true;
        TypeMessage = "Restarting the board as " + HelpText.ControllerName(SelectedType) + "…";
        try
        {
            var target = SelectedType;
            await conn.SetControllerTypeAsync(target).ConfigureAwait(true);
            await Task.Delay(500).ConfigureAwait(true);
            bool ok = await EnsureConnectedAsync(TimeSpan.FromSeconds(20), () => _dongle.Info?.ControllerType == target).ConfigureAwait(true);
            if (!ok)
            {
                TypeMessage = "The board didn't come back yet. Wait a moment, then click Apply again.";
                return false;
            }
            TypeMessage = null;
            return true;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Changing the controller type failed");
            TypeMessage = HelpText.ForException(ex);
            return false;
        }
        finally
        {
            IsRestarting = false;
        }
    }

    // =================================================================================
    // Step 6: pair
    // =================================================================================

    private async Task EnterPairAsync()
    {
        UpdatePairState();
        // Already connected, or paired and reconnecting: don't forget the Switch by re-pairing.
        if (PairState is PairState.Connected or PairState.Reconnecting or PairState.NotConnected) return;
        if (Status.IsPairing) return;
        await StartPairingAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task StartPairingAsync()
    {
        var conn = _dongle.Connection;
        if (conn is null)
        {
            PairState = PairState.NotConnected;
            PairTitle = "The board isn't connected";
            PairMessage = "Plug it in; the app reconnects by itself. Then click “Pair again”.";
            return;
        }
        try
        {
            await conn.StartPairingAsync().ConfigureAwait(true);
            PairState = PairState.Waiting;
            PairTitle = "Waiting for the Switch…";
            PairMessage = "Keep the Change Grip/Order screen open. The board shows up within a few seconds.";
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Starting pairing failed");
            PairState = PairState.NotConnected;
            PairTitle = "Pairing couldn't start";
            PairMessage = HelpText.ForException(ex);
        }
    }

    private void UpdatePairState()
    {
        if (!Status.IsConnected)
        {
            PairState = PairState.NotConnected;
            PairTitle = "Waiting for the board…";
            PairMessage = "The board is restarting or unplugged. It reconnects by itself.";
            return;
        }
        switch (Status.BluetoothState)
        {
            case BluetoothState.Connected when !Status.IsSwitchSetUp:
                PairState = PairState.Waiting;
                PairTitle = "Found your Switch…";
                PairMessage = "The Switch is setting the controller up. Keep the Change Grip/Order screen open; this takes a few seconds.";
                break;
            case BluetoothState.Connected:
                PairState = PairState.Connected;
                PairTitle = Status.PlayerNumber is int p ? $"Connected as Player {p}!" : "Connected to your Switch!";
                PairMessage = "Press L + R on the Change Grip/Order screen (or A) to confirm, like with a real controller.";
                break;
            case BluetoothState.Reconnecting:
                PairState = PairState.Reconnecting;
                PairTitle = Status.IsReconnectPaused ? "Your Switch is asleep" : "Looking for your Switch…";
                PairMessage = Status.IsReconnectPaused
                    ? "Wake the Switch with its power button. The board reconnects within a few seconds."
                    : "This board was paired before and is trying to reconnect. Make sure the Switch is awake — or pair it again.";
                break;
            default:
                PairState = PairState.Waiting;
                PairTitle = "Waiting for the Switch…";
                PairMessage = "Keep the Change Grip/Order screen open. The board shows up within a few seconds.";
                break;
        }
    }

    private void OnStatusPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Step == OnboardingStep.Pair && e.PropertyName is nameof(AppStatus.BluetoothState) or nameof(AppStatus.IsConnected)
                or nameof(AppStatus.PlayerNumber) or nameof(AppStatus.IsSwitchSetUp) or nameof(AppStatus.IsReconnectPaused))
            UpdatePairState();

        if (Step == OnboardingStep.ControllerType && e.PropertyName is nameof(AppStatus.IsConnected) && !IsRestarting)
        {
            if (Status.IsConnected) TypeMessage = null;
            if (Status.IsConnected && _dongle.Info is { } info) SelectedType = info.ControllerType;
            RefreshCommands();
        }
    }

    // =================================================================================
    // Step 7: controls
    // =================================================================================

    private void EnterControls()
    {
        ProfileCards.Clear();
        foreach (var p in _profiles.Profiles) ProfileCards.Add(new ProfileCard(p));
        SelectedProfile = ProfileCards.FirstOrDefault(c => c.Id == _profiles.Active.Id) ?? ProfileCards.FirstOrDefault();
        HotkeyText = _settings.Current.Capture.ToggleHotkey.ToString();
        _liveSubscription ??= _live.Subscribe();
        OnLiveUpdated(null, EventArgs.Empty);
    }

    partial void OnSelectedProfileChanged(ProfileCard? value)
    {
        if (value is null || value.Id == _profiles.Active.Id) return;
        _ = SafeAsync(() => _profiles.ActivateAsync(value.Id));
    }

    partial void OnCaptureGlobalChanged(bool value)
    {
        var mode = value ? CaptureMode.Global : CaptureMode.WhenAppFocused;
        if (_settings.Current.Capture.Mode == mode) return;
        _ = SafeAsync(async () =>
        {
            await _settings.UpdateAsync(s => s.Capture.Mode = mode).ConfigureAwait(true);
            _engine.ApplySettings(_settings.Current.Capture);
        });
    }

    [RelayCommand]
    private void ToggleCapture() => Status.CaptureEnabled = !Status.CaptureEnabled;

    private void OnLiveUpdated(object? sender, EventArgs e)
    {
        if (Step != OnboardingStep.Controls) return;
        var input = _live.Input;
        var names = ButtonOrder.All
            .Where(b => (input.Buttons & b) == b)
            .Select(SwitchButtonInfo.Label)
            .ToList();
        PressedText = names.Count == 0 ? "Nothing pressed" : string.Join("   ", names);
        TestLeftX = input.LeftStick.X;
        TestLeftY = -input.LeftStick.Y;
        TestRightX = input.RightStick.X;
        TestRightY = -input.RightStick.Y;
    }

    // =================================================================================
    // Step 8: done
    // =================================================================================

    private void EnterDone()
    {
        var info = _dongle.Info;
        SummaryBoard = SelectedDevice is null ? "—" : $"{SelectedDevice.Title} ({SelectedDevice.Port})";
        SummaryFirmware = info?.FirmwareVersion ?? Installer.InstalledVersion ?? "—";
        SummaryController = HelpText.ControllerName(info?.ControllerType ?? SelectedType);
        SummarySwitch = Status.IsSwitchConnected
            ? (Status.PlayerNumber is int p ? $"Connected · Player {p}" : "Connected")
            : Status.IsPaired ? "Paired (reconnects when the Switch is awake)" : "Not paired yet — pair any time from the Device page";
        SummaryProfile = _profiles.Active.Name;
    }

    private async Task FinishAsync()
    {
        var info = _dongle.Info;
        string? port = SelectedDevice?.Port;
        bool startWithWindows = StartWithWindows;
        bool tray = MinimizeToTray;
        try
        {
            await _settings.UpdateAsync(s =>
            {
                s.OnboardingCompleted = true;
                if (info is not null) s.DongleAddress = info.BluetoothAddress;
                if (port is not null) s.LastPortName = port;
                s.StartWithWindows = startWithWindows;
                s.MinimizeToTray = tray;
                s.CloseToTray = tray;
            }).ConfigureAwait(true);
            _startup.SetEnabled(startWithWindows);
            if (info is not null) _dongle.PreferredDongleAddress = info.BluetoothAddress;
            _log.LogInformation("Setup finished (board {Address} on {Port})", info?.BluetoothAddress, port);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Saving setup results failed");
        }
        _shell.FinishOnboarding();
    }

    private async Task SafeAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Setup action failed");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _probeCts?.Cancel();
        _liveSubscription?.Dispose();
        _discovery.DevicesChanged -= OnDevicesChanged;
        Status.PropertyChanged -= OnStatusPropertyChanged;
        Installer.PropertyChanged -= OnInstallerPropertyChanged;
        _live.Updated -= OnLiveUpdated;
    }
}
