using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using JoyConEsp.Companion.Input;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.Services;

/// <summary>
/// An editable copy of one profile with debounced auto-save (500 ms after the last
/// change). Built-in templates are read-only. Used by the Controls and Macros pages.
/// Must be used on the UI thread.
/// </summary>
public sealed partial class ProfileEditSession : ObservableObject
{
    private static readonly TimeSpan s_debounce = TimeSpan.FromMilliseconds(500);

    private readonly ProfileManager _profiles;
    private readonly IProfileStore _store;
    private readonly ILogger _log;
    private readonly DispatcherTimer _timer;
    private bool _dirty;
    private Task _saving = Task.CompletedTask;

    public ProfileEditSession(ProfileManager profiles, IProfileStore store, ILogger log)
    {
        _profiles = profiles;
        _store = store;
        _log = log;
        _timer = new DispatcherTimer { Interval = s_debounce };
        _timer.Tick += async (_, _) => await FlushAsync().ConfigureAwait(true);
    }

    /// <summary>The working copy. Mutate it, then call <see cref="MarkChanged"/>.</summary>
    public MappingProfile? Profile { get; private set; }

    public bool HasProfile => Profile is not null;

    public bool IsReadOnly => Profile?.IsBuiltIn ?? true;

    public bool IsDirty => _dirty;

    public ObservableCollection<string> Problems { get; } = [];

    [ObservableProperty] private bool _hasProblems;
    [ObservableProperty] private string _saveStatus = "";
    [ObservableProperty] private bool _saveFailed;

    /// <summary>Raised after the working copy was saved.</summary>
    public event EventHandler? Saved;

    /// <summary>Saves pending edits of the previous profile, then starts editing a copy of <paramref name="source"/>.</summary>
    public async Task LoadAsync(MappingProfile? source)
    {
        await FlushAsync().ConfigureAwait(true);
        Profile = source is null ? null : ProfileManager.Clone(source);
        SaveStatus = "";
        SaveFailed = false;
        Validate();
        OnPropertyChanged(nameof(Profile));
        OnPropertyChanged(nameof(HasProfile));
        OnPropertyChanged(nameof(IsReadOnly));
    }

    /// <summary>Call after changing <see cref="Profile"/>; saves shortly after the last change.</summary>
    public void MarkChanged()
    {
        if (Profile is null || IsReadOnly) return;
        _dirty = true;
        SaveStatus = "Saving…";
        SaveFailed = false;
        Validate();
        _timer.Stop();
        _timer.Start();
    }

    /// <summary>Saves now if there are pending changes.</summary>
    public async Task FlushAsync()
    {
        _timer.Stop();
        await _saving.ConfigureAwait(true);
        if (!_dirty || Profile is null) return;
        _dirty = false;
        var copy = ProfileManager.Clone(Profile);
        var task = SaveCoreAsync(copy);
        _saving = task;
        await task.ConfigureAwait(true);
    }

    private async Task SaveCoreAsync(MappingProfile copy)
    {
        try
        {
            await _profiles.SaveAsync(copy).ConfigureAwait(true);
            SaveStatus = "All changes saved";
            SaveFailed = false;
            Saved?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _dirty = true;
            SaveFailed = true;
            SaveStatus = "Couldn't save: " + HelpText.ForException(ex);
            _log.LogWarning(ex, "Saving profile {Name} failed", copy.Name);
        }
    }

    private void Validate()
    {
        Problems.Clear();
        if (Profile is not null)
        {
            try
            {
                foreach (var p in _store.Validate(Profile)) Problems.Add(p);
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Profile validation failed");
            }
        }
        HasProblems = Problems.Count > 0;
    }
}
