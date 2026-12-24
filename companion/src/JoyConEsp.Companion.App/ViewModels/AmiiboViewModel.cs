using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoyConEsp.Companion.Amiibo;
using JoyConEsp.Companion.App.Infrastructure;
using JoyConEsp.Companion.App.Services;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.ViewModels;

/// <summary>
/// Amiibo page: the library (import by picker or drag and drop, rename, favourite, export, delete),
/// tapping one onto the board's virtual reader, and choosing the one the "Tap amiibo" key uses.
/// </summary>
public sealed partial class AmiiboViewModel : ObservableObject, IPageViewModel
{
    private const string DumpFilter = "Amiibo dumps (*.bin)|*.bin|All files (*.*)|*.*";

    private readonly IAmiiboLibrary _library;
    private readonly AmiiboController _controller;
    private readonly ISettingsStore _settings;
    private readonly AppStatus _status;
    private readonly IDialogService _dialogs;
    private readonly INotificationService _notify;
    private readonly IUiDispatcher _ui;
    private readonly ILogger<AmiiboViewModel> _log;
    private readonly LicenceService _licence;

    /// <summary>True when the connected board has no licence for Amiibo: shows the Pro banner.</summary>
    [ObservableProperty] private bool _showProNotice;

    private void RefreshProNotice() =>
        ShowProNotice = _licence.State != LicenceState.NoBoard && !_licence.Has(Firmware.Licensing.LicensedFeature.Amiibo);

    [RelayCommand]
    private void OpenLicence() => _licence.ShowLicencePage();

    public AmiiboViewModel(IAmiiboLibrary library, AmiiboController controller, ISettingsStore settings, AppStatus status,
        IDialogService dialogs, INotificationService notify, IUiDispatcher ui, LicenceService licence, ILogger<AmiiboViewModel> log)
    {
        _licence = licence;
        _licence.Changed += (_, _) => ui.Post(RefreshProNotice);
        RefreshProNotice();
        _library = library;
        _controller = controller;
        _settings = settings;
        _status = status;
        _dialogs = dialogs;
        _notify = notify;
        _ui = ui;
        _log = log;
        _controller.Changed += (_, _) => _ui.Post(Refresh);
        _status.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AppStatus.IsConnected) or nameof(AppStatus.AmiiboOnReader) or nameof(AppStatus.AmiiboLoaded)) _ui.Post(Refresh);
        };
        Refresh();
    }

    public AppStatus Status => _status;

    public ObservableCollection<AmiiboItem> Items { get; } = [];

    [ObservableProperty] private AmiiboItem? _selectedItem;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private bool _isEmpty = true;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _readerText = "";

    public bool AutoTapAmiibo
    {
        get => _settings.Current.AutoTapAmiibo;
        set
        {
            if (value == _settings.Current.AutoTapAmiibo) return;
            _ = _settings.UpdateAsync(s => s.AutoTapAmiibo = value);
            OnPropertyChanged();
        }
    }

    public void OnNavigatedTo() => Refresh();

    public void OnNavigatedFrom()
    {
    }

    partial void OnSearchChanged(string value) => Refresh();

    partial void OnSelectedItemChanged(AmiiboItem? value) => NotifyCommands();

    private void NotifyCommands()
    {
        TapCommand.NotifyCanExecuteChanged();
        RenameCommand.NotifyCanExecuteChanged();
        ExportCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        UseForShortcutCommand.NotifyCanExecuteChanged();
        ToggleFavoriteCommand.NotifyCanExecuteChanged();
    }

    private void Refresh()
    {
        var selectedId = SelectedItem?.Entry.Id;
        var shortcutId = _settings.Current.SelectedAmiiboId;
        var loadedId = _controller.LoadedId;
        bool onReader = _controller.IsOnReader;
        string q = Search.Trim();

        var entries = _library.Entries
            .Where(e => q.Length == 0
                        || e.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                        || e.AmiiboIdHex.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || (e.Notes?.Contains(q, StringComparison.CurrentCultureIgnoreCase) ?? false))
            .OrderByDescending(e => e.IsFavorite)
            .ThenByDescending(e => e.LastUsedUtc ?? e.ImportedUtc)
            .ToList();

        Items.Clear();
        foreach (var e in entries)
        {
            Items.Add(new AmiiboItem(e, e.Id == shortcutId, e.Id == loadedId, e.Id == loadedId && onReader));
        }

        IsEmpty = _library.Entries.Count == 0;
        SelectedItem = Items.FirstOrDefault(i => i.Entry.Id == selectedId);

        var loaded = _controller.Loaded;
        ReaderText = !_status.IsConnected
            ? "Connect your board to tap amiibo."
            : loaded is null
                ? (_controller.IsLoadedOnBoard ? "An amiibo that isn't in your library is loaded on the board." : "Nothing on the reader.")
                : onReader ? $"{loaded.Name} is on the reader." : $"{loaded.Name} is loaded, off the reader.";
        OnPropertyChanged(nameof(AutoTapAmiibo));
        RemoveFromReaderCommand.NotifyCanExecuteChanged();
        NotifyCommands();
    }

    private bool HasSelection => SelectedItem is not null;

    [RelayCommand]
    private async Task ImportAsync()
    {
        var files = _dialogs.PickFiles("Import amiibo", DumpFilter, multiple: true);
        if (files.Length > 0) await ImportFilesAsync(files).ConfigureAwait(true);
    }

    /// <summary>Imports files (from the picker or dropped on the page) and reports the outcome.</summary>
    public async Task ImportFilesAsync(IReadOnlyList<string> paths)
    {
        IsBusy = true;
        var added = new List<string>();
        var problems = new List<string>();
        try
        {
            foreach (var path in paths)
            {
                try
                {
                    var result = await _library.ImportAsync(path).ConfigureAwait(true);
                    if (result.Success && result.Entry is not null) added.Add(result.Entry.Name);
                    else problems.Add($"{Path.GetFileName(path)}: {result.Error ?? "not an amiibo dump"}");
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Importing {Path} failed", path);
                    problems.Add($"{Path.GetFileName(path)}: {HelpText.ForException(ex)}");
                }
            }
        }
        finally
        {
            IsBusy = false;
        }

        Refresh();
        if (added.Count > 0)
        {
            _notify.Notify(added.Count == 1 ? "Amiibo imported" : $"{added.Count} amiibo imported", string.Join(", ", added.Take(5)) + (added.Count > 5 ? "…" : ""), NotifyKind.Success);
        }

        if (problems.Count > 0)
        {
            await _dialogs.ShowMessageAsync(
                problems.Count == 1 ? "One file wasn't imported" : $"{problems.Count} files weren't imported",
                string.Join("\n", problems.Take(12)) + (problems.Count > 12 ? "\n…" : "") +
                "\n\nThe app needs encrypted 540-byte NTAG215 dumps (.bin), as made by most amiibo backup tools.").ConfigureAwait(true);
        }
    }

    [RelayCommand(CanExecute = nameof(CanTap))]
    private async Task TapAsync()
    {
        if (SelectedItem is not { } item) return;
        await RunAsync("Couldn't tap the amiibo", async () =>
        {
            var e = await _controller.TapAsync(item.Entry.Id).ConfigureAwait(true);
            _notify.Notify("Amiibo on the reader", $"{e.Name} is on the reader. Remove it when the game is done reading.", NotifyKind.Success);
        }).ConfigureAwait(true);
    }

    private bool CanTap() => HasSelection && _status.IsConnected;

    [RelayCommand(CanExecute = nameof(CanRemoveFromReader))]
    private Task RemoveFromReaderAsync() => RunAsync("Couldn't remove the amiibo", _controller.RemoveFromReaderAsync);

    private bool CanRemoveFromReader() => _status.IsConnected && _controller.IsOnReader;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task UseForShortcutAsync()
    {
        if (SelectedItem is not { } item) return;
        await _controller.SelectAsync(item.Entry.Id).ConfigureAwait(true);
        _notify.Notify("Shortcut amiibo set", $"The “Tap / remove amiibo” key now uses {item.Entry.Name}.");
        Refresh();
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task ToggleFavoriteAsync() =>
        SelectedItem is { } item ? RunAsync("Couldn't update the amiibo", () => _library.SetFavoriteAsync(item.Entry.Id, !item.Entry.IsFavorite)) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task RenameAsync()
    {
        if (SelectedItem is not { } item) return;
        var name = await _dialogs.PromptAsync("Rename amiibo", "Name", item.Entry.Name,
            v => string.IsNullOrWhiteSpace(v) ? "Enter a name." : v.Length > 80 ? "Use 80 characters or fewer." : null).ConfigureAwait(true);
        if (name is null) return;
        await RunAsync("Couldn't rename the amiibo", () => _library.RenameAsync(item.Entry.Id, name.Trim())).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task ExportAsync()
    {
        if (SelectedItem is not { } item) return;
        var path = _dialogs.PickSaveFile("Export amiibo", DumpFilter, SafeFileName(item.Entry.Name) + ".bin");
        if (path is null) return;
        await RunAsync("Couldn't export the amiibo", async () =>
        {
            await _library.ExportAsync(item.Entry.Id, path).ConfigureAwait(true);
            _notify.Notify("Amiibo exported", Path.GetFileName(path), NotifyKind.Success, onClick: () => AppInfo.RevealInExplorer(path));
        }).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task DeleteAsync()
    {
        if (SelectedItem is not { } item) return;
        bool ok = await _dialogs.ConfirmAsync("Delete amiibo?",
            $"“{item.Entry.Name}” and its saved game data are removed from your library. Export it first if you want to keep a copy.",
            "Delete", "Cancel", destructive: true).ConfigureAwait(true);
        if (!ok) return;
        await RunAsync("Couldn't delete the amiibo", async () =>
        {
            if (_settings.Current.SelectedAmiiboId == item.Entry.Id) await _controller.SelectAsync(null).ConfigureAwait(true);
            await _library.DeleteAsync(item.Entry.Id).ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    private async Task RunAsync(string title, Func<Task> action)
    {
        IsBusy = true;
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "{Title}", title);
            await _dialogs.ShowErrorAsync(title, HelpText.ForException(ex), ex is UserFacingException ? null : ex.ToString()).ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return clean.Length == 0 ? "amiibo" : clean;
    }
}

/// <summary>One amiibo in the list.</summary>
public sealed class AmiiboItem(AmiiboEntry entry, bool isShortcut, bool isLoaded, bool isOnReader)
{
    public AmiiboEntry Entry { get; } = entry;

    public string Name => Entry.Name;

    public bool IsFavorite => Entry.IsFavorite;

    /// <summary>Used by the "Tap / remove amiibo" key.</summary>
    public bool IsShortcut { get; } = isShortcut;

    public bool IsLoaded { get; } = isLoaded;

    public bool IsOnReader { get; } = isOnReader;

    public string Details
    {
        get
        {
            var parts = new List<string>();
            if (Entry.AmiiboIdHex.Length > 0) parts.Add("ID " + Entry.AmiiboIdHex);
            parts.Add(Entry.LastUsedUtc is { } used ? "used " + used.LocalDateTime.ToString("d") : "never used");
            if (Entry.LastWrittenUtc is { } written) parts.Add("game data saved " + written.LocalDateTime.ToString("g"));
            return string.Join(" · ", parts);
        }
    }
}
