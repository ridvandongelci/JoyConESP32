using JoyConEsp.Companion.Settings;

namespace JoyConEsp.Companion.Core.Settings;

/// <summary>
/// Where the app keeps its files. Roaming data (settings, profiles, amiibo) lives in
/// %AppData%\JoyConESP, machine-local data (logs, firmware downloads) in %LocalAppData%\JoyConESP.
/// Directories are created the first time a property is read.
/// </summary>
public sealed class AppPaths : IAppPaths
{
    /// <summary>The folder name under %AppData% and %LocalAppData%.</summary>
    public const string AppFolderName = "JoyConESP";

    private readonly Lazy<string> _data;
    private readonly Lazy<string> _local;
    private readonly Lazy<string> _profiles;
    private readonly Lazy<string> _amiibo;
    private readonly Lazy<string> _logs;
    private readonly Lazy<string> _firmware;

    /// <summary>Uses the standard Windows locations.</summary>
    public AppPaths()
        : this(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), AppFolderName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), AppFolderName))
    {
    }

    /// <summary>Uses explicit roots (tests, portable installs).</summary>
    /// <param name="dataDirectory">Replaces %AppData%\JoyConESP.</param>
    /// <param name="localDirectory">Replaces %LocalAppData%\JoyConESP.</param>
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
