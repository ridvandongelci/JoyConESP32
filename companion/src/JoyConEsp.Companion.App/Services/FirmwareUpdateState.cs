using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Firmware;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.App.Services;

/// <summary>
/// Is newer firmware available for the connected board? Compares the installed
/// version with the best local package (bundled or downloaded) and, when online
/// checks are allowed, the signed feed. Only ever offers; never installs by itself.
/// </summary>
public sealed class FirmwareUpdateState
{
    private readonly IFirmwareService _firmware;
    private readonly IDongleManager _dongle;
    private readonly ISettingsStore _settings;
    private readonly ILogger<FirmwareUpdateState> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public FirmwareUpdateState(IFirmwareService firmware, IDongleManager dongle, ISettingsStore settings, ILogger<FirmwareUpdateState> log)
    {
        _firmware = firmware;
        _dongle = dongle;
        _settings = settings;
        _log = log;
        _dongle.StateChanged += (_, _) => Refresh();
    }

    public event EventHandler? Changed;

    public string? InstalledVersion => _dongle.Info?.FirmwareVersion;

    public FirmwarePackage? LocalPackage { get; private set; }

    public FirmwareRelease? OnlineRelease { get; private set; }

    public DateTimeOffset? LastOnlineCheck { get; private set; }

    /// <summary>The newest version available (local or online) that is newer than the board's.</summary>
    public string? AvailableVersion { get; private set; }

    public bool UpdateAvailable => AvailableVersion is not null;

    /// <summary>The user chose "Skip this version" for <see cref="AvailableVersion"/>.</summary>
    public bool IsSkipped => AvailableVersion is not null && AvailableVersion == _settings.Current.SkippedFirmwareVersion;

    public void Refresh()
    {
        try
        {
            LocalPackage = _firmware.GetBestLocalPackage();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not read local firmware packages");
            LocalPackage = null;
        }

        string? installed = InstalledVersion;
        string? best = null;
        if (installed is not null && _dongle.State == DongleState.Connected)
        {
            if (LocalPackage is not null && _firmware.IsNewer(LocalPackage.Version, installed)) best = LocalPackage.Version;
            if (OnlineRelease is not null && _firmware.IsNewer(OnlineRelease.Version, best ?? installed)) best = OnlineRelease.Version;
        }

        AvailableVersion = best;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Checks the online feed. Quietly returns null when offline.</summary>
    public async Task<FirmwareRelease?> CheckOnlineAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            OnlineRelease = await _firmware.CheckForUpdateAsync(_settings.Current.UpdateChannel, ct).ConfigureAwait(false);
            LastOnlineCheck = DateTimeOffset.Now;
            _log.LogInformation("Firmware feed: newest {Version}", OnlineRelease?.Version ?? "none");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogInformation(ex, "Firmware feed check failed");
        }
        finally
        {
            _gate.Release();
        }
        Refresh();
        return OnlineRelease;
    }

    /// <summary>
    /// Downloads <see cref="OnlineRelease"/> into the firmware cache when it's newer than every local
    /// package, so it's still available the next time the feed can't be reached. Failures are logged;
    /// the newest downloaded or bundled package stays in use.
    /// </summary>
    public async Task PrefetchAsync(CancellationToken ct = default)
    {
        var release = OnlineRelease;
        if (release is null)
        {
            return;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var local = _firmware.GetBestLocalPackage();
            if (local is not null && !_firmware.IsNewer(release.Version, local.Version))
            {
                return;
            }

            _log.LogInformation("Downloading firmware {Version} so it's available offline", release.Version);
            LocalPackage = await _firmware.DownloadAsync(release, null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("Couldn't download firmware {Version} in the background ({Message}); using {Local}",
                release.Version, ex.Message, LocalPackage?.Version ?? "no local firmware");
        }
        finally
        {
            _gate.Release();
        }
        Refresh();
    }

    /// <summary>The package to install for an update: downloads the online release if it's the newest.</summary>
    public async Task<FirmwarePackage> GetPackageForUpdateAsync(IProgress<double>? progress, CancellationToken ct)
    {
        var local = LocalPackage ?? _firmware.GetBestLocalPackage();
        if (OnlineRelease is not null && (local is null || _firmware.IsNewer(OnlineRelease.Version, local.Version)))
        {
            var pkg = await _firmware.DownloadAsync(OnlineRelease, progress, ct).ConfigureAwait(false);
            LocalPackage = pkg;
            return pkg;
        }
        return local ?? throw new UserFacingException("No firmware package is available. Check your internet connection, or reinstall the app.");
    }
}
