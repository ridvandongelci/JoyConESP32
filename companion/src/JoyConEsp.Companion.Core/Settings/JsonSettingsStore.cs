using System.Globalization;
using System.Text.Json;
using JoyConEsp.Companion.Core.IO;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoyConEsp.Companion.Core.Settings;

/// <summary>
/// Keeps <see cref="AppSettings"/> in settings.json. Saves are atomic; an unreadable file is
/// renamed to settings.corrupt-&lt;timestamp&gt;.json and defaults are used.
/// </summary>
/// <remarks>Thread-safe: loads, updates and saves are serialised. <see cref="Saved"/> is raised on the saving thread.</remarks>
public sealed class JsonSettingsStore : ISettingsStore
{
    private readonly string _path;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile AppSettings _current = new();

    /// <summary>Creates the store for <see cref="IAppPaths.SettingsFile"/>.</summary>
    public JsonSettingsStore(IAppPaths paths, ILogger<JsonSettingsStore>? logger = null)
        : this((paths ?? throw new ArgumentNullException(nameof(paths))).SettingsFile, logger)
    {
    }

    /// <summary>Creates the store for an explicit file.</summary>
    public JsonSettingsStore(string settingsFile, ILogger<JsonSettingsStore>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsFile);
        _path = Path.GetFullPath(settingsFile);
        _logger = logger ?? NullLogger<JsonSettingsStore>.Instance;
    }

    /// <summary>
    /// The live settings object. Defaults until <see cref="LoadAsync"/> runs. Prefer
    /// <see cref="UpdateAsync"/> for changes; if you change it directly, call <see cref="SaveAsync"/>.
    /// </summary>
    public AppSettings Current => _current;

    /// <summary>True when the last load found a corrupt file and fell back to defaults.</summary>
    public bool RecoveredFromCorruptFile { get; private set; }

    /// <inheritdoc />
    public event EventHandler? Saved;

    /// <inheritdoc />
    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RecoveredFromCorruptFile = false;
            if (!File.Exists(_path))
            {
                _logger.LogInformation("No settings file yet; using defaults");
                _current = new AppSettings();
                return;
            }

            try
            {
                byte[] bytes = await File.ReadAllBytesAsync(_path, ct).ConfigureAwait(false);
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(CompanionJson.StripBom(bytes), CompanionJson.Options);
                _current = Normalize(loaded ?? throw new JsonException("The settings file is empty."));
                _logger.LogDebug("Loaded settings from {Path}", _path);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
            {
                string backup = Path.Combine(
                    Path.GetDirectoryName(_path)!,
                    $"settings.corrupt-{DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.json");
                try
                {
                    File.Move(_path, backup, overwrite: true);
                }
                catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(moveEx, "Couldn't keep a copy of the corrupt settings file");
                }

                _logger.LogWarning(ex, "The settings file was unreadable; kept it as {Backup} and started with defaults", backup);
                _current = new AppSettings();
                RecoveredFromCorruptFile = true;
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <inheritdoc />
    public async Task UpdateAsync(Action<AppSettings> change, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            change(_current);
            await SaveLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }

        RaiseSaved();
    }

    /// <inheritdoc />
    public async Task SaveAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await SaveLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }

        RaiseSaved();
    }

    private async Task SaveLockedAsync(CancellationToken ct)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(_current, CompanionJson.Options);
        await AtomicFile.WriteAllBytesAsync(_path, json, ct).ConfigureAwait(false);
        _logger.LogDebug("Saved settings to {Path}", _path);
    }

    private void RaiseSaved()
    {
        try
        {
            Saved?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A Saved handler threw");
        }
    }

    private static AppSettings Normalize(AppSettings s)
    {
        // Older or hand-edited files may contain nulls where the app expects objects.
        s.Capture ??= new();
        return s;
    }
}
