using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.App.Services;
using JoyConEsp.Companion.Firmware.Licensing;

namespace JoyConEsp.Companion.App.ViewModels;

/// <summary>Licence page: the connected board's licence, activating a key, importing a licence file, removing it.</summary>
public sealed partial class LicenceViewModel : ObservableObject, IPageViewModel
{
    private readonly LicenceService _licence;
    private readonly IDialogService _dialogs;
    private readonly INotificationService _notify;
    private readonly IUiDispatcher _ui;

    public LicenceViewModel(LicenceService licence, IDialogService dialogs, INotificationService notify, IUiDispatcher ui)
    {
        _licence = licence;
        _dialogs = dialogs;
        _notify = notify;
        _ui = ui;
        _licence.Changed += (_, _) => _ui.Post(Refresh);
        Refresh();
    }

    [ObservableProperty] private string _statusTitle = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _boardText = "";
    [ObservableProperty] private string _licenceText = "";
    [ObservableProperty] private bool _isPro;
    [ObservableProperty] private bool _hasLicence;
    [ObservableProperty] private bool _canActivate;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ActivateCommand))]
    private string _licenceKey = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ActivateCommand), nameof(ImportFileCommand), nameof(RemoveCommand))]
    private bool _isBusy;

    public void OnNavigatedTo() => Refresh();

    public void OnNavigatedFrom()
    {
    }

    private void Refresh()
    {
        var state = _licence.State;
        IsPro = state == LicenceState.Pro;
        HasLicence = _licence.Licence is not null;
        CanActivate = _licence.BoardId is not null;
        StatusTitle = state switch
        {
            LicenceState.Pro => "ESPCon Pro",
            LicenceState.Expired => "Licence expired",
            LicenceState.NoBoard => "No board connected",
            LicenceState.FirmwareTooOld => "Firmware update needed",
            _ => "Free",
        };
        StatusText = _licence.Detail;
        BoardText = _licence.BoardId is { } b ? $"Board {b}" : "";
        LicenceText = _licence.Licence is { } doc
            ? $"Licence {doc.Id} · issued {doc.Issued.ToLocalTime():d MMM yyyy}" +
              (doc.Expires is { } e ? $" · expires {e.ToLocalTime():d MMM yyyy}" : " · never expires")
            : "";
        ActivateCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanActivateKey))]
    private Task ActivateAsync() => RunAsync(async () =>
    {
        await _licence.ActivateAsync(LicenceKey).ConfigureAwait(true);
        LicenceKey = "";
        _notify.Notify("ESPCon Pro unlocked", "Macros and amiibo are ready on this board.", NotifyKind.Success, important: true);
    });

    private bool CanActivateKey() => !IsBusy && CanActivate && !string.IsNullOrWhiteSpace(LicenceKey);

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private Task ImportFileAsync() => RunAsync(async () =>
    {
        var files = _dialogs.PickFiles("Choose a licence file", "ESPCon licence (*.lic)|*.lic|All files (*.*)|*.*", multiple: false);
        if (files.Length == 0) return;
        string message = await _licence.ImportFileAsync(files[0]).ConfigureAwait(true);
        _notify.Notify("Licence imported", message, NotifyKind.Success, important: true);
    });

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private Task RemoveAsync() => RunAsync(async () =>
    {
        string text = _licence.HasActivationKey
            ? "This frees the board's activation so you can use your key on another board, and removes the licence from this board and this PC. Macros and amiibo will be locked on this board."
            : "This removes the licence from this board and this PC. Macros and amiibo will be locked on this board. Keep your licence file or key if you want to add it again.";
        if (!await _dialogs.ConfirmAsync("Remove the licence?", text, "Remove", destructive: true).ConfigureAwait(true)) return;
        await _licence.RemoveAsync().ConfigureAwait(true);
        _notify.Notify("Licence removed", "This board is on the free features now.");
    });

    private bool CanRemove() => !IsBusy && _licence.Licence is not null && _licence.BoardId is not null;

    private bool NotBusy() => !IsBusy;

    [RelayCommand]
    private void OpenLicenceFolder()
    {
        Directory.CreateDirectory(_licence.LicenceDirectory);
        AppInfo.OpenExternal(_licence.LicenceDirectory);
    }

    private async Task RunAsync(Func<Task> action)
    {
        IsBusy = true;
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync("That didn't work", HelpText.ForException(ex)).ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }
}
