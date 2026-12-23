using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JoyConEsp.Companion.Firmware.Packaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoyConEsp.Companion.Firmware.Updates;

/// <summary>
/// Reads the signed firmware feed and downloads packages from it (docs/FIRMWARE-PACKAGE.md,
/// "Update feed"). HTTPS only. Checking never throws for network trouble (it logs and returns null);
/// downloading throws <see cref="FirmwarePackageException"/>. Thread-safe.
/// </summary>
public sealed class FirmwareFeedClient
{
    /// <summary>Largest feed accepted.</summary>
    public const int MaxFeedSize = 1024 * 1024;

    private static readonly TimeSpan FeedTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DownloadStallTimeout = TimeSpan.FromSeconds(60);
    private static readonly Lazy<HttpClient> SharedClient = new(CreateDefaultClient);

    private readonly TrustedKeys _keys;
    private readonly FirmwarePackageReader _reader;
    private readonly FirmwareOptions _options;
    private readonly ILogger _logger;
    private readonly HttpClient _http;

    /// <summary>Creates a client. Without <paramref name="httpClient"/> a shared HTTPS client (30 s connect timeout) is used.</summary>
    public FirmwareFeedClient(TrustedKeys keys, FirmwarePackageReader reader, FirmwareOptions options, ILogger<FirmwareFeedClient>? logger = null, HttpClient? httpClient = null)
    {
        _keys = keys ?? throw new ArgumentNullException(nameof(keys));
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _http = httpClient ?? SharedClient.Value;
    }

    /// <summary>
    /// Downloads and verifies the feed, then returns the newest release for <paramref name="channel"/>
    /// that this app can install, or null (no update, offline, or a bad feed — logged as a warning).
    /// </summary>
    public async Task<FirmwareRelease?> CheckForUpdateAsync(string feedUrl, UpdateChannel channel, CancellationToken ct)
    {
        var feed = await FetchFeedAsync(feedUrl, ct).ConfigureAwait(false);
        if (feed is null)
        {
            return null;
        }

        var releases = ParseReleases(feed, _logger);
        var best = SelectBest(releases, channel, _options.GetAppVersion(), _options.SupportedProtocols);
        _logger.LogInformation("Firmware feed: {Count} releases, best for {Channel}: {Version}", releases.Count, channel, best?.Version ?? "none");
        return best;
    }

    /// <summary>Downloads the feed and its detached signature and verifies them. Null on any problem (logged).</summary>
    public async Task<FirmwareFeedDocument?> FetchFeedAsync(string feedUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(feedUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            _logger.LogWarning("Firmware feed URL '{Url}' isn't an https:// URL; not checking for updates", feedUrl);
            return null;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(FeedTimeout);
        try
        {
            var json = await GetBytesAsync(uri, MaxFeedSize, cts.Token).ConfigureAwait(false);
            var sig = await GetBytesAsync(Sibling(uri, UpdateEndpoints.SignatureSuffix), 1024, cts.Token).ConfigureAwait(false);
            var keyId = await GetBytesAsync(Sibling(uri, UpdateEndpoints.KeyIdSuffix), 1024, cts.Token).ConfigureAwait(false);
            return VerifyFeed(json, sig, Encoding.ASCII.GetString(keyId), _keys);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Checking for firmware updates timed out ({Url})", uri);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Couldn't check for firmware updates ({Url}): {Message}", uri, ex.Message);
        }
        catch (FirmwarePackageException ex)
        {
            _logger.LogWarning("Ignoring the firmware feed at {Url}: {Reason}: {Message}", uri, ex.Reason, ex.Message);
        }
        catch (IOException ex)
        {
            _logger.LogWarning("Couldn't read the firmware feed ({Url}): {Message}", uri, ex.Message);
        }

        return null;
    }

    /// <summary>
    /// Checks a feed's detached signature and parses it. Throws <see cref="FirmwarePackageException"/>
    /// (<see cref="FirmwareRejectReason.UntrustedKey"/>, <see cref="FirmwareRejectReason.BadSignature"/>, <see cref="FirmwareRejectReason.Malformed"/>).
    /// </summary>
    public static FirmwareFeedDocument VerifyFeed(byte[] json, byte[] signature, string keyIdText, TrustedKeys keys)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(signature);
        ArgumentNullException.ThrowIfNull(keys);
        var keyId = (keyIdText ?? string.Empty).Trim().ToLowerInvariant();
        if (!TrustedKeys.IsValidKeyId(keyId))
        {
            throw new FirmwarePackageException(FirmwareRejectReason.Malformed, "The firmware feed's key id is malformed.");
        }

        if (!keys.Contains(keyId))
        {
            throw new FirmwarePackageException(FirmwareRejectReason.UntrustedKey, $"The firmware feed is signed with an unknown key ({keyId}).");
        }

        if (!keys.Verify(keyId, json, signature))
        {
            throw new FirmwarePackageException(FirmwareRejectReason.BadSignature, "The firmware feed's signature is invalid.");
        }

        FirmwareFeedDocument doc;
        try
        {
            doc = FirmwareJson.DeserializeFeed(json);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new FirmwarePackageException(FirmwareRejectReason.Malformed, $"The firmware feed is malformed: {ex.Message}", ex);
        }

        if (doc.Format != FirmwareFeedDocument.CurrentFormat)
        {
            throw new FirmwarePackageException(FirmwareRejectReason.Malformed, $"The firmware feed uses format {doc.Format}, which this app doesn't understand.");
        }

        return doc;
    }

    /// <summary>Converts the feed's valid entries to releases; invalid ones are logged and skipped.</summary>
    public static IReadOnlyList<FirmwareRelease> ParseReleases(FirmwareFeedDocument feed, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(feed);
        logger ??= NullLogger.Instance;
        var list = new List<FirmwareRelease>();
        foreach (var e in feed.Firmware ?? [])
        {
            if (TryParseRelease(e, feed.GeneratedUtc, out var release, out var problem))
            {
                list.Add(release);
            }
            else
            {
                logger.LogWarning("Skipping firmware feed entry {Version}: {Problem}", e.Version, problem);
            }
        }

        return list;
    }

    /// <summary>
    /// The newest release whose channel is visible on <paramref name="channel"/> (beta sees stable too),
    /// whose <c>minAppVersion</c> is at most <paramref name="appVersion"/> and whose protocol is supported.
    /// </summary>
    public static FirmwareRelease? SelectBest(IEnumerable<FirmwareRelease> releases, UpdateChannel channel, SemVersion appVersion, IReadOnlyCollection<int> supportedProtocols)
    {
        ArgumentNullException.ThrowIfNull(releases);
        ArgumentNullException.ThrowIfNull(supportedProtocols);
        FirmwareRelease? best = null;
        SemVersion bestVersion = default;
        foreach (var r in releases)
        {
            if (channel == UpdateChannel.Stable && r.Channel != UpdateChannel.Stable)
            {
                continue;
            }

            if (!SemVersion.TryParse(r.MinAppVersion, out var min) || min > appVersion || !supportedProtocols.Contains(r.ProtocolVersion))
            {
                continue;
            }

            var v = SemVersion.Parse(r.Version);
            if (best is null || v > bestVersion || (v == bestVersion && r.Channel == UpdateChannel.Stable))
            {
                best = r;
                bestVersion = v;
            }
        }

        return best;
    }

    /// <summary>
    /// Downloads <paramref name="release"/> to a temporary file, checks size and SHA-256, verifies the
    /// package fully (trusted keys only), and moves it into <paramref name="cacheDirectory"/> as
    /// <c>joyconesp-&lt;version&gt;.jcfw</c>. Throws <see cref="FirmwarePackageException"/>.
    /// </summary>
    public async Task<FirmwarePackage> DownloadAsync(FirmwareRelease release, string cacheDirectory, IProgress<double>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        if (release.Url.Scheme != Uri.UriSchemeHttps)
        {
            throw new FirmwarePackageException(FirmwareRejectReason.DownloadFailed, "Refusing to download firmware over an insecure (non-HTTPS) connection.");
        }

        if (release.Size <= 0 || release.Size > FirmwarePackageReader.MaxPackageFileSize)
        {
            throw new FirmwarePackageException(FirmwareRejectReason.TooLarge, "The firmware listed in the update feed has an invalid size.");
        }

        if (!SemVersion.TryParse(release.Version, out var expectedVersion))
        {
            throw new FirmwarePackageException(FirmwareRejectReason.Malformed, $"The update feed lists an invalid version '{release.Version}'.");
        }

        Directory.CreateDirectory(cacheDirectory);
        var temp = Path.Combine(cacheDirectory, $".download-{Guid.NewGuid():N}.tmp");
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            _logger.LogInformation("Downloading firmware {Version} from {Url}", release.Version, release.Url);
            progress?.Report(0);
            stall.CancelAfter(DownloadStallTimeout);
            using (var response = await _http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false))
            {
                EnsureOk(response);
                if (response.Content.Headers.ContentLength is long len && len != release.Size)
                {
                    throw new FirmwarePackageException(FirmwareRejectReason.HashMismatch, "The downloaded firmware has the wrong size. Try again later.");
                }

                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await using (var body = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false))
                {
                    var buffer = new byte[81920];
                    long total = 0;
                    int n;
                    while ((n = await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
                    {
                        stall.CancelAfter(DownloadStallTimeout);
                        total += n;
                        if (total > release.Size)
                        {
                            throw new FirmwarePackageException(FirmwareRejectReason.HashMismatch, "The downloaded firmware is larger than expected. Try again later.");
                        }

                        hash.AppendData(buffer, 0, n);
                        await file.WriteAsync(buffer.AsMemory(0, n), stall.Token).ConfigureAwait(false);
                        progress?.Report(total / (double)release.Size);
                    }

                    if (total != release.Size)
                    {
                        throw new FirmwarePackageException(FirmwareRejectReason.HashMismatch, "The firmware download was incomplete. Try again.");
                    }
                }

                var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
                if (!string.Equals(actual, release.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new FirmwarePackageException(FirmwareRejectReason.HashMismatch, "The downloaded firmware is damaged (checksum mismatch). Try again.");
                }
            }

            var package = _reader.Read(temp, allowUntrusted: false);
            if (SemVersion.Parse(package.Version) != expectedVersion)
            {
                throw new FirmwarePackageException(FirmwareRejectReason.Malformed, $"The update feed promised firmware {release.Version}, but the download contains {package.Version}.");
            }

            var final = Path.Combine(cacheDirectory, CacheFileName(package.Version));
            File.Move(temp, final, overwrite: true);
            progress?.Report(1);
            _logger.LogInformation("Firmware {Version} downloaded and verified: {Path}", package.Version, final);
            return package with { SourcePath = final };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new FirmwarePackageException(FirmwareRejectReason.DownloadFailed, "The firmware download stalled. Check your internet connection and try again.");
        }
        catch (HttpRequestException ex)
        {
            throw new FirmwarePackageException(FirmwareRejectReason.DownloadFailed, $"Couldn't download the firmware ({ex.Message}). Check your internet connection and try again.", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new FirmwarePackageException(FirmwareRejectReason.DownloadFailed, $"Couldn't save the downloaded firmware: {ex.Message}", ex);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>The cache file name for a version: <c>joyconesp-1.2.3.jcfw</c>.</summary>
    public static string CacheFileName(string version)
    {
        var safe = new string(version.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+' ? c : '_').ToArray());
        return $"joyconesp-{safe}{FirmwarePackageReader.Extension}";
    }

    internal static bool TryParseRelease(FirmwareFeedEntry e, DateTimeOffset? generatedUtc, out FirmwareRelease release, out string problem)
    {
        release = null!;
        if (!SemVersion.TryParse(e.Version, out var version))
        {
            problem = "invalid version";
            return false;
        }

        UpdateChannel channel;
        switch (e.Channel?.Trim().ToLowerInvariant())
        {
            case "stable":
                channel = UpdateChannel.Stable;
                break;
            case "beta":
                channel = UpdateChannel.Beta;
                break;
            default:
                problem = $"unknown channel '{e.Channel}'";
                return false;
        }

        if (e.Protocol is not int protocol || protocol < 1)
        {
            problem = "missing protocol";
            return false;
        }

        if (!SemVersion.TryParse(e.MinAppVersion, out var minApp))
        {
            problem = "invalid minAppVersion";
            return false;
        }

        if (!Uri.TryCreate(e.Url, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
        {
            problem = "the URL isn't https://";
            return false;
        }

        if (e.Size is not long size || size <= 0 || size > FirmwarePackageReader.MaxPackageFileSize)
        {
            problem = "invalid size";
            return false;
        }

        if (e.Sha256 is not { Length: 64 } sha || !sha.All(char.IsAsciiHexDigit))
        {
            problem = "invalid sha256";
            return false;
        }

        release = new FirmwareRelease
        {
            Version = version.ToString(),
            Channel = channel,
            ProtocolVersion = protocol,
            MinAppVersion = minApp.ToString(),
            Url = url,
            Size = size,
            Sha256 = sha.ToLowerInvariant(),
            ReleaseNotes = e.ReleaseNotes ?? string.Empty,
            PublishedUtc = e.PublishedUtc ?? generatedUtc ?? DateTimeOffset.MinValue,
        };
        problem = string.Empty;
        return true;
    }

    private static HttpClient CreateDefaultClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(30),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(string.Create(CultureInfo.InvariantCulture, $"JoyConESP-Companion/{AppVersionInfo.Current.WithoutBuild()}"));
        return client;
    }

    private static Uri Sibling(Uri uri, string suffix)
    {
        var b = new UriBuilder(uri);
        b.Path += suffix;
        return b.Uri;
    }

    private static void EnsureOk(HttpResponseMessage response)
    {
        if (response.RequestMessage?.RequestUri is { } final && final.Scheme != Uri.UriSchemeHttps)
        {
            throw new HttpRequestException("the server redirected to an insecure (non-HTTPS) address");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(string.Create(CultureInfo.InvariantCulture, $"the server answered {(int)response.StatusCode} {response.ReasonPhrase}"), null, response.StatusCode);
        }
    }

    private async Task<byte[]> GetBytesAsync(Uri uri, int maxBytes, CancellationToken ct)
    {
        using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        EnsureOk(response);
        if (response.Content.Headers.ContentLength > maxBytes)
        {
            throw new FirmwarePackageException(FirmwareRejectReason.TooLarge, $"{uri} is too large.");
        }

        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        int n;
        while ((n = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + n > maxBytes)
            {
                throw new FirmwarePackageException(FirmwareRejectReason.TooLarge, $"{uri} is too large.");
            }

            ms.Write(buffer, 0, n);
        }

        return ms.ToArray();
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Couldn't delete {Path}", path);
        }
    }
}
