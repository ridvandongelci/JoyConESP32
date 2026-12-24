using System.Collections.Concurrent;
using JoyConEsp.Companion.Settings;

namespace JoyConEsp.Companion.Core.Settings;

/// <summary>
/// Where the app keeps its files. Roaming data (settings, profiles, amiibo) lives in
/// %AppData%\ESPCon, machine-local data (logs, firmware downloads) in %LocalAppData%\ESPCon.
/// Directories are created the first time a property is read.
/// </summary>
public sealed class AppPaths : IAppPaths
{
    /// <summary>The folder name under %AppData% and %LocalAppData%.</summary>
    public const string AppFolderName = "ESPCon";

    /// <summary>The folder name used before the app was called ESPCon (up to 1.0.17).</summary>
    public const string LegacyAppFolderName = "JoyConESP";

    private static readonly ConcurrentDictionary<string, string> s_resolved = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentQueue<string> s_migrationNotes = new();

    private readonly Lazy<string> _data;
    private readonly Lazy<string> _local;
    private readonly Lazy<string> _profiles;
    private readonly Lazy<string> _amiibo;
    private readonly Lazy<string> _logs;
    private readonly Lazy<string> _firmware;

    /// <summary>Uses the standard Windows locations.</summary>
    public AppPaths()
        : this(
            ResolveAppFolder(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify)),
            ResolveAppFolder(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify)))
    {
    }

    /// <summary>What <see cref="ResolveAppFolder"/> did (moved or kept the old folder), for the log.</summary>
    public static IReadOnlyCollection<string> MigrationNotes => s_migrationNotes.ToArray();

    /// <summary>
    /// The app folder under <paramref name="baseDirectory"/> (%AppData% or %LocalAppData%): <c>ESPCon</c>.
    /// The first time, an existing <c>JoyConESP</c> folder from older versions is renamed to it, so settings,
    /// profiles and amiibo carry over. If that rename fails (a file is in use), the old folder is used as it
    /// is and the rename is tried again next start. The answer is the same for the whole process.
    /// </summary>
    public static string ResolveAppFolder(string baseDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        return s_resolved.GetOrAdd(Path.GetFullPath(baseDirectory), static dir =>
        {
            string current = Path.Combine(dir, AppFolderName);
            string legacy = Path.Combine(dir, LegacyAppFolderName);
            try
            {
                if (Directory.Exists(current) || !Directory.Exists(legacy))
                {
                    return current;
                }

                Directory.Move(legacy, current);
                s_migrationNotes.Enqueue($"Moved app data from {legacy} to {current}");
                return current;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                s_migrationNotes.Enqueue($"Couldn't move {legacy} to {current} ({ex.Message}); using {legacy} for now");
                return legacy;
            }
        });
    }

    /// <summary>Uses explicit roots (tests, portable installs).</summary>
    /// <param name="dataDirectory">Replaces %AppData%\ESPCon.</param>
    /// <param name="localDirectory">Replaces %LocalAppData%\ESPCon.</param>
    /// <param name="bundledFirmwareDirectory">Replaces the folder next to the executable; null for the default.</param>
    public AppPaths(string dataDirectory, string localDirectory, string? bundledFirmwareDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(localDirectory);
        string data = Path.GetFullPath(dataDirectory);
        string local = Path.GetFullPath(localDirectory);
        _data = Dir(data);
        _local = Dir(local);
        _profiles = Dir(Path.Combine(data, "profiles"));
        _amiibo = Dir(Path.Combine(data, "amiibo"));
        _logs = Dir(Path.Combine(local, "logs"));
        _firmware = Dir(Path.Combine(local, "firmware"));
        SettingsFile = Path.Combine(data, "settings.json");
        BundledFirmwareDirectory = bundledFirmwareDirectory ?? Path.Combine(AppContext.BaseDirectory, "firmware");
    }

    /// <inheritdoc />
    public string DataDirectory => _data.Value;

    /// <inheritdoc />
    public string ProfilesDirectory => _profiles.Value;

    /// <inheritdoc />
    public string AmiiboDirectory => _amiibo.Value;

    /// <summary>The settings file. Reading this doesn't create anything; saving creates the folder.</summary>
    public string SettingsFile { get; }

    /// <inheritdoc />
    public string LocalDirectory => _local.Value;

    /// <inheritdoc />
    public string LogDirectory => _logs.Value;

    /// <inheritdoc />
    public string FirmwareCacheDirectory => _firmware.Value;

    /// <summary>Firmware shipped with the app (not created; may not exist).</summary>
    public string BundledFirmwareDirectory { get; }

    private static Lazy<string> Dir(string path) => new(() =>
    {
        Directory.CreateDirectory(path);
        return path;
    }, LazyThreadSafetyMode.ExecutionAndPublication);
}
