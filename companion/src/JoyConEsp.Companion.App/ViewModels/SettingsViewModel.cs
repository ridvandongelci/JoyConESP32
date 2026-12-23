using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.App.Services;
using JoyConEsp.Companion.Core.Discovery;
using JoyConEsp.Companion.Firmware;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Settings;
using JoyConEsp.Companion.Updates;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.ViewModels;

/// <summary>
/// Settings page. Every change is saved at once and applied live: the theme, capture settings (to the
/// input engine), Windows startup, verbose logging, and developer mode (demo dongle, untrusted firmware).
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject, IPageViewModel
{
    private readonly ISettingsStore _settings;
    private readonly IInputEngine _engine;
    private readonly ThemeService _themeService;
    private readonly StartupRegistration _startup;
    private readonly IAppUpdateService _updates;
    private readonly DeviceDiscovery _discovery;
    private readonly IAppPaths _paths;
    private readonly IAppShell _shell;
    private readonly IDialogService _dialogs;
    private readonly INotificationService _notify;
    private readonly ILogger<SettingsViewModel> _log;
    private readonly ListenOverlayViewModel _listen;
    private bool _loading;

    public SettingsViewModel(ISettingsStore settings, IInputEngine engine, ThemeService theme, StartupRegistration startup,
        IAppUpdateService updates, DeviceDiscovery discovery, IAppPaths paths, IAppShell shell, IDialogService dialogs,
        INotificationService notify, ListenOverlayViewModel listen, IUiDispatcher ui, ILogger<SettingsViewModel> log)
    {
        _settings = settings;
        _engine = engine;
        _themeService = theme;
        _startup = startup;
        _updates = updates;
        _discovery = discovery;
        _paths = paths;
        _shell = shell;
        _dialogs = dialogs;
        _notify = notify;
        _log = log;
        _listen = listen;
        _updates.StateChanged += (_, _) => ui.Post(RefreshUpdateText);
        Load();
    }

    public static IReadOnlyList<AppTheme> Themes { get; } = Enum.GetValues<AppTheme>();

    public static IReadOnlyList<UpdateChannel> Channels { get; } = Enum.GetValues<UpdateChannel>();

    public string AppVersion => AppInfo.Version;

    public string DataFolder => _paths.DataDirectory;

    // Appearance and behaviour
    [ObservableProperty] private AppTheme _theme;
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private bool _startMinimized;
    [ObservableProperty] private bool _minimizeToTray;
    [ObservableProperty] private bool _closeToTray;
    [ObservableProperty] private bool _showNotifications;

    // Capture
    [ObservableProperty] private string _hotkeyText = "";
    [ObservableProperty] private bool _captureOnlyWhenFocused;
    [ObservableProperty] private bool _blockMappedKeys;
    [ObservableProperty] private bool _lockMouse;
    [ObservableProperty] private bool _showCaptureOverlay;
    [ObservableProperty] private bool _captureOnStartup;

    // Device and amiibo
    [ObservableProperty] private bool _autoConnect;
    [ObservableProperty] private bool _syncAmiiboWrites;

    // Updates
    [ObservableProperty] private bool _checkForUpdates;
    [ObservableProperty] private UpdateChannel _updateChannel;
    [ObservableProperty] private string _updateText = "";

    // Advanced
    [ObservableProperty] private bool _developerMode;
    [ObservableProperty] private bool _verboseLogging;

    public void OnNavigatedTo()
    {
        Load();
        RefreshUpdateText();
    }

    public void OnNavigatedFrom()
    {
    }

    private void Load()
    {
        _loading = true;
        try
        {
            var s = _settings.Current;
            Theme = s.Theme;
            StartWithWindows = s.StartWithWindows;
            StartMinimized = s.StartMinimized;
            MinimizeToTray = s.MinimizeToTray;
            CloseToTray = s.CloseToTray;
            ShowNotifications = s.ShowNotifications;
            HotkeyText = InputNames.Describe(s.Capture.ToggleHotkey);
            CaptureOnlyWhenFocused = s.Capture.Mode == CaptureMode.WhenAppFocused;
            BlockMappedKeys = s.Capture.BlockMappedKeys;
            LockMouse = s.Capture.LockMouse;
            ShowCaptureOverlay = s.ShowCaptureOverlay;
            CaptureOnStartup = s.CaptureOnStartup;
            AutoConnect = s.AutoConnect;
            SyncAmiiboWrites = s.SyncAmiiboWrites;
            CheckForUpdates = s.CheckForUpdates;
            UpdateChannel = s.UpdateChannel;
            DeveloperMode = s.DeveloperMode;
            VerboseLogging = s.VerboseLogging;
        }
        finally
        {
            _loading = false;
        }
    }

    private void Save(Action<AppSettings> change, Action? apply = null)
    {
        if (_loading) return;
        _ = SaveAsync(change, apply);
    }

    private async Task SaveAsync(Action<AppSettings> change, Action? apply)
    {
        try
        {
            await _settings.UpdateAsync(change).ConfigureAwait(true);
            apply?.Invoke();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Saving settings failed");
            _notify.Notify("Couldn't save settings", HelpText.ForException(ex), NotifyKind.Error);
        }
    }

    private void ApplyCapture() => _engine.ApplySettings(_settings.Current.Capture);

    partial void OnThemeChanged(AppTheme value) => Save(s => s.Theme = value, () => _themeService.Apply(value));

    partial void OnStartWithWindowsChanged(bool value) => Save(s => s.StartWithWindows = value, () =>
    {
        if (!_startup.SetEnabled(value))
        {
            _notify.Notify("Couldn't change Windows startup", "Windows didn't allow the change. Try again, or check your antivirus.", NotifyKind.Warning);
        }
    });

    partial void OnStartMinimizedChanged(bool value) => Save(s => s.StartMinimized = value);

    partial void OnMinimizeToTrayChanged(bool value) => Save(s => s.MinimizeToTray = value);

    partial void OnCloseToTrayChanged(bool value) => Save(s => s.CloseToTray = value);

    partial void OnShowNotificationsChanged(bool value) => Save(s => s.ShowNotifications = value);

    partial void OnCaptureOnlyWhenFocusedChanged(bool value) =>
        Save(s => s.Capture.Mode = value ? CaptureMode.WhenAppFocused : CaptureMode.Global, ApplyCapture);

    partial void OnBlockMappedKeysChanged(bool value) => Save(s => s.Capture.BlockMappedKeys = value, ApplyCapture);

    partial void OnLockMouseChanged(bool value) => Save(s => s.Capture.LockMouse = value, ApplyCapture);

    partial void OnShowCaptureOverlayChanged(bool value) => Save(s => s.ShowCaptureOverlay = value);

    partial void OnCaptureOnStartupChanged(bool value) => Save(s => s.CaptureOnStartup = value);

    partial void OnAutoConnectChanged(bool value) => Save(s => s.AutoConnect = value);

    partial void OnSyncAmiiboWritesChanged(bool value) => Save(s => s.SyncAmiiboWrites = value);

    partial void OnCheckForUpdatesChanged(bool value) => Save(s => s.CheckForUpdates = value);

    partial void OnUpdateChannelChanged(UpdateChannel value) => Save(s => s.UpdateChannel = value);

    partial void OnDeveloperModeChanged(bool value) => Save(s => s.DeveloperMode = value, () => _discovery.IncludeSimulatedDevice = value);

    partial void OnVerboseLoggingChanged(bool value) => Save(s => s.VerboseLogging = value, () => LoggingSetup.SetVerbose(value));

    [RelayCommand]
    private async Task RecordHotkeyAsync()
    {
        var hotkey = await _listen.ListenForHotkeyAsync().ConfigureAwait(true);
        if (hotkey is null) return;
        if (hotkey.Modifiers == ModifierKeys.None)
        {
            await _dialogs.ShowMessageAsync("Add a modifier key", "The shortcut needs Ctrl, Alt, Shift or Win, so it can't clash with game keys.").ConfigureAwait(true);
            return;
        }

        HotkeyText = InputNames.Describe(hotkey);
        Save(s => s.Capture.ToggleHotkey = hotkey, ApplyCapture);
    }

    [RelayCommand]
    private void ResetHotkey()
    {
        HotkeyText = InputNames.Describe(Hotkey.DefaultCaptureToggle);
        Save(s => s.Capture.ToggleHotkey = Hotkey.DefaultCaptureToggle, ApplyCapture);
    }

    [RelayCommand]
    private async Task CheckForUpdatesNowAsync()
    {
        if (_updates.State == AppUpdateState.NotInstalled)
        {
            UpdateText = "Updates work in the installed app. This copy runs from a folder (developer build).";
            return;
        }

        try
        {
            var info = await _updates.CheckAsync().ConfigureAwait(true);
            if (info is not null)
            {
                await _updates.DownloadAsync(null).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Update check failed");
        }

        RefreshUpdateText();
    }

    [RelayCommand]
    private void RestartToUpdate() => _updates.ApplyAndRestart();

    public bool CanRestartToUpdate => _updates.State == AppUpdateState.ReadyToApply;

    private void RefreshUpdateText()
    {
        UpdateText = _updates.State switch
        {
            AppUpdateState.NotInstalled => "Updates work in the installed app. This copy runs from a folder (developer build).",
            AppUpdateState.Checking => "Checking for updates…",
            AppUpdateState.UpToDate => $"You have the latest version ({_updates.CurrentVersion}).",
            AppUpdateState.UpdateAvailable => $"Version {_updates.Available?.Version} is available.",
            AppUpdateState.Downloading => $"Downloading version {_updates.Available?.Version}…",
            AppUpdateState.ReadyToApply => $"Version {_updates.Available?.Version} is ready. Restart the app to finish updating.",
            AppUpdateState.Failed => "The last update check failed: " + (_updates.LastError ?? "unknown error"),
            _ => $"Version {_updates.CurrentVersion}.",
        };
        OnPropertyChanged(nameof(CanRestartToUpdate));
    }

    [RelayCommand]
    private void RunSetup() => _shell.StartOnboarding();

    [RelayCommand]
    private void OpenDataFolder() => AppInfo.OpenExternal(_paths.DataDirectory);

    [RelayCommand]
    private void OpenLogsFolder() => AppInfo.OpenExternal(AppInfo.LogDirectory);

    [RelayCommand]
    private async Task ResetSettingsAsync()
    {
        bool ok = await _dialogs.ConfirmAsync(
            "Reset settings?",
            "This restores every setting on this page to its default. Your profiles, macros, amiibo and the paired board are kept.",
            "Reset", "Cancel", destructive: true).ConfigureAwait(true);
        if (!ok) return;

        var defaults = new AppSettings();
        await SaveAsync(s =>
        {
            s.Theme = defaults.Theme;
            s.StartWithWindows = defaults.StartWithWindows;
            s.StartMinimized = defaults.StartMinimized;
            s.MinimizeToTray = defaults.MinimizeToTray;
            s.CloseToTray = defaults.CloseToTray;
            s.ShowNotifications = defaults.ShowNotifications;
            s.Capture = new CaptureSettings();
            s.ShowCaptureOverlay = defaults.ShowCaptureOverlay;
            s.CaptureOnStartup = defaults.CaptureOnStartup;
            s.AutoConnect = defaults.AutoConnect;
            s.SyncAmiiboWrites = defaults.SyncAmiiboWrites;
            s.CheckForUpdates = defaults.CheckForUpdates;
            s.UpdateChannel = defaults.UpdateChannel;
            s.DeveloperMode = defaults.DeveloperMode;
            s.VerboseLogging = defaults.VerboseLogging;
        }, () =>
        {
            _themeService.Apply(defaults.Theme);
            _startup.SetEnabled(defaults.StartWithWindows);
            ApplyCapture();
            _discovery.IncludeSimulatedDevice = false;
            LoggingSetup.SetVerbose(false);
        }).ConfigureAwait(true);
        Load();
        _notify.Notify("Settings reset", "Every setting is back to its default.");
    }
}
