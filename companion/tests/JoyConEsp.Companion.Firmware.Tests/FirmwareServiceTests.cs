using System.Security.Cryptography;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Firmware.Flashing;
using JoyConEsp.Companion.Firmware.Packaging;
using JoyConEsp.Companion.Firmware.Tests.Fakes;
using JoyConEsp.Companion.Firmware.Updates;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace JoyConEsp.Companion.Firmware.Tests;

public sealed class FirmwareServiceTests : IDisposable
{
    private static readonly SerialDeviceCandidate Device = new() { PortName = "COM9", FriendlyName = "USB-Enhanced-SERIAL CH9102 (COM9)", Bridge = UsbBridgeKind.Ch9102 };

    private readonly ECDsa _key = TestPackages.NewKey();
    private readonly TempDir _dir = new();
    private readonly FakeAppPaths _paths;
    private readonly FakeFlasher _flasher = new();

    public FirmwareServiceTests()
    {
        _paths = new FakeAppPaths(_dir.Path);
        Directory.CreateDirectory(_paths.BundledFirmwareDirectory);
        Directory.CreateDirectory(_paths.FirmwareCacheDirectory);
    }

    public void Dispose()
    {
        _key.Dispose();
        _dir.Dispose();
    }

    private FirmwareService Service(IDongleManager? manager = null, FirmwareOptions? options = null, FakeHttpHandler? http = null)
    {
        options ??= new FirmwareOptions { AppVersion = "1.0.0", FirmwareStartTimeout = TimeSpan.FromSeconds(10) };
        var keys = TestPackages.Trust(_key);
        var reader = new FirmwarePackageReader(keys, options);
        var feed = new FirmwareFeedClient(keys, reader, options, null, new HttpClient(http ?? new FakeHttpHandler()));
        return new FirmwareService(_paths, _flasher, reader, feed, options, null, () => manager);
    }

    private void Put(string dir, string name, byte[] bytes) => File.WriteAllBytes(Path.Combine(dir, name), bytes);

    [Fact]
    public void BundledPackageIsNewestValid()
    {
        using var other = TestPackages.NewKey();
        Put(_paths.BundledFirmwareDirectory, "joyconesp-1.0.0.jcfw", TestPackages.Build(_key, version: "1.0.0"));
        Put(_paths.BundledFirmwareDirectory, "joyconesp-1.2.0.jcfw", TestPackages.Build(_key, version: "1.2.0"));
        Put(_paths.BundledFirmwareDirectory, "joyconesp-9.0.0.jcfw", TestPackages.Build(other, version: "9.0.0")); // untrusted
        Put(_paths.BundledFirmwareDirectory, "broken.jcfw", [1, 2, 3]);

        var service = Service();
        var bundled = service.GetBundledPackage();

        Assert.Equal("1.2.0", bundled!.Version);
        Assert.Same(bundled, service.GetBundledPackage()); // cached
    }

    [Fact]
    public void NoBundledFolderMeansNull()
    {
        Directory.Delete(_paths.BundledFirmwareDirectory);
        Assert.Null(Service().GetBundledPackage());
        Assert.Null(Service().GetBestLocalPackage());
    }

    [Fact]
    public void BestLocalPrefersNewerCachedDownload()
    {
        Put(_paths.BundledFirmwareDirectory, "joyconesp-1.0.0.jcfw", TestPackages.Build(_key, version: "1.0.0"));
        var service = Service();
        Assert.Equal("1.0.0", service.GetBestLocalPackage()!.Version);

        Put(_paths.FirmwareCacheDirectory, "joyconesp-1.1.0.jcfw", TestPackages.Build(_key, version: "1.1.0"));
        Put(_paths.FirmwareCacheDirectory, "junk.jcfw", [0]);
        Assert.Equal("1.1.0", service.GetBestLocalPackage()!.Version);
        Assert.Single(service.GetCachedPackages());
    }

    [Theory]
    [InlineData("1.1.0", "1.0.0", true)]
    [InlineData("1.0.0", "1.0.0", false)]
    [InlineData("1.0.0", "1.1.0", false)]
    [InlineData("1.0.0", "1.0.0-rc.1", true)]
    [InlineData("1.0.0", "9158e39-dirty", true)]
    [InlineData("garbage", "1.0.0", false)]
    [InlineData("v2.0.0", "1.9.9", true)]
    public void IsNewerUsesSemVer(string candidate, string installed, bool expected) => Assert.Equal(expected, Service().IsNewer(candidate, installed));

    [Fact]
    public void OpenPackageHonoursDeveloperMode()
    {
        using var other = TestPackages.NewKey();
        var path = Path.Combine(_dir.Path, "dev.jcfw");
        File.WriteAllBytes(path, TestPackages.Build(other));
        var service = Service();
        Assert.Equal(FirmwareRejectReason.UntrustedKey, Assert.Throws<FirmwarePackageException>(() => service.OpenPackage(path)).Reason);
        Assert.False(service.OpenPackage(path, allowUntrusted: true).IsTrusted);
    }

    private FirmwarePackage Package(string version = "1.1.0")
    {
        var path = Path.Combine(_dir.Path, $"p-{version}.jcfw");
        File.WriteAllBytes(path, TestPackages.Build(_key, version: version));
        return Service().OpenPackage(path);
    }

    [Fact]
    public async Task InstallBorrowsPortAndWaitsForNewFirmware()
    {
        var manager = new FakeDongleManager { ReconnectVersion = "1.1.0" };
        var progress = new SyncProgress<FlashProgress>();

        await Service(manager).InstallAsync(Device, Package(), progress, CancellationToken.None);

        Assert.Equal(["COM9"], manager.LentPorts);
        Assert.Equal([("COM9", "1.1.0")], _flasher.Flashes);
        Assert.Contains(progress.Reports, p => p.Stage == FlashStage.WaitingForFirmware);
        Assert.Single(progress.Reports, p => p.Stage == FlashStage.Done);
        Assert.Equal(FlashStage.Done, progress.Reports[^1].Stage);
        Assert.All(progress.Reports.Where(p => p.Stage == FlashStage.Writing), p => Assert.True(p.Fraction <= 0.95));
    }

    [Fact]
    public async Task InstallFailsIfBoardReportsOtherVersion()
    {
        var manager = new FakeDongleManager { ReconnectVersion = "1.0.0" };
        var ex = await Assert.ThrowsAsync<DeviceException>(() => Service(manager).InstallAsync(Device, Package(), null, CancellationToken.None));
        Assert.Equal(DeviceErrorKind.VerifyFailed, ex.Kind);
    }

    [Fact]
    public async Task InstallTimesOutIfBoardNeverReturns()
    {
        var manager = new FakeDongleManager { Reconnect = false };
        var options = new FirmwareOptions { AppVersion = "1.0.0", FirmwareStartTimeout = TimeSpan.FromMilliseconds(200) };
        var ex = await Assert.ThrowsAsync<DeviceException>(() => Service(manager, options).InstallAsync(Device, Package(), null, CancellationToken.None));
        Assert.Equal(DeviceErrorKind.Timeout, ex.Kind);
        Assert.Contains("written and verified", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InstallPropagatesFlashErrors()
    {
        _flasher.Throw = new DeviceException(DeviceErrorKind.BootloaderNoSync, EspRomFlasher.NoSyncHelp);
        var manager = new FakeDongleManager();
        var ex = await Assert.ThrowsAsync<DeviceException>(() => Service(manager).InstallAsync(Device, Package(), null, CancellationToken.None));
        Assert.Equal(DeviceErrorKind.BootloaderNoSync, ex.Kind);
    }

    [Fact]
    public async Task InstallWithoutManagerFlashesDirectly()
    {
        var progress = new SyncProgress<FlashProgress>();
        await Service().InstallAsync(Device, Package(), progress, CancellationToken.None);
        Assert.Equal([("COM9", "1.1.0")], _flasher.Flashes);
        Assert.Equal(FlashStage.Done, progress.Reports[^1].Stage);
    }

    [Fact]
    public async Task InstallEndToEndWithFakeRom()
    {
        var rom = FlasherTests.NewEsp32();
        var options = new FirmwareOptions { AppVersion = "1.0.0" };
        var keys = TestPackages.Trust(_key);
        var reader = new FirmwarePackageReader(keys, options);
        var service = new FirmwareService(
            _paths,
            FlasherTests.NewFlasher(rom, 460800),
            reader,
            new FirmwareFeedClient(keys, reader, options, null, new HttpClient(new FakeHttpHandler())),
            options,
            dongleManager: () => new FakeDongleManager { ReconnectVersion = "1.1.0" });
        var package = Package();

        await service.InstallAsync(Device, package, null, CancellationToken.None);

        Assert.Empty(rom.Errors);
        Assert.Equal(package.Images[2].Data, rom.Flash.AsSpan(0x10000, package.Images[2].Data.Length).ToArray());
    }

    [Fact]
    public async Task DownloadCachesAndPrunesOldPackages()
    {
        for (var v = 1; v <= 3; v++)
        {
            Put(_paths.FirmwareCacheDirectory, $"joyconesp-1.{v}.0.jcfw", TestPackages.Build(_key, version: $"1.{v}.0"));
        }

        var bytes = TestPackages.Build(_key, version: "1.4.0");
        var http = new FakeHttpHandler();
        http.Add("https://example.test/joyconesp-1.4.0.jcfw", bytes);
        var release = new FirmwareRelease
        {
            Version = "1.4.0",
            Channel = UpdateChannel.Stable,
            ProtocolVersion = 1,
            MinAppVersion = "1.0.0",
            Url = new Uri("https://example.test/joyconesp-1.4.0.jcfw"),
            Size = bytes.Length,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            ReleaseNotes = "",
            PublishedUtc = DateTimeOffset.UtcNow,
        };
        var service = Service(http: http);

        var package = await service.DownloadAsync(release, null, CancellationToken.None);

        Assert.Equal("1.4.0", package.Version);
        Assert.Equal(["1.4.0", "1.3.0"], service.GetCachedPackages().Select(p => p.Version));
        Assert.Equal("1.4.0", service.GetBestLocalPackage()!.Version);
    }

    [Fact]
    public void FeedUrlComesFromSettingsOrDefault()
    {
        var options = new FirmwareOptions { AppVersion = "1.0.0" };
        var keys = TestPackages.Trust(_key);
        var reader = new FirmwarePackageReader(keys, options);
        var feed = new FirmwareFeedClient(keys, reader, options, null, new HttpClient(new FakeHttpHandler()));
        var settings = new FakeSettings();
        var service = new FirmwareService(_paths, _flasher, reader, feed, options, settings);
        Assert.Equal(UpdateEndpoints.FirmwareFeedUrl, service.FeedUrl);
        settings.Current.FirmwareFeedUrl = "https://example.test/feed.json";
        Assert.Equal("https://example.test/feed.json", service.FeedUrl);
    }

    [Fact]
    public async Task CheckForUpdateNeverThrowsForNetworkTrouble() =>
        Assert.Null(await Service().CheckForUpdateAsync(UpdateChannel.Stable, CancellationToken.None));

    [Fact]
    public void DependencyInjectionResolvesEverything()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAppPaths>(_paths);
        services.AddSingleton(new FirmwareOptions { AppVersion = "1.0.0" });
        services.AddCompanionFirmware();
        using var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        Assert.IsType<EspRomFlasher>(sp.GetRequiredService<IFirmwareFlasher>());
        Assert.IsType<FirmwareService>(sp.GetRequiredService<IFirmwareService>());
        Assert.Same(sp.GetRequiredService<FirmwareService>(), sp.GetRequiredService<IFirmwareService>());
        Assert.NotEmpty(sp.GetRequiredService<TrustedKeys>().KeyIds);
        Assert.Equal("1.0.0", sp.GetRequiredService<FirmwareOptions>().AppVersion);
        Assert.Null(sp.GetRequiredService<IFirmwareService>().GetBundledPackage());
    }

    private sealed class FakeSettings : ISettingsStore
    {
        public AppSettings Current { get; } = new();

        public event EventHandler? Saved { add { } remove { } }

        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task UpdateAsync(Action<AppSettings> change, CancellationToken ct = default)
        {
            change(Current);
            return Task.CompletedTask;
        }

        public Task SaveAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
