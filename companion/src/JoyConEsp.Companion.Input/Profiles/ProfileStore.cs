using System.Text.Json;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoyConEsp.Companion.Input.Profiles;

/// <summary>
/// Mapping profiles as JSON files (<c>&lt;id&gt;.json</c>) in <see cref="IAppPaths.ProfilesDirectory"/>.
/// Thread-safe. Writes are atomic (temporary file, then replace). Unreadable files are renamed to
/// <c>.corrupt</c> and skipped. The profile objects in <see cref="Profiles"/> are the store's own
/// copies: treat them as read-only and edit a <see cref="ProfileCloner.DeepClone"/> instead.
/// <see cref="Changed"/> is raised on the thread that made the change.
/// </summary>
public sealed class ProfileStore : IProfileStore
{
    /// <summary>Largest profile file accepted by <see cref="ImportAsync"/> (and read on load).</summary>
    public const long MaxFileBytes = 1024 * 1024;

    private readonly IAppPaths _paths;
    private readonly ILogger<ProfileStore> _log;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _io = new(1, 1);
    private readonly IReadOnlyList<MappingProfile> _builtIns = BuiltInProfiles.All;
    private List<MappingProfile> _user = [];
    private IReadOnlyList<MappingProfile> _all;

    /// <summary>Creates the store. Nothing is read until <see cref="LoadAsync"/>.</summary>
    public ProfileStore(IAppPaths paths, ILogger<ProfileStore>? logger = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _log = logger ?? NullLogger<ProfileStore>.Instance;
        _all = _builtIns;
    }

    /// <inheritdoc />
    public IReadOnlyList<MappingProfile> Profiles => Volatile.Read(ref _all);

    /// <inheritdoc />
    public event EventHandler? Changed;

    private string Directory => _paths.ProfilesDirectory;

    /// <inheritdoc />
    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _io.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            CleanUpTempFiles();

            var loaded = new List<MappingProfile>();
            var ids = new HashSet<Guid>();
            foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*.json"))
            {
                ct.ThrowIfCancellationRequested();
                var profile = await TryReadAsync(file, ct).ConfigureAwait(false);
                if (profile is null) continue;
                if (BuiltInProfiles.IsBuiltInId(profile.Id) || !ids.Add(profile.Id))
                {
                    // A copied file or a hand-made clash: give it its own id so both survive.
                    var old = profile.Id;
                    profile.Id = Guid.NewGuid();
                    ids.Add(profile.Id);
                    _log.LogWarning("Profile file {File} reuses id {Id}; assigned new id {NewId}.", Path.GetFileName(file), old, profile.Id);
                    await WriteAtomicAsync(PathFor(profile.Id), ProfileJson.Serialize(profile), ct).ConfigureAwait(false);
                    TryDelete(file);
                }
                loaded.Add(profile);
            }

            if (loaded.Count == 0)
            {
                _log.LogInformation("No profiles found in {Directory}; creating editable copies of the built-in templates.", Directory);
                foreach (var template in _builtIns)
                {
                    var copy = ProfileCloner.Duplicate(template, template.Name);
                    await WriteAtomicAsync(PathFor(copy.Id), ProfileJson.Serialize(copy), ct).ConfigureAwait(false);
                    loaded.Add(copy);
                }
            }

            lock (_lock)
            {
                _user = loaded;
                Publish();
            }
            _log.LogInformation("Loaded {Count} profiles.", loaded.Count);
        }
        finally
        {
            _io.Release();
        }
        RaiseChanged();
    }

    /// <inheritdoc />
    public MappingProfile GetOrDefault(Guid? id)
    {
        var all = Profiles;
        if (id is { } wanted)
        {
            foreach (var p in all) if (p.Id == wanted) return p;
        }
        foreach (var p in all)
        {
            if (!p.IsBuiltIn && string.Equals(p.Name, BuiltInProfiles.KeyboardMouseName, StringComparison.OrdinalIgnoreCase)) return p;
        }
        foreach (var p in all) if (p.Id == BuiltInProfiles.KeyboardMouseId) return p;
        return BuiltInProfiles.KeyboardMouse();
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The profile is a built-in template.</exception>
    public async Task SaveAsync(MappingProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.IsBuiltIn || BuiltInProfiles.IsBuiltInId(profile.Id))
            throw new InvalidOperationException("Built-in templates can't be changed. Duplicate the template and edit the copy.");
        if (profile.Id == Guid.Empty) profile.Id = Guid.NewGuid();

        var copy = ProfileCloner.DeepClone(profile);
        copy.IsBuiltIn = false;
        var bytes = ProfileJson.Serialize(copy);

        await _io.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            await WriteAtomicAsync(PathFor(copy.Id), bytes, ct).ConfigureAwait(false);
            lock (_lock)
            {
                int i = _user.FindIndex(p => p.Id == copy.Id);
                var list = new List<MappingProfile>(_user);
                if (i >= 0) list[i] = copy;
                else list.Add(copy);
                _user = list;
                Publish();
            }
        }
        finally
        {
            _io.Release();
        }
        _log.LogInformation("Saved profile \"{Name}\" ({Id}).", copy.Name, copy.Id);
        RaiseChanged();
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The profile is a built-in template.</exception>
    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        if (BuiltInProfiles.IsBuiltInId(id)) throw new InvalidOperationException("Built-in templates can't be deleted.");
        bool removed;
        await _io.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = PathFor(id);
            if (File.Exists(path)) File.Delete(path);
            lock (_lock)
            {
                var list = new List<MappingProfile>(_user);
                removed = list.RemoveAll(p => p.Id == id) > 0;
                _user = list;
                Publish();
            }
        }
        finally
        {
            _io.Release();
        }
        if (removed)
        {
            _log.LogInformation("Deleted profile {Id}.", id);
            RaiseChanged();
        }
    }

    /// <inheritdoc />
    public MappingProfile Duplicate(MappingProfile profile, string newName) => ProfileCloner.Duplicate(profile, newName);

    /// <inheritdoc />
    /// <exception cref="InvalidDataException">The file is too large, not a profile, or has problems that can't be fixed.</exception>
    public async Task<MappingProfile> ImportAsync(string path, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("The profile file doesn't exist.", path);
        if (info.Length > MaxFileBytes) throw new InvalidDataException($"The file is too large to be a profile ({info.Length / 1024} KB, at most {MaxFileBytes / 1024} KB).");

        byte[] bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        if (bytes.Length > MaxFileBytes) throw new InvalidDataException("The file is too large to be a profile.");

        MappingProfile profile;
        try
        {
            profile = ProfileJson.Deserialize(bytes);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The file isn't a valid profile: " + ex.Message, ex);
        }

        if (string.IsNullOrWhiteSpace(profile.Name)) profile.Name = Path.GetFileNameWithoutExtension(path);
        if (profile.Name.Length > 100) profile.Name = profile.Name[..100];
        var fixes = ProfileValidator.Sanitize(profile);
        foreach (var fix in fixes) _log.LogInformation("Import of {File}: {Fix}", Path.GetFileName(path), fix);

        var problems = ProfileValidator.Validate(profile);
        if (problems.Count > 0) throw new InvalidDataException("The profile can't be imported:" + Environment.NewLine + string.Join(Environment.NewLine, problems));

        profile.IsBuiltIn = false;
        bool clash = profile.Id == Guid.Empty || BuiltInProfiles.IsBuiltInId(profile.Id);
        foreach (var p in Profiles) clash |= p.Id == profile.Id;
        if (clash) profile.Id = Guid.NewGuid();

        await SaveAsync(profile, ct).ConfigureAwait(false);
        return GetOrDefault(profile.Id);
    }

    /// <inheritdoc />
    /// <exception cref="KeyNotFoundException">No profile has that id.</exception>
    public async Task ExportAsync(Guid id, string path, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        MappingProfile? profile = null;
        foreach (var p in Profiles) if (p.Id == id) { profile = p; break; }
        if (profile is null) throw new KeyNotFoundException($"No profile with id {id}.");

        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
        await WriteAtomicAsync(full, ProfileJson.Serialize(profile), ct).ConfigureAwait(false);
        _log.LogInformation("Exported profile \"{Name}\" to {Path}.", profile.Name, full);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> Validate(MappingProfile profile) => ProfileValidator.Validate(profile);

    private void Publish()
    {
        _user.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));
        var all = new List<MappingProfile>(_user.Count + _builtIns.Count);
        all.AddRange(_user);
        all.AddRange(_builtIns);
        Volatile.Write(ref _all, all.AsReadOnly());
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "A ProfileStore.Changed handler threw.");
        }
    }

    private string PathFor(Guid id) => Path.Combine(Directory, id.ToString("D") + ".json");

    private async Task<MappingProfile?> TryReadAsync(string file, CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(file);
            if (info.Length > MaxFileBytes) throw new InvalidDataException($"File is larger than {MaxFileBytes / 1024} KB.");
            var bytes = await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
            var profile = ProfileJson.Deserialize(bytes);
            if (profile.Id == Guid.Empty) throw new InvalidDataException("Profile has no id.");
            if (string.IsNullOrWhiteSpace(profile.Name)) profile.Name = "Unnamed profile";
            profile.IsBuiltIn = false;
            return profile;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or NotSupportedException or ArgumentException)
        {
            _log.LogWarning(ex, "Profile file {File} is unreadable; renaming it to .corrupt and skipping it.", Path.GetFileName(file));
            QuarantineCorrupt(file);
            return null;
        }
        catch (IOException ex)
        {
            _log.LogWarning(ex, "Couldn't read profile file {File}; skipping it.", Path.GetFileName(file));
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            _log.LogWarning(ex, "No access to profile file {File}; skipping it.", Path.GetFileName(file));
            return null;
        }
    }

    private void QuarantineCorrupt(string file)
    {
        try
        {
            string target = file + ".corrupt";
            if (File.Exists(target)) target = $"{file}.{DateTime.UtcNow:yyyyMMddHHmmss}.corrupt";
            File.Move(file, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "Couldn't rename corrupt profile file {File}.", Path.GetFileName(file));
        }
    }

    private void CleanUpTempFiles()
    {
        try
        {
            foreach (var tmp in System.IO.Directory.EnumerateFiles(Directory, "*.tmp")) TryDelete(tmp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogDebug(ex, "Couldn't clean up temporary profile files.");
        }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Writes to a temporary file in the same folder, flushes it to disk, then replaces the target.</summary>
    internal static async Task WriteAtomicAsync(string path, byte[] bytes, CancellationToken ct)
    {
        string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }
}
