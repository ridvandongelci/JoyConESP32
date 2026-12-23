using System.Text.Json;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.Services;

/// <summary>
/// Owns the active mapping profile: activation (persisted in settings), cycling
/// (next/previous profile actions), and pushing edits to the input engine. The
/// engine always gets its own deep copy so the editor can't mutate it mid-frame.
/// </summary>
public sealed class ProfileManager
{
    private static readonly JsonSerializerOptions s_json = new();
    private readonly IProfileStore _store;
    private readonly IInputEngine _engine;
    private readonly ISettingsStore _settings;
    private readonly ILogger<ProfileManager> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ProfileManager(IProfileStore store, IInputEngine engine, ISettingsStore settings, ILogger<ProfileManager> log)
    {
        _store = store;
        _engine = engine;
        _settings = settings;
        _log = log;
        _store.Changed += OnStoreChanged;
    }

    /// <summary>The active profile (do not mutate; edit a <see cref="Clone"/> and call <see cref="SaveAsync"/>).</summary>
    public MappingProfile Active { get; private set; } = new() { Name = "Keyboard & Mouse" };

    /// <summary>Raised on a background or UI thread after the active profile or its contents change.</summary>
    public event EventHandler? ActiveChanged;

    public IReadOnlyList<MappingProfile> Profiles => _store.Profiles;

    public Task InitializeAsync()
    {
        Active = _store.GetOrDefault(_settings.Current.ActiveProfileId);
        _engine.SetProfile(Clone(Active));
        _log.LogInformation("Active profile: {Name}", Active.Name);
        ActiveChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public async Task ActivateAsync(Guid id)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var profile = _store.GetOrDefault(id);
            Active = profile;
            _engine.SetProfile(Clone(profile));
            await _settings.UpdateAsync(s => s.ActiveProfileId = profile.Id).ConfigureAwait(false);
            _log.LogInformation("Activated profile {Name}", profile.Name);
        }
        finally
        {
            _gate.Release();
        }
        ActiveChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Moves to the next (+1) or previous (-1) profile. Returns the new active profile.</summary>
    public async Task<MappingProfile> CycleAsync(int direction)
    {
        var list = _store.Profiles;
        if (list.Count == 0) return Active;
        int i = Math.Max(0, list.ToList().FindIndex(p => p.Id == Active.Id));
        int next = ((i + direction) % list.Count + list.Count) % list.Count;
        await ActivateAsync(list[next].Id).ConfigureAwait(false);
        return Active;
    }

    /// <summary>Saves an edited profile and applies it live if it's the active one.</summary>
    public async Task SaveAsync(MappingProfile edited)
    {
        await _store.SaveAsync(edited).ConfigureAwait(false);
        if (edited.Id == Active.Id)
        {
            Active = edited;
            _engine.SetProfile(Clone(edited));
            ActiveChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public static MappingProfile Clone(MappingProfile p)
    {
        var copy = JsonSerializer.Deserialize<MappingProfile>(JsonSerializer.Serialize(p, s_json), s_json)!;
        copy.IsBuiltIn = p.IsBuiltIn;
        return copy;
    }

    private void OnStoreChanged(object? sender, EventArgs e)
    {
        // The active profile was deleted (or replaced on disk): fall back to the default.
        var current = _store.Profiles.FirstOrDefault(p => p.Id == Active.Id);
        if (current is null)
        {
            _ = ActivateAsync(_store.GetOrDefault(null).Id);
        }
    }
}
