using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.App.Services;
using JoyConEsp.Companion.Settings;
using JoyConEsp.Companion.Updates;

namespace JoyConEsp.Companion.App.ViewModels;

/// <summary>Title bar (connection pill, capture toggle), global banners and the listen overlay.</summary>
public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly AmiiboController _amiibo;
    private readonly LicenceService _licence;
    private readonly ISettingsStore _settings;
    private readonly IAppUpdateService _updates;
    private readonly INotificationService _notify;
    private readonly IAppShell _shell;
    private readonly IUiDispatcher _ui;

    public MainWindowViewModel(AppStatus status, ListenOverlayViewModel listen, StickSetupViewModel stickSetup, ButtonSetupViewModel buttonSetup, AmiiboController amiibo, ControllerPipeline pipeline,
        LicenceService licence, ISettingsStore settings, IAppUpdateService updates, INotificationService notify, IAppShell shell, IUiDispatcher ui)
    {
        Status = status;
        Listen = listen;
        StickSetup = stickSetup;
        ButtonSetup = buttonSetup;
        _amiibo = amiibo;
        _licence = licence;
        _settings = settings;
        _updates = updates;
        _notify = notify;
        _shell = shell;
        _ui = ui;

        pipeline.GameScanningChanged += (_, scanning) => _ui.Post(() =>
        {
            ScanDismissed = false;
            UpdateScanPrompt();
        });
        _amiibo.Changed += (_, _) => _ui.Post(UpdateScanPrompt);
        _licence.Changed += (_, _) => _ui.Post(UpdateScanPrompt);
        _settings.Saved += (_, _) => _ui.Post(UpdateScanPrompt);
        Status.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AppStatus.GameScanning) or nameof(AppStatus.AmiiboOnReader)) UpdateScanPrompt();
        };
    }

    public AppStatus Status { get; }

    public ListenOverlayViewModel Listen { get; }

    public StickSetupViewModel StickSetup { get; }

    public ButtonSetupViewModel ButtonSetup { get; }

    public string Title => AppInfo.ProductName;

    [ObservableProperty] private bool _showOnboarding;
    [ObservableProperty] private bool _isScanPromptVisible;
    [ObservableProperty] private string _scanPromptText = "";
    [ObservableProperty] private bool _canTapSelected;
    [ObservableProperty] private bool _scanNeedsPro;
    [ObservableProperty] private bool _scanDismissed;

    private void UpdateScanPrompt()
    {
        var selected = _amiibo.Selected;
        bool licensed = _licence.Has(Firmware.Licensing.LicensedFeature.Amiibo);
        bool auto = _settings.Current.AutoTapAmiibo && selected is not null && licensed;
        IsScanPromptVisible = Status.GameScanning && !Status.AmiiboOnReader && !auto && !ScanDismissed && !ShowOnboarding;
        ScanNeedsPro = !licensed;
        CanTapSelected = selected is not null && licensed;
        ScanPromptText = !licensed
            ? "A game is asking for an amiibo. Tapping amiibo needs ESPCon Pro."
            : selected is null
                ? "A game is asking for an amiibo. Choose one from your library to tap it."
                : $"A game is asking for an amiibo. Tap {selected.Name}?";
    }

    [RelayCommand]
    private async Task TapSelectedAsync()
    {
        try
        {
            var e = await _amiibo.TapAsync().ConfigureAwait(true);
            _notify.Notify("Amiibo tapped", $"{e.Name} is on the reader.", NotifyKind.Success);
        }
        catch (Exception ex)
        {
            _notify.Notify("Couldn't tap the amiibo", HelpText.ForException(ex), NotifyKind.Warning);
        }
    }

    [RelayCommand]
    private void OpenAmiibo() => _shell.Navigate(AppPage.Amiibo);

    [RelayCommand]
    private void OpenLicence() => _shell.Navigate(AppPage.Licence);

    [RelayCommand]
    private void DismissScanPrompt()
    {
        ScanDismissed = true;
        UpdateScanPrompt();
    }

    [RelayCommand]
    private void RestartToUpdate() => _updates.ApplyAndRestart();

    [RelayCommand]
    private void OpenDevice() => _shell.Navigate(AppPage.Device);
}
