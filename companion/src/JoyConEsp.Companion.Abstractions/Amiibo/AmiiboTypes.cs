namespace JoyConEsp.Companion.Amiibo;

/// <summary>What a dump file looks like (no keys needed: header fields only).</summary>
public sealed record AmiiboInfo
{
    public required int Size { get; init; }

    /// <summary>7-byte NTAG215 UID as 14 hex digits (bytes 0-2 and 4-7 of the dump).</summary>
    public required string UidHex { get; init; }

    /// <summary>The 8-byte character id (bytes 84-91, 0x54-0x5B) as 16 hex digits.</summary>
    public required string AmiiboIdHex { get; init; }

    /// <summary>The capability container F1 10 FF EE is at byte 12: a raw, usable dump.</summary>
    public required bool IsRawDump { get; init; }

    /// <summary>Looks like a decrypted amiitool dump (the CC sits at byte 4), which the Switch can't read.</summary>
    public required bool LooksDecrypted { get; init; }

    /// <summary>Usable on the board: a raw dump of 532..572 bytes.</summary>
    public bool IsValid => IsRawDump && !LooksDecrypted && Size is >= 532 and <= 572;

    /// <summary>Why it isn't valid, for the UI; null when <see cref="IsValid"/>.</summary>
    public string? Problem { get; init; }
}

/// <summary>An amiibo stored in the app's library.</summary>
public sealed class AmiiboEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";

    /// <summary>File name inside the library folder.</summary>
    public string FileName { get; set; } = "";

    public string UidHex { get; set; } = "";
    public string AmiiboIdHex { get; set; } = "";
    public DateTimeOffset ImportedUtc { get; set; }
    public DateTimeOffset? LastUsedUtc { get; set; }

    /// <summary>The last time a game wrote to it (synced back from the board).</summary>
    public DateTimeOffset? LastWrittenUtc { get; set; }

    public bool IsFavorite { get; set; }
    public string? Notes { get; set; }
}

public sealed record AmiiboImportResult
{
    public required string SourcePath { get; init; }
    public required bool Success { get; init; }
    public AmiiboEntry? Entry { get; init; }

    /// <summary>The same UID was already in the library; <see cref="Entry"/> is the existing one.</summary>
    public bool WasDuplicate { get; init; }

    public string? Error { get; init; }
}

/// <summary>The app's amiibo collection (%AppData%\JoyConESP\amiibo). Thread-safe.</summary>
public interface IAmiiboLibrary
{
    IReadOnlyList<AmiiboEntry> Entries { get; }
    event EventHandler? Changed;

    Task LoadAsync(CancellationToken ct = default);

    /// <summary>Checks the file (<see cref="AmiiboInfo"/>) and copies it into the library.</summary>
    Task<AmiiboImportResult> ImportAsync(string path, CancellationToken ct = default);

    Task<byte[]> ReadDataAsync(Guid id, CancellationToken ct = default);

    /// <summary>Replaces the image (a game wrote save data), keeping the last 5 versions as backups.</summary>
    Task UpdateDataAsync(Guid id, byte[] data, CancellationToken ct = default);

    Task RenameAsync(Guid id, string name, CancellationToken ct = default);
    Task SetFavoriteAsync(Guid id, bool favorite, CancellationToken ct = default);
    Task MarkUsedAsync(Guid id, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
    Task ExportAsync(Guid id, string destinationPath, CancellationToken ct = default);

    AmiiboEntry? FindByUid(string uidHex);

    /// <summary>Header check without importing.</summary>
    AmiiboInfo Inspect(ReadOnlySpan<byte> data);
}
