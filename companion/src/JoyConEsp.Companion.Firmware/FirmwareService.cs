using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Firmware.Packaging;
using JoyConEsp.Companion.Firmware.Updates;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoyConEsp.Companion.Firmware;

/// <summary>
/// <see cref="IFirmwareService"/>: bundled, cached and user-supplied packages, the update feed,
/// and installing through <see cref="IDongleManager.RunWithPortAsync{T}"/>. Thread-safe.
/// </summary>
public sealed class FirmwareService : IFirmwareService
{
    private readonly IAppPaths _paths;
    private readonly IFirmwareFlasher _flasher;
    private readonly FirmwarePackageReader _reader;
    private readonly FirmwareFeedClient _feed;
    private readonly FirmwareOptions _options;
    private readonly ISettingsStore? _settings;
    private readonly Func<IDongleManager?> _dongleManager;
    private readonly ILogger<FirmwareService> _logger;
    private readonly Lazy<FirmwarePackage?> _bundled;
    private readonly Dictionary<string, (DateTime Stamp, long Length, FirmwarePackage? Package)> _cacheIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _cacheLock = new();

    /// <summary>Creates the service.</summary>
    /// <param name="paths">Where bundled and downloaded packages live.</param>
    /// <param name="flasher">The ROM flasher.</param>
    /// <param name="reader">Package verification.</param>
    /// <param name="feed">The update feed client.</param>
    /// <param name="options">Library options (app version, protocols, timeouts).</param>
    /// <param name="settings">App settings (feed URL override); optional.</param>
    /// <param name="dongleManager">
    /// Resolves the dongle manager lazily (avoids a DI cycle). When it returns null, installs open the
    /// port directly and don't wait for the firmware to answer (tests, tools).
    /// </param>
    /// <param name="logger">Logger.</param>
    public FirmwareService(
        IAppPaths paths,
        IFirmwareFlasher flasher,
        FirmwarePackageReader reader,
        FirmwareFeedClient feed,
        FirmwareOptions options,
        ISettingsStore? settings = null,
        Func<IDongleManager?>? dongleManager = null,
        ILogger<FirmwareService>? logger = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _flasher = flasher ?? throw new ArgumentNullException(nameof(flasher));
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _feed = feed ?? throw new ArgumentNullException(nameof(feed));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _settings = settings;
        _dongleManager = dongleManager ?? (() => null);
        _logger = logger ?? NullLogger<FirmwareService>.Instance;
        _bundled = new Lazy<FirmwarePackage?>(LoadBundled, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>The feed URL in effect: the settings override if set, otherwise the default.</summary>
    public string FeedUrl
    {
        get
        {
            var custom = _settings?.Current.FirmwareFeedUrl;
            return string.IsNullOrWhiteSpace(custom) ? _options.DefaultFeedUrl : custom.Trim();
        }
    }

    /// <inheritdoc />
    public FirmwarePackage? GetBundledPackage() => _bundled.Value;

    /// <inheritdoc />
    public FirmwarePackage OpenPackage(string path, bool allowUntrusted = false) => _reader.Read(path, allowUntrusted);

    /// <inheritdoc />
    public async Task<FirmwareRelease?> CheckForUpdateAsync(UpdateChannel channel, CancellationToken ct)
    {
        try
        {
            return await _feed.CheckForUpdateAsync(FeedUrl, channel, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Contract: checking never throws for network or feed trouble.
            _logger.LogWarning(ex, "Firmware update check failed");
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<FirmwarePackage> DownloadAsync(FirmwareRelease release, IProgress<double>? progress, CancellationToken ct)
    {
        var package = await _feed.DownloadAsync(release, _paths.FirmwareCacheDirectory, progress, ct).ConfigureAwait(false);
        lock (_cacheLock)
        {
            _cacheIndex.Remove(package.SourcePath);
        }

        PruneCache(package.SourcePath);
        return package;
    }

    /// <inheritdoc />
    public FirmwarePackage? GetBestLocalPackage()
    {
        var best = GetBundledPackage();
        foreach (var cached in GetCachedPackages())
        {
            if (best is null || SemVersion.Parse(cached.Version) > SemVersion.Parse(best.Version))
            {
                best = cached;
            }
        }

        return best;
    }

    /// <summary>Every verified package in the download cache, newest first. Invalid files are logged and skipped.</summary>
    public IReadOnlyList<FirmwarePackage> GetCachedPackages()
    {
        var dir = _paths.FirmwareCacheDirectory;
        if (!Directory.Exists(dir))
        {
            return [];
        }

        var result = new List<FirmwarePackage>();
        lock (_cacheLock)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in SafeEnumerate(dir))
            {
                seen.Add(file);
                FileInfo info;
                try
                {
                    info = new FileInfo(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                if (_cacheIndex.TryGetValue(file, out var entry) && entry.Stamp == info.LastWriteTimeUtc && entry.Length == info.Length)
                {
                    if (entry.Package is not null)
                    {
                        result.Add(entry.Package);
                    }

                    continue;
                }

                FirmwarePackage? package = null;
                try
                {
                    package = _reader.Read(file);
                }
                catch (FirmwarePackageException ex)
                {
                    _logger.LogWarning("Ignoring cached firmware {File}: {Reason}: {Message}", Path.GetFileName(file), ex.Reason, ex.Message);
                }

                _cacheIndex[file] = (info.LastWriteTimeUtc, info.Length, package);
                if (package is not null)
                {
                    result.Add(package);
                }
            }

            foreach (var stale in _cacheIndex.Keys.Where(k => !seen.Contains(k)).ToList())
            {
                _cacheIndex.Remove(stale);
            }
        }

        return result.OrderByDescending(p => SemVersion.Parse(p.Version)).ToList();
    }

    /// <inheritdoc />
    public bool IsNewer(string candidate, string installed)
    {
        if (!SemVersion.TryParse(candidate, out var c))
        {
            return false;
        }

        // Anything valid is newer than an unknown or unparsable installed version (e.g. "9158e39-dirty").
        return !SemVersion.TryParse(installed, out var i) || c > i;
    }

    /// <inheritdoc />
    public async Task InstallAsync(SerialDeviceCandidate device, FirmwarePackage package, IProgress<FlashProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(package);
        _logger.LogInformation("Installing firmware {Version} on {Device} (trusted key: {Trusted})", package.Version, device, package.IsTrusted);

        // The flasher reports 0..1; keep the last 5 % for waiting for the new firmware.
        // The caller's IProgress does its own thread marshalling, so forward synchronously.
        var forward = progress is null ? null : new SynchronousProgress<FlashProgress>(p =>
        {
            if (p.Stage != FlashStage.Done)
            {
                progress.Report(p with { Fraction = p.Fraction * 0.95 });
            }
        });

        var manager = _dongleManager();
        if (manager is null)
        {
            await _flasher.FlashAsync(device.PortName, package, forward, ct).ConfigureAwait(false);
            progress?.Report(new FlashProgress(FlashStage.Done, 1, "Firmware installed."));
            return;
        }

        // Subscribe before flashing so we can't miss the reconnect.
        var expected = SemVersion.Parse(package.Version);
        var connected = new TaskCompletionSource<DeviceInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var flashed = false;

        void Check()
        {
            if (!Volatile.Read(ref flashed))
            {
                return;
            }

            if (manager.State == DongleState.Connected && manager.Info is { } info)
            {
                connected.TrySetResult(info);
            }
        }

        void OnStateChanged(object? sender, EventArgs e) => Check();

        manager.StateChanged += OnStateChanged;
        try
        {
            await manager.RunWithPortAsync(
                device,
                async (port, token) =>
                {
                    await _flasher.FlashAsync(port, package, forward, token).ConfigureAwait(false);
                    return true;
                },
                ct).ConfigureAwait(false);

            Volatile.Write(ref flashed, true);
            progress?.Report(new FlashProgress(FlashStage.WaitingForFirmware, 0.96, "Waiting for the new firmware to start…"));
            Check();

            DeviceInfo info;
            try
            {
                info = await connected.Task.WaitAsync(_options.FirmwareStartTimeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Firmware {Version} was written but the board didn't reconnect within {Timeout}", package.Version, _options.FirmwareStartTimeout);
                throw new DeviceException(
                    DeviceErrorKind.Timeout,
                    "The firmware was written and verified, but the board didn't answer afterwards. Unplug the board, plug it back in, and it should start normally.");
            }

            if (!SemVersion.TryParse(info.FirmwareVersion, out var running) || running != expected)
            {
                _logger.LogError("After installing {Expected} the board reports firmware {Actual}", package.Version, info.FirmwareVersion);
                throw new DeviceException(
                    DeviceErrorKind.VerifyFailed,
                    $"The board restarted with firmware {info.FirmwareVersion} instead of {package.Version}. Try installing again.");
            }

            _logger.LogInformation("Firmware {Version} is running on {Address}", info.FirmwareVersion, info.BluetoothAddress);
            progress?.Report(new FlashProgress(FlashStage.Done, 1, $"Firmware {package.Version} installed."));
        }
        finally
        {
            manager.StateChanged -= OnStateChanged;
        }
    }

    private FirmwarePackage? LoadBundled()
    {
        var dir = _paths.BundledFirmwareDirectory;
        if (!Directory.Exists(dir))
        {
            _logger.LogWarning("Bundled firmware folder {Dir} doesn't exist", dir);
            return null;
        }

        FirmwarePackage? best = null;
        foreach (var file in SafeEnumerate(dir))
        {
            try
            {
                var p = _reader.Read(file);
                if (best is null || SemVersion.Parse(p.Version) > SemVersion.Parse(best.Version))
                {
                    best = p;
                }
            }
            catch (FirmwarePackageException ex)
            {
                _logger.LogError("Ignoring bundled firmware {File}: {Reason}: {Message}", Path.GetFileName(file), ex.Reason, ex.Message);
            }
        }

        if (best is null)
        {
            _logger.LogWarning("No valid bundled firmware in {Dir}", dir);
        }
        else
        {
            _logger.LogInformation("Bundled firmware: {Version} ({File})", best.Version, Path.GetFileName(best.SourcePath));
        }

        return best;
    }

    private void PruneCache(string keepPath)
    {
        var keep = Math.Max(1, _options.CachedPackagesToKeep);
        var packages = GetCachedPackages();
        var bundled = GetBundledPackage();
        foreach (var old in packages.Skip(keep))
        {
            if (string.Equals(old.SourcePath, keepPath, StringComparison.OrdinalIgnoreCase) ||
                (bundled is not null && string.Equals(old.SourcePath, bundled.SourcePath, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            try
            {
                File.Delete(old.SourcePath);
                _logger.LogInformation("Removed old cached firmware {File}", Path.GetFileName(old.SourcePath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Couldn't remove {File}", old.SourcePath);
            }
        }
    }

    private IEnumerable<string> SafeEnumerate(string dir)
    {
        try
        {
            return Directory.GetFiles(dir, "*" + FirmwarePackageReader.Extension).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Couldn't list {Dir}", dir);
            return [];
        }
    }

    /// <summary>Invokes the handler on the reporting thread (no SynchronizationContext hop), preserving order.</summary>
    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
