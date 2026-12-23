using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.App.Services;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Settings;
using JoyConEsp.Companion.Switch;
using JoyConEsp.Companion.Updates;

namespace JoyConEsp.Companion.App.ViewModels;

/// <summary>Dashboard: board/Switch status, live controller, capture, profile, quick amiibo, banners.</summary>
public sealed partial class DashboardViewModel : ObservableObject, IPageViewModel
{
    private readonly ProfileManager _profiles;
    private readonly AmiiboController _amiibo;
    private readonly LiveInputMonitor _live;
    private readonly ISettingsStore _settings;
    private readonly IAppUpdateService _appUpdates;
    private readonly FirmwareUpdateState _firmwareUpdates;
    private readonly DeviceViewModel _device;
    private readonly INotificationService _notify;
    private readonly IAppShell _shell;
    private readonly IUiDispatcher _ui;
    private IDisposable? _liveSubscription;
    private bool _syncingProfile;

    public DashboardViewModel(AppStatus status, ProfileManager profiles, AmiiboController amiibo, LiveInputMonitor live, ISettingsStore settings,
        IAppUpdateService appUpdates, FirmwareUpdateState firmwareUpdates, DeviceViewModel device, INotificationService notify, IAppShell shell, IUiDispatcher ui)
    {
        Status = status;
        _profiles = profiles;
        _amiibo = amiibo;
        _live = live;
        _settings = settings;
        _appUpdates = appUpdates;
        _firmwareUpdates = firmwareUpdates;
        _device = device;
        _notify = notify;
        _shell = shell;
        _ui = ui;

        _live.Updated += (_, _) => UpdateLive();
        _profiles.ActiveChanged += (_, _) => _ui.Post(RefreshProfiles);
        _amiibo.Changed += (_, _) => _ui.Post(RefreshAmiibo);
        _settings.Saved += (_, _) => _ui.Post(() => { RefreshAmiibo(); OnPropertyChanged(nameof(AutoTapAmiibo)); });
        Status.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AppStatus.AmiiboOnReader) or nameof(AppStatus.AmiiboLoaded) or nameof(AppStatus.IsConnected)) RefreshAmiibo();
        };
        RefreshProfiles();
        RefreshAmiibo();
    }

    public AppStatus Status { get; }

    public FirmwareInstallService Installer => _device.Installer;

    // Live controller
    [ObservableProperty] private SwitchButton _buttons;
    [ObservableProperty] private Point _leftStick;
    [ObservableProperty] private Point _rightStick;
    [ObservableProperty] private double _rumble;

    // Profiles
    public ObservableCollection<MappingProfile> Profiles { get; } = [];
    [ObservableProperty] private MappingProfile? _selectedProfile;

    // Amiibo
    [ObservableProperty] private string _selectedAmiiboName = "None selected";
    [ObservableProperty] private bool _hasSelectedAmiibo;
    [ObservableProperty] private string _boardAmiiboText = "";

    [ObservableProperty] private bool _statsExpanded;

    public bool AutoTapAmiibo
    {
        get => _settings.Current.AutoTapAmiibo;
        set
        {
            if (_settings.Current.AutoTapAmiibo == value) return;
            _ = _settings.UpdateAsync(s => s.AutoTapAmiibo = value);
            OnPropertyChanged();
        }
    }

    public void OnNavigatedTo()
    {
        _liveSubscription ??= _live.Subscribe();
        UpdateLive();
    }

    public void OnNavigatedFrom()
    {
        _liveSubscription?.Dispose();
        _liveSubscription = null;
    }

    private void UpdateLive()
    {
        var input = _live.Input;
        Buttons = input.Buttons;
        LeftStick = new Point(input.LeftStick.X, input.LeftStick.Y);
        RightStick = new Point(input.RightStick.X, input.RightStick.Y);
        Rumble = _live.Rumble;
    }

    private void RefreshProfiles()
    {
        _syncingProfile = true;
        try
        {
            Profiles.Clear();
            foreach (var p in _profiles.Profiles) Profiles.Add(p);
            SelectedProfile = Profiles.FirstOrDefault(p => p.Id == _profiles.Active.Id);
        }
        finally
        {
            _syncingProfile = false;
        }
    }

    partial void OnSelectedProfileChanged(MappingProfile? value)
    {
        if (_syncingProfile || value is null || value.Id == _profiles.Active.Id) return;
        _ = RunAsync(async () =>
        {
            await _profiles.ActivateAsync(value.Id).ConfigureAwait(true);
            _notify.Notify("Profile changed", value.Name, NotifyKind.Success);
        });
    }

    private void RefreshAmiibo()
    {
        var selected = _amiibo.Selected;
        HasSelectedAmiibo = selected is not null;
        SelectedAmiiboName = selected?.Name ?? "None selected";
        var loaded = _amiibo.Loaded;
        BoardAmiiboText = !Status.IsConnected ? "Board not connected"
            : !Status.AmiiboLoaded ? "No amiibo on the board"
            : (loaded?.Name ?? "An amiibo") + (Status.AmiiboOnReader ? " · on the reader" : " · loaded, not on the reader");
    }

    [RelayCommand]
    private Task TapAmiiboAsync() => RunAsync(async () =>
    {
        var e = await _amiibo.TapAsync().ConfigureAwait(true);
        _notify.Notify("Amiibo tapped", $"{e.Name} is on the reader.", NotifyKind.Success);
    });

    [RelayCommand]
    private Task RemoveAmiiboAsync() => RunAsync(_amiibo.RemoveFromReaderAsync);

    [RelayCommand]
    private void OpenAmiibo() => _shell.Navigate(AppPage.Amiibo);

    [RelayCommand]
    private void OpenControls() => _shell.Navigate(AppPage.Controls);

    [RelayCommand]
    private void OpenDevice() => _shell.Navigate(AppPage.Device);

    [RelayCommand]
    private void RunSetup() => _shell.StartOnboarding();

    [RelayCommand]
    private void RestartToUpdate() => _appUpdates.ApplyAndRestart();

    [RelayCommand]
    private async Task InstallFirmwareUpdateAsync()
    {
        _shell.Navigate(AppPage.Device);
        await _device.InstallUpdateCommand.ExecuteAsync(null).ConfigureAwait(true);
    }

    [RelayCommand]
    private Task SkipFirmwareUpdateAsync() => RunAsync(async () =>
    {
        string? v = _firmwareUpdates.AvailableVersion;
        await _settings.UpdateAsync(s => s.SkippedFirmwareVersion = v).ConfigureAwait(true);
        _firmwareUpdates.Refresh();
        _notify.Notify("Update hidden", $"You won't be reminded about firmware {v} again. Install it any time from the Device page.");
    });

    private async Task RunAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _notify.Notify("That didn't work", HelpText.ForException(ex), NotifyKind.Warning);
        }
    }
}

/// <summary>Pages call these when they're shown or hidden (to start/stop live updates).</summary>
public interface IPageViewModel
{
    void OnNavigatedTo();

    void OnNavigatedFrom();
}
