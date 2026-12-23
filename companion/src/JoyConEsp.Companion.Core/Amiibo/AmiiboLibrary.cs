using System.Globalization;
using System.Text;
using System.Text.Json;
using JoyConEsp.Companion.Amiibo;
using JoyConEsp.Companion.Core.IO;
using JoyConEsp.Companion.Core.Settings;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoyConEsp.Companion.Core.Amiibo;

/// <summary>
/// The app's amiibo collection: <c>library.json</c> plus one <c>&lt;id&gt;.bin</c> per amiibo in
/// <see cref="IAppPaths.AmiiboDirectory"/>. Updates keep the previous 5 images in <c>backups\</c>.
/// A missing or corrupt index is rebuilt from the .bin files.
/// </summary>
/// <remarks>
/// Thread-safe: every operation is serialised. <see cref="Entries"/> is an immutable snapshot
/// (copies; changing them does nothing). <see cref="Changed"/> is raised on the calling thread
/// after the change is on disk.
/// </remarks>
public sealed class AmiiboLibrary : IAmiiboLibrary
{
    /// <summary>Backups kept per amiibo.</summary>
    public const int BackupsToKeep = 5;

    private const string IndexFileName = "library.json";
    private const string BackupFolderName = "backups";
    private const long MaxImportFileSize = 4096;

    private readonly string _directory;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly List<AmiiboEntry> _entries = [];
    private volatile IReadOnlyList<AmiiboEntry> _snapshot = [];
    private bool _loaded;

    /// <summary>Creates the library in <see cref="IAppPaths.AmiiboDirectory"/>.</summary>
    public AmiiboLibrary(IAppPaths paths, ILogger<AmiiboLibrary>? logger = null)
        : this((paths ?? throw new ArgumentNullException(nameof(paths))).AmiiboDirectory, logger)
    {
    }

    /// <summary>Creates the library in an explicit folder.</summary>
    public AmiiboLibrary(string directory, ILogger<AmiiboLibrary>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        _logger = logger ?? NullLogger<AmiiboLibrary>.Instance;
    }

    /// <summary>The library folder.</summary>
    public string Directory => _directory;

    /// <inheritdoc />
    public IReadOnlyList<AmiiboEntry> Entries => _snapshot;

    /// <inheritdoc />
    public event EventHandler? Changed;

    private string IndexPath => Path.Combine(_directory, IndexFileName);

    private string BackupDirectory => Path.Combine(_directory, BackupFolderName);

    /// <inheritdoc />
    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await LoadLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }

        RaiseChanged();
    }

    /// <inheritdoc />
    public AmiiboInfo Inspect(ReadOnlySpan<byte> data) => AmiiboParser.Inspect(data);

    /// <inheritdoc />
    public AmiiboEntry? FindByUid(string uidHex)
    {
        string uid = AmiiboParser.NormalizeUid(uidHex);
        return uid.Length == 0 ? null : _snapshot.FirstOrDefault(e => e.UidHex == uid);
    }

    /// <inheritdoc />
    public async Task<AmiiboImportResult> ImportAsync(string path, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        byte[] data;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return Failed(path, "The file doesn't exist.");
            }

            if (info.Length > MaxImportFileSize)
            {
                return Failed(path, $"Wrong size: an amiibo dump is {AmiiboParser.StandardSize} bytes (this file has {info.Length:N0}).");
            }

            data = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failed(path, $"The file couldn't be read: {ex.Message}");
        }

        AmiiboInfo inspected = AmiiboParser.Inspect(data);
        if (!inspected.IsValid)
        {
            return Failed(path, inspected.Problem ?? "This isn't a usable amiibo dump.");
        }

        AmiiboEntry? created = null;
        AmiiboEntry? duplicate = null;
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedLockedAsync(ct).ConfigureAwait(false);
            duplicate = _entries.FirstOrDefault(e => e.UidHex == inspected.UidHex);
            if (duplicate is null)
            {
                var entry = new AmiiboEntry
                {
                    Id = Guid.NewGuid(),
                    Name = DefaultName(path),
                    UidHex = inspected.UidHex,
                    AmiiboIdHex = inspected.AmiiboIdHex,
                    ImportedUtc = DateTimeOffset.UtcNow,
                };
                entry.FileName = $"{entry.Id:N}.bin";
                await AtomicFile.WriteAllBytesAsync(Path.Combine(_directory, entry.FileName), data, ct).ConfigureAwait(false);
                _entries.Add(entry);
                try
                {
                    await SaveIndexLockedAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    _entries.Remove(entry);
                    AtomicFile.TryDelete(Path.Combine(_directory, entry.FileName));
                    throw;
                }

                PublishLocked();
                created = Clone(entry);
                _logger.LogInformation("Imported amiibo {Name} ({Uid}) from {Path}", entry.Name, entry.UidHex, path);
            }
            else
            {
                duplicate = Clone(duplicate);
            }
        }
        finally
        {
            _lock.Release();
        }

        if (duplicate is not null)
        {
            return new AmiiboImportResult
            {
                SourcePath = path,
                Success = false,
                WasDuplicate = true,
                Entry = duplicate,
                Error = $"Already in your library as “{duplicate.Name}”.",
            };
        }

        RaiseChanged();
        return new AmiiboImportResult { SourcePath = path, Success = true, Entry = created };
    }

    /// <inheritdoc />
    public async Task<byte[]> ReadDataAsync(Guid id, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedLockedAsync(ct).ConfigureAwait(false);
            AmiiboEntry entry = GetLocked(id);
            try
            {
                return await File.ReadAllBytesAsync(Path.Combine(_directory, entry.FileName), ct).ConfigureAwait(false);
            }
            catch (FileNotFoundException ex)
            {
                throw new FileNotFoundException($"The file for “{entry.Name}” is missing from the library folder.", entry.FileName, ex);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <inheritdoc />
    public async Task UpdateDataAsync(Guid id, byte[] data, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length is < AmiiboParser.MinSize or > AmiiboParser.MaxSize)
        {
            throw new ArgumentException($"Wrong size: an amiibo dump is {AmiiboParser.StandardSize} bytes.", nameof(data));
        }

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedLockedAsync(ct).ConfigureAwait(false);
            AmiiboEntry entry = GetLocked(id);
            string file = Path.Combine(_directory, entry.FileName);
            if (File.Exists(file))
            {
                byte[] current = await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
                if (current.AsSpan().SequenceEqual(data))
                {
                    return; // nothing changed
                }

                System.IO.Directory.CreateDirectory(BackupDirectory);
                string stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfffffff'Z'", CultureInfo.InvariantCulture);
                await AtomicFile.WriteAllBytesAsync(Path.Combine(BackupDirectory, $"{entry.Id:N}-{stamp}.bin"), current, ct).ConfigureAwait(false);
                TrimBackupsLocked(entry.Id);
            }

            await AtomicFile.WriteAllBytesAsync(file, data, ct).ConfigureAwait(false);
            AmiiboInfo info = AmiiboParser.Inspect(data);
            if (info.UidHex.Length > 0 && info.UidHex != entry.UidHex)
            {
                _logger.LogWarning("The new image for {Name} has a different UID ({Old} → {New})", entry.Name, entry.UidHex, info.UidHex);
                entry.UidHex = info.UidHex;
            }

            entry.LastWrittenUtc = DateTimeOffset.UtcNow;
            await SaveIndexLockedAsync(ct).ConfigureAwait(false);
            PublishLocked();
            _logger.LogInformation("Saved game data for amiibo {Name}", entry.Name);
        }
        finally
        {
            _lock.Release();
        }

        RaiseChanged();
    }

    /// <summary>Backup files for <paramref name="id"/>, newest first.</summary>
    public IReadOnlyList<string> GetBackups(Guid id)
    {
        if (!System.IO.Directory.Exists(BackupDirectory))
        {
            return [];
        }

        return System.IO.Directory.GetFiles(BackupDirectory, $"{id:N}-*.bin")
            .OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal)
            .ToList();
    }

    /// <inheritdoc />
    public Task RenameAsync(Guid id, string name, CancellationToken ct = default)
    {
        string clean = CleanName(name);
        if (clean.Length == 0)
        {
            throw new ArgumentException("The name can't be empty.", nameof(name));
        }

        return MutateAsync(id, e => e.Name = clean, ct);
    }

    /// <inheritdoc />
    public Task SetFavoriteAsync(Guid id, bool favorite, CancellationToken ct = default) =>
        MutateAsync(id, e => e.IsFavorite = favorite, ct);

    /// <inheritdoc />
    public Task MarkUsedAsync(Guid id, CancellationToken ct = default) =>
        MutateAsync(id, e => e.LastUsedUtc = DateTimeOffset.UtcNow, ct);

    /// <summary>Sets the free-text notes of an entry (null clears them).</summary>
    public Task SetNotesAsync(Guid id, string? notes, CancellationToken ct = default) =>
        MutateAsync(id, e => e.Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim(), ct);

    /// <inheritdoc />
    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedLockedAsync(ct).ConfigureAwait(false);
            AmiiboEntry entry = GetLocked(id);
            _entries.Remove(entry);
            await SaveIndexLockedAsync(ct).ConfigureAwait(false);
            AtomicFile.TryDelete(Path.Combine(_directory, entry.FileName));
            foreach (string backup in GetBackups(id))
            {
                AtomicFile.TryDelete(backup);
            }

            PublishLocked();
            _logger.LogInformation("Deleted amiibo {Name}", entry.Name);
        }
        finally
        {
            _lock.Release();
        }

        RaiseChanged();
    }

    /// <inheritdoc />
    public async Task ExportAsync(Guid id, string destinationPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        byte[] data = await ReadDataAsync(id, ct).ConfigureAwait(false);
        await AtomicFile.WriteAllBytesAsync(destinationPath, data, ct).ConfigureAwait(false);
    }

    // ---- Internals ------------------------------------------------------------------------------

    private async Task MutateAsync(Guid id, Action<AmiiboEntry> change, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedLockedAsync(ct).ConfigureAwait(false);
            change(GetLocked(id));
            await SaveIndexLockedAsync(ct).ConfigureAwait(false);
            PublishLocked();
        }
        finally
        {
            _lock.Release();
        }

        RaiseChanged();
    }

    private AmiiboEntry GetLocked(Guid id) =>
        _entries.FirstOrDefault(e => e.Id == id) ?? throw new KeyNotFoundException("That amiibo isn't in the library any more.");

    private async Task EnsureLoadedLockedAsync(CancellationToken ct)
    {
        if (!_loaded)
        {
            await LoadLockedAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task LoadLockedAsync(CancellationToken ct)
    {
        System.IO.Directory.CreateDirectory(_directory);
        List<AmiiboEntry>? fromIndex = null;
        bool indexNeedsSave = false;
        if (File.Exists(IndexPath))
        {
            try
            {
                byte[] json = await File.ReadAllBytesAsync(IndexPath, ct).ConfigureAwait(false);
                fromIndex = JsonSerializer.Deserialize<LibraryIndex>(CompanionJson.StripBom(json), CompanionJson.Options)?.Entries
                    ?? throw new JsonException("The index is empty.");
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                string backup = Path.Combine(_directory, $"library.corrupt-{DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.json");
                try
                {
                    File.Move(IndexPath, backup, overwrite: true);
                }
                catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException)
                {
                    _logger.LogDebug(moveEx, "Couldn't keep the corrupt index");
                }

                _logger.LogWarning(ex, "The amiibo index was unreadable; rebuilding it from the files");
            }
        }

        _entries.Clear();
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (AmiiboEntry e in fromIndex ?? [])
        {
            if (e is null || string.IsNullOrWhiteSpace(e.FileName) || e.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                indexNeedsSave = true;
                continue;
            }

            if (!File.Exists(Path.Combine(_directory, e.FileName)))
            {
                _logger.LogWarning("Amiibo {Name}: file {File} is missing; removing it from the library", e.Name, e.FileName);
                indexNeedsSave = true;
                continue;
            }

            if (_entries.Any(x => x.Id == e.Id))
            {
                e.Id = Guid.NewGuid();
                indexNeedsSave = true;
            }

            e.UidHex = AmiiboParser.NormalizeUid(e.UidHex);
            known.Add(e.FileName);
            _entries.Add(e);
        }

        // Files without an index entry (corrupt or missing index, or copied in by hand).
        foreach (string file in System.IO.Directory.EnumerateFiles(_directory, "*.bin", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(file);
            if (known.Contains(name))
            {
                continue;
            }

            byte[] data;
            try
            {
                if (new FileInfo(file).Length > MaxImportFileSize)
                {
                    continue;
                }

                data = await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Skipping {File}", file);
                continue;
            }

            AmiiboInfo info = AmiiboParser.Inspect(data);
            if (!info.IsValid)
            {
                continue;
            }

            Guid id = Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out Guid parsed) && _entries.All(e => e.Id != parsed)
                ? parsed
                : Guid.NewGuid();
            var entry = new AmiiboEntry
            {
                Id = id,
                Name = Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _) ? $"Amiibo {info.AmiiboIdHex}" : DefaultName(name),
                FileName = name,
                UidHex = info.UidHex,
                AmiiboIdHex = info.AmiiboIdHex,
                ImportedUtc = new DateTimeOffset(File.GetCreationTimeUtc(file), TimeSpan.Zero),
            };
            _entries.Add(entry);
            indexNeedsSave = true;
            _logger.LogInformation("Recovered amiibo file {File} into the library", name);
        }

        _loaded = true;
        if (indexNeedsSave || !File.Exists(IndexPath))
        {
            await SaveIndexLockedAsync(ct).ConfigureAwait(false);
        }

        PublishLocked();
    }

    private async Task SaveIndexLockedAsync(CancellationToken ct)
    {
        var index = new LibraryIndex { SchemaVersion = 1, Entries = _entries };
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(index, CompanionJson.Options);
        await AtomicFile.WriteAllBytesAsync(IndexPath, json, ct).ConfigureAwait(false);
    }

    private void TrimBackupsLocked(Guid id)
    {
        foreach (string old in GetBackups(id).Skip(BackupsToKeep))
        {
            AtomicFile.TryDelete(old);
        }
    }

    private void PublishLocked() => _snapshot = _entries.Select(Clone).ToList().AsReadOnly();

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An amiibo library Changed handler threw");
        }
    }

    private static AmiiboImportResult Failed(string path, string error) =>
        new() { SourcePath = path, Success = false, Error = error };

    private static AmiiboEntry Clone(AmiiboEntry e) => new()
    {
        Id = e.Id,
        Name = e.Name,
        FileName = e.FileName,
        UidHex = e.UidHex,
        AmiiboIdHex = e.AmiiboIdHex,
        ImportedUtc = e.ImportedUtc,
        LastUsedUtc = e.LastUsedUtc,
        LastWrittenUtc = e.LastWrittenUtc,
        IsFavorite = e.IsFavorite,
        Notes = e.Notes,
    };

    /// <summary>"Zelda_-_Link (1).bin" → "Zelda - Link (1)".</summary>
    internal static string DefaultName(string path)
    {
        string name = CleanName(Path.GetFileNameWithoutExtension(path).Replace('_', ' '));
        return name.Length == 0 ? "Amiibo" : name;
    }

    private static string CleanName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "";
        }

        var sb = new StringBuilder(name.Length);
        bool space = false;
        foreach (char c in name.Trim())
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                if (!space && sb.Length > 0)
                {
                    sb.Append(' ');
                }

                space = true;
                continue;
            }

            sb.Append(c);
            space = false;
        }

        string result = sb.ToString().Trim();
        return result.Length > 80 ? result[..80].TrimEnd() : result;
    }

    private sealed class LibraryIndex
    {
        public int SchemaVersion { get; set; } = 1;

        public List<AmiiboEntry> Entries { get; set; } = [];
    }
}
