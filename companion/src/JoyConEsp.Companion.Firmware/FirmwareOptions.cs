using System.Reflection;

namespace JoyConEsp.Companion.Firmware;

/// <summary>
/// Settings for the firmware library. Register one instance (the defaults suit the app);
/// tests override <see cref="AppVersion"/> and friends.
/// </summary>
public sealed class FirmwareOptions
{
    /// <summary>Companion protocol versions (docs/PROTOCOL.md) this app can talk to.</summary>
    public static IReadOnlyList<int> DefaultSupportedProtocols { get; } = [1];

    /// <summary>
    /// The running app's version, used for <c>minAppVersion</c> checks. Null means "read it from
    /// the entry assembly's informational version" (see <see cref="AppVersionInfo"/>).
    /// </summary>
    public string? AppVersion { get; set; }

    /// <summary>Companion protocol versions this app supports. Packages and feed entries for others are refused.</summary>
    public IReadOnlyList<int> SupportedProtocols { get; set; } = DefaultSupportedProtocols;

    /// <summary>
    /// Feed URL used when <c>AppSettings.FirmwareFeedUrl</c> is empty. Defaults to
    /// <see cref="Updates.UpdateEndpoints.FirmwareFeedUrl"/>.
    /// </summary>
    public string DefaultFeedUrl { get; set; } = Updates.UpdateEndpoints.FirmwareFeedUrl;

    /// <summary>How long <see cref="IFirmwareService.InstallAsync"/> waits for the new firmware to answer after flashing.</summary>
    public TimeSpan FirmwareStartTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>How many downloaded packages to keep in the cache (the newest ones).</summary>
    public int CachedPackagesToKeep { get; set; } = 2;

    /// <summary>The effective app version: <see cref="AppVersion"/> or the entry assembly's version.</summary>
    public SemVersion GetAppVersion()
    {
        if (!string.IsNullOrWhiteSpace(AppVersion))
        {
            return SemVersion.Parse(AppVersion);
        }

        return AppVersionInfo.Current;
    }
}

/// <summary>Reads the running app's version.</summary>
public static class AppVersionInfo
{
    private static readonly Lazy<SemVersion> CurrentLazy = new(() => FromAssembly(Assembly.GetEntryAssembly()));

    /// <summary>
    /// The entry assembly's <see cref="AssemblyInformationalVersionAttribute"/> without the
    /// "+commit" suffix, or 0.0.0 if it can't be read or isn't SemVer.
    /// </summary>
    public static SemVersion Current => CurrentLazy.Value;

    /// <summary>Reads the informational version of <paramref name="assembly"/> (stripping "+commit").</summary>
    public static SemVersion FromAssembly(Assembly? assembly)
    {
        var info = assembly?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+', StringComparison.Ordinal);
            var text = plus >= 0 ? info[..plus] : info;
            if (SemVersion.TryParse(text, out var v))
            {
                return v;
            }
        }

        var ver = assembly?.GetName().Version;
        return ver is null ? new SemVersion(0, 0, 0) : new SemVersion(Math.Max(0, ver.Major), Math.Max(0, ver.Minor), Math.Max(0, ver.Build));
    }
}
