using System.Net;
using System.Security.Cryptography;
using System.Text;
using JoyConEsp.Companion.Firmware.Packaging;
using JoyConEsp.Companion.Firmware.Tests.Fakes;
using JoyConEsp.Companion.Firmware.Updates;

namespace JoyConEsp.Companion.Firmware.Tests;

public sealed class FeedTests : IDisposable
{
    private const string FeedUrl = "https://example.test/releases/latest/download/firmware-feed.json";
    private readonly ECDsa _key = TestPackages.NewKey();
    private readonly TempDir _dir = new();

    public void Dispose()
    {
        _key.Dispose();
        _dir.Dispose();
    }

    private static FirmwareRelease Release(string version, UpdateChannel channel = UpdateChannel.Stable, string minApp = "1.0.0", int protocol = 1) => new()
    {
        Version = version,
        Channel = channel,
        ProtocolVersion = protocol,
        MinAppVersion = minApp,
        Url = new Uri($"https://example.test/joyconesp-{version}.jcfw"),
        Size = 1000,
        Sha256 = new string('a', 64),
        ReleaseNotes = "",
        PublishedUtc = DateTimeOffset.UnixEpoch,
    };

    private static FirmwareFeedEntry Entry(string version, string channel = "stable", string url = "https://example.test/fw.jcfw", long size = 1000, string? sha = null) => new()
    {
        Version = version,
        Channel = channel,
        Protocol = 1,
        MinAppVersion = "1.0.0",
        Url = url,
        Size = size,
        Sha256 = sha ?? new string('b', 64),
        ReleaseNotes = "notes",
        PublishedUtc = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero),
    };

    private FirmwareFeedClient Client(FakeHttpHandler handler, string appVersion = "1.0.0", TrustedKeys? keys = null)
    {
        keys ??= TestPackages.Trust(_key);
        var options = new FirmwareOptions { AppVersion = appVersion };
        return new FirmwareFeedClient(keys, new FirmwarePackageReader(keys, options), options, null, new HttpClient(handler));
    }

    private void Publish(FakeHttpHandler handler, FirmwareFeedDocument doc, ECDsa? signer = null)
    {
        var json = FirmwareJson.SerializeFeed(doc);
        signer ??= _key;
        handler.Add(FeedUrl, json);
        handler.Add(FeedUrl + ".sig", TestPackages.Sign(json, signer));
        handler.Add(FeedUrl + ".keyid", TestPackages.Ascii(TestPackages.KeyId(signer)));
    }

    [Fact]
    public void SelectsNewestStableForStableChannel()
    {
        var releases = new[] { Release("1.0.0"), Release("1.2.0"), Release("1.3.0-beta.1", UpdateChannel.Beta), Release("1.1.0") };
        Assert.Equal("1.2.0", FirmwareFeedClient.SelectBest(releases, UpdateChannel.Stable, SemVersion.Parse("1.0.0"), [1])!.Version);
        Assert.Equal("1.3.0-beta.1", FirmwareFeedClient.SelectBest(releases, UpdateChannel.Beta, SemVersion.Parse("1.0.0"), [1])!.Version);
    }

    [Fact]
    public void BetaSeesNewerStable()
    {
        var releases = new[] { Release("1.3.0-beta.1", UpdateChannel.Beta), Release("1.3.0") };
        Assert.Equal("1.3.0", FirmwareFeedClient.SelectBest(releases, UpdateChannel.Beta, SemVersion.Parse("1.0.0"), [1])!.Version);
    }

    [Fact]
    public void SkipsReleasesNeedingNewerAppOrProtocol()
    {
        var releases = new[] { Release("1.0.0"), Release("2.0.0", minApp: "2.0.0"), Release("1.5.0", protocol: 2) };
        Assert.Equal("1.0.0", FirmwareFeedClient.SelectBest(releases, UpdateChannel.Stable, SemVersion.Parse("1.9.0"), [1])!.Version);
        Assert.Equal("2.0.0", FirmwareFeedClient.SelectBest(releases, UpdateChannel.Stable, SemVersion.Parse("2.0.0"), [1, 2])!.Version);
        Assert.Null(FirmwareFeedClient.SelectBest([Release("2.0.0", minApp: "3.0.0")], UpdateChannel.Stable, SemVersion.Parse("1.0.0"), [1]));
    }

    [Fact]
    public void ParsesFeedAndSkipsInvalidEntries()
    {
        var doc = new FirmwareFeedDocument
        {
            Format = 1,
            GeneratedUtc = DateTimeOffset.UtcNow,
            Firmware =
            [
                Entry("1.0.0"),
                Entry("1.1.0", url: "http://example.test/fw.jcfw"), // not https
                Entry("not-a-version"),
                Entry("1.2.0", channel: "nightly"),
                Entry("1.3.0", size: 0),
                Entry("1.4.0", sha: "xyz"),
                Entry("1.5.0-beta.1", channel: "beta"),
            ],
        };
        var json = FirmwareJson.SerializeFeed(doc);
        var parsed = FirmwareFeedClient.VerifyFeed(json, TestPackages.Sign(json, _key), TestPackages.KeyId(_key) + "\n", TestPackages.Trust(_key));
        var releases = FirmwareFeedClient.ParseReleases(parsed);
        Assert.Equal(["1.0.0", "1.5.0-beta.1"], releases.Select(r => r.Version));
        Assert.Equal(UpdateChannel.Beta, releases[1].Channel);
        Assert.Equal("notes", releases[0].ReleaseNotes);
    }

    [Fact]
    public void FeedSignatureIsChecked()
    {
        var json = FirmwareJson.SerializeFeed(new FirmwareFeedDocument { Format = 1, Firmware = [Entry("1.0.0")] });
        var sig = TestPackages.Sign(json, _key);
        var keys = TestPackages.Trust(_key);
        var tampered = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(json).Replace("1.0.0", "9.0.0", StringComparison.Ordinal));
        Assert.Equal(FirmwareRejectReason.BadSignature, Assert.Throws<FirmwarePackageException>(() => FirmwareFeedClient.VerifyFeed(tampered, sig, TestPackages.KeyId(_key), keys)).Reason);

        using var other = TestPackages.NewKey();
        Assert.Equal(FirmwareRejectReason.UntrustedKey, Assert.Throws<FirmwarePackageException>(() => FirmwareFeedClient.VerifyFeed(json, TestPackages.Sign(json, other), TestPackages.KeyId(other), keys)).Reason);
    }

    [Fact]
    public async Task CheckForUpdateDownloadsVerifiesAndSelects()
    {
        var handler = new FakeHttpHandler();
        Publish(handler, new FirmwareFeedDocument { Format = 1, Firmware = [Entry("1.0.0"), Entry("1.1.0"), Entry("1.2.0-beta.1", "beta")] });

        var best = await Client(handler).CheckForUpdateAsync(FeedUrl, UpdateChannel.Stable, CancellationToken.None);

        Assert.Equal("1.1.0", best!.Version);
        Assert.Equal([FeedUrl, FeedUrl + ".sig", FeedUrl + ".keyid"], handler.Requests);
    }

    [Fact]
    public async Task CheckForUpdateReturnsNullOnNetworkError()
    {
        var best = await Client(new FakeHttpHandler()).CheckForUpdateAsync(FeedUrl, UpdateChannel.Stable, CancellationToken.None);
        Assert.Null(best);
    }

    [Fact]
    public async Task CheckForUpdateReturnsNullOnHttpError()
    {
        var handler = new FakeHttpHandler();
        handler.Add(FeedUrl, [], HttpStatusCode.NotFound);
        Assert.Null(await Client(handler).CheckForUpdateAsync(FeedUrl, UpdateChannel.Stable, CancellationToken.None));
    }

    [Fact]
    public async Task CheckForUpdateReturnsNullForUntrustedFeed()
    {
        using var other = TestPackages.NewKey();
        var handler = new FakeHttpHandler();
        Publish(handler, new FirmwareFeedDocument { Format = 1, Firmware = [Entry("1.0.0")] }, other);
        Assert.Null(await Client(handler).CheckForUpdateAsync(FeedUrl, UpdateChannel.Stable, CancellationToken.None));
    }

    [Fact]
    public async Task RefusesHttpFeedUrl()
    {
        var handler = new FakeHttpHandler();
        Assert.Null(await Client(handler).CheckForUpdateAsync("http://example.test/firmware-feed.json", UpdateChannel.Stable, CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CheckForUpdateHonoursCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(new FakeHttpHandler()).CheckForUpdateAsync(FeedUrl, UpdateChannel.Stable, cts.Token));
    }

    private (FirmwareRelease Release, byte[] Package) Hosted(FakeHttpHandler handler, string version = "1.1.0", byte[]? packageOverride = null)
    {
        var package = TestPackages.Build(_key, version: version);
        var url = $"https://example.test/joyconesp-{version}.jcfw";
        handler.Add(url, packageOverride ?? package);
        var release = Release(version) with { Url = new Uri(url), Size = package.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(package)) };
        return (release, package);
    }

    [Fact]
    public async Task DownloadVerifiesAndCaches()
    {
        var handler = new FakeHttpHandler();
        var (release, _) = Hosted(handler);
        var cache = Path.Combine(_dir.Path, "cache");
        var progress = new SyncProgress<double>();

        var package = await Client(handler).DownloadAsync(release, cache, progress, CancellationToken.None);

        Assert.Equal("1.1.0", package.Version);
        Assert.True(package.IsTrusted);
        Assert.Equal(Path.Combine(cache, "joyconesp-1.1.0.jcfw"), package.SourcePath);
        Assert.True(File.Exists(package.SourcePath));
        Assert.Single(Directory.GetFiles(cache)); // no temp files left
        Assert.Equal(1.0, progress.Reports[^1]);
    }

    [Fact]
    public async Task DownloadWithWrongHashIsRejectedAndNotCached()
    {
        var handler = new FakeHttpHandler();
        var (release, _) = Hosted(handler);
        release = release with { Sha256 = new string('0', 64) };
        var cache = Path.Combine(_dir.Path, "cache");

        var ex = await Assert.ThrowsAsync<FirmwarePackageException>(() => Client(handler).DownloadAsync(release, cache, null, CancellationToken.None));

        Assert.Equal(FirmwareRejectReason.HashMismatch, ex.Reason);
        Assert.Empty(Directory.GetFiles(cache));
    }

    [Fact]
    public async Task DownloadWithWrongSizeIsRejected()
    {
        var handler = new FakeHttpHandler();
        var (release, _) = Hosted(handler);
        var ex = await Assert.ThrowsAsync<FirmwarePackageException>(() => Client(handler).DownloadAsync(release with { Size = release.Size - 1 }, _dir.Path, null, CancellationToken.None));
        Assert.Equal(FirmwareRejectReason.HashMismatch, ex.Reason);
    }

    [Fact]
    public async Task DownloadOfUntrustedPackageIsRejectedEvenIfHashMatches()
    {
        using var other = TestPackages.NewKey();
        var handler = new FakeHttpHandler();
        var evil = TestPackages.Build(other, version: "1.1.0");
        var (release, _) = Hosted(handler, packageOverride: evil);
        release = release with { Size = evil.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(evil)) };

        var ex = await Assert.ThrowsAsync<FirmwarePackageException>(() => Client(handler).DownloadAsync(release, _dir.Path, null, CancellationToken.None));
        Assert.Equal(FirmwareRejectReason.UntrustedKey, ex.Reason);
    }

    [Fact]
    public async Task DownloadVersionMustMatchFeed()
    {
        var handler = new FakeHttpHandler();
        var (release, _) = Hosted(handler, "1.1.0");
        var ex = await Assert.ThrowsAsync<FirmwarePackageException>(() => Client(handler).DownloadAsync(release with { Version = "1.2.0" }, _dir.Path, null, CancellationToken.None));
        Assert.Equal(FirmwareRejectReason.Malformed, ex.Reason);
    }

    [Fact]
    public async Task DownloadRefusesHttp()
    {
        var release = Release("1.0.0") with { Url = new Uri("http://example.test/fw.jcfw") };
        var ex = await Assert.ThrowsAsync<FirmwarePackageException>(() => Client(new FakeHttpHandler()).DownloadAsync(release, _dir.Path, null, CancellationToken.None));
        Assert.Equal(FirmwareRejectReason.DownloadFailed, ex.Reason);
    }

    [Fact]
    public async Task DownloadNetworkErrorIsDownloadFailed()
    {
        var ex = await Assert.ThrowsAsync<FirmwarePackageException>(() => Client(new FakeHttpHandler()).DownloadAsync(Release("1.0.0"), _dir.Path, null, CancellationToken.None));
        Assert.Equal(FirmwareRejectReason.DownloadFailed, ex.Reason);
    }
}
