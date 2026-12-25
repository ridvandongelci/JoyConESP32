using System.Buffers.Binary;
using System.Text;
using JoyConEsp.Companion.Firmware.Packaging;
using JoyConEsp.Companion.Firmware.Tests.Fakes;
using JoyConEsp.SignTool;

namespace JoyConEsp.Companion.Firmware.Tests;

public sealed class SignToolTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static (int Code, string Out, string Err) Run(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = SignToolCli.Run(args, o, e);
        return (code, o.ToString(), e.ToString());
    }

    private string KeyDir => _dir.File("keys");

    private string TrustedDir => _dir.File("trusted");

    private string PrivateKey => Path.Combine(KeyDir, "private.pem");

    private void KeyGen()
    {
        var r = Run("keygen", "--out", KeyDir, "--name", "test", "--public-out", TrustedDir + Path.DirectorySeparatorChar);
        Assert.True(r.Code == 0, r.Err);
    }

    /// <summary>A fake ESP-IDF build folder like build/ after idf.py build.</summary>
    private string FakeBuild(string appVersion = "1.2.3", string projectVersion = "1.2.3")
    {
        var build = _dir.File("build");
        Directory.CreateDirectory(Path.Combine(build, "bootloader"));
        Directory.CreateDirectory(Path.Combine(build, "partition_table"));
        var bootloader = TestPackages.FakeImage(26_144, 1);
        bootloader[2] = 2; // dio
        bootloader[3] = 0x20; // 4MB, 40m
        File.WriteAllBytes(Path.Combine(build, "bootloader", "bootloader.bin"), bootloader);
        File.WriteAllBytes(Path.Combine(build, "partition_table", "partition-table.bin"), TestPackages.FakeImage(3072, 2));

        var app = TestPackages.FakeImage(120_000, 3);
        BinaryPrimitives.WriteUInt32LittleEndian(app.AsSpan(32), 0xABCD5432);
        Array.Clear(app, 48, 64);
        Encoding.ASCII.GetBytes(appVersion).CopyTo(app, 48);
        Encoding.ASCII.GetBytes("joycon_esp").CopyTo(app, 80);
        File.WriteAllBytes(Path.Combine(build, "joycon_esp.bin"), app);

        File.WriteAllText(Path.Combine(build, "flasher_args.json"), """
            {
                "write_flash_args" : [ "--flash_mode", "dio", "--flash_size", "4MB", "--flash_freq", "40m" ],
                "flash_settings" : { "flash_mode": "dio", "flash_size": "4MB", "flash_freq": "40m" },
                "flash_files" : {
                    "0x1000" : "bootloader/bootloader.bin",
                    "0x10000" : "joycon_esp.bin",
                    "0x8000" : "partition_table/partition-table.bin"
                },
                "bootloader" : { "offset" : "0x1000", "file" : "bootloader/bootloader.bin", "encrypted" : "false" },
                "app" : { "offset" : "0x10000", "file" : "joycon_esp.bin", "encrypted" : "false" },
                "partition-table" : { "offset" : "0x8000", "file" : "partition_table/partition-table.bin", "encrypted" : "false" },
                "extra_esptool_args" : { "after" : "hard_reset", "before" : "default_reset", "stub" : true, "chip" : "esp32" }
            }
            """);
        File.WriteAllText(Path.Combine(build, "project_description.json"), $$"""{ "project_name": "joycon_esp", "project_version": "{{projectVersion}}", "target": "esp32" }""");
        return build;
    }

    [Fact]
    public void HelpAndUsageErrors()
    {
        Assert.Equal(0, Run("--help").Code);
        Assert.Equal(1, Run().Code);
        Assert.Equal(1, Run("bogus").Code);
        Assert.Equal(1, Run("pack", "--build").Code);
        Assert.Equal(1, Run("keyid").Code);
    }

    [Fact]
    public void KeyGenRefusesToOverwrite()
    {
        KeyGen();
        var pem = File.ReadAllText(PrivateKey);
        Assert.Contains("BEGIN PRIVATE KEY", pem, StringComparison.Ordinal);
        var trusted = Assert.Single(Directory.GetFiles(TrustedDir));
        Assert.Matches("test-[0-9a-f]{16}\\.pem$", trusted);

        var again = Run("keygen", "--out", KeyDir, "--public-out", TrustedDir + Path.DirectorySeparatorChar);
        Assert.Equal(2, again.Code);
        Assert.Contains("--force", again.Err, StringComparison.Ordinal);
        Assert.Equal(pem, File.ReadAllText(PrivateKey));

        var keyid = Run("keyid", trusted);
        Assert.Equal(0, keyid.Code);
        Assert.Equal(Path.GetFileNameWithoutExtension(trusted)["test-".Length..], keyid.Out.Trim());
        Assert.Equal(keyid.Out.Trim(), Run("keyid", PrivateKey).Out.Trim());
    }

    [Fact]
    public void PackThenVerifyRoundTrip()
    {
        KeyGen();
        var build = FakeBuild();
        var notes = _dir.File("notes.md");
        File.WriteAllText(notes, "# 1.2.3\n\n- Faster amiibo.");
        var outDir = _dir.File("out") + Path.DirectorySeparatorChar;

        var pack = Run("pack", "--build", build, "--key", PrivateKey, "--out", outDir, "--notes", notes, "--min-app", "1.0.0");
        Assert.True(pack.Code == 0, pack.Err);
        var jcfw = Path.Combine(outDir, "joyconesp-1.2.3.jcfw");
        Assert.True(File.Exists(jcfw));

        var verify = Run("verify", jcfw, "--trusted", TrustedDir);
        Assert.True(verify.Code == 0, verify.Err);
        Assert.Contains("VALID package", verify.Out, StringComparison.Ordinal);
        Assert.Contains("version 1.2.3", verify.Out, StringComparison.Ordinal);

        // And the app's reader accepts it with the same keys.
        var keys = TrustedKeys.FromDirectory(TrustedDir);
        var package = new FirmwarePackageReader(keys, SemVersion.Parse("1.0.0"), [1]).Read(jcfw);
        Assert.Equal("1.2.3", package.Version);
        Assert.Equal("# 1.2.3\n\n- Faster amiibo.", package.ReleaseNotes);
        Assert.Equal(["bootloader", "partition-table", "app"], package.Images.Select(i => i.Name));
        Assert.Equal(File.ReadAllBytes(Path.Combine(build, "joycon_esp.bin")), package.Images[2].Data);
        Assert.Equal("4MB", package.FlashSize);
    }

    [Fact]
    public void VerifyFailsForTamperedPackageAndUntrustedKey()
    {
        KeyGen();
        var jcfw = _dir.File("fw.jcfw");
        Assert.Equal(0, Run("pack", "--build", FakeBuild(), "--key", PrivateKey, "--out", jcfw).Code);

        var bytes = File.ReadAllBytes(jcfw);
        var tampered = TestPackages.Replace(bytes, "joycon_esp.bin", TestPackages.FakeImage(120_000, 77));
        File.WriteAllBytes(jcfw, tampered);
        var r = Run("verify", jcfw, "--trusted", TrustedDir);
        Assert.Equal(2, r.Code);
        Assert.Contains("HashMismatch", r.Err, StringComparison.Ordinal);

        var emptyTrust = _dir.File("empty");
        Directory.CreateDirectory(emptyTrust);
        File.WriteAllBytes(jcfw, bytes);
        r = Run("verify", jcfw, "--trusted", emptyTrust);
        Assert.Equal(2, r.Code);
        Assert.Contains("UntrustedKey", r.Err, StringComparison.Ordinal);
    }

    [Fact]
    public void ResignKeepsTheFirmwareAndSwapsTheKey()
    {
        KeyGen();
        var jcfw = _dir.File("old.jcfw");
        Assert.Equal(0, Run("pack", "--build", FakeBuild(), "--key", PrivateKey, "--out", jcfw).Code);

        var newKeyDir = _dir.File("newkeys");
        var newTrusted = _dir.File("newtrusted");
        Assert.Equal(0, Run("keygen", "--out", newKeyDir, "--name", "new", "--public-out", newTrusted + Path.DirectorySeparatorChar).Code);
        var newPrivate = Path.Combine(newKeyDir, "private.pem");

        var outDir = _dir.File("resigned");
        Directory.CreateDirectory(outDir);
        var r = Run("resign", jcfw, "--key", newPrivate, "--out", outDir, "--trusted", TrustedDir);
        Assert.True(r.Code == 0, r.Err);
        var resigned = Path.Combine(outDir, "old.jcfw");

        // Trusted by the new key only; the manifest and images are byte-identical.
        Assert.Equal(0, Run("verify", resigned, "--trusted", newTrusted).Code);
        Assert.Contains("UntrustedKey", Run("verify", resigned, "--trusted", TrustedDir).Err, StringComparison.Ordinal);
        var before = new FirmwarePackageReader(TrustedKeys.FromDirectory(TrustedDir), appVersion: null, supportedProtocols: null).Read(jcfw);
        var after = new FirmwarePackageReader(TrustedKeys.FromDirectory(newTrusted), appVersion: null, supportedProtocols: null).Read(resigned);
        Assert.NotEqual(before.KeyId, after.KeyId);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.ReleaseNotes, after.ReleaseNotes);
        Assert.Equal(before.CreatedUtc, after.CreatedUtc);
        Assert.Equal(before.Images.Select(i => (i.Offset, i.Sha256)), after.Images.Select(i => (i.Offset, i.Sha256)));
        var oldEntries = TestPackages.Entries(File.ReadAllBytes(jcfw));
        var newEntries = TestPackages.Entries(File.ReadAllBytes(resigned));
        Assert.Equal(oldEntries.Select(e => e.Key), newEntries.Select(e => e.Key));
        foreach (var (o, n) in oldEntries.Zip(newEntries))
        {
            if (o.Key is FirmwarePackageReader.SignatureEntry or FirmwarePackageReader.KeyIdEntry)
            {
                Assert.NotEqual(o.Value, n.Value);
            }
            else
            {
                Assert.Equal(o.Value, n.Value);
            }
        }

        // Refuses to overwrite without --force, and to write over its input.
        Assert.Equal(2, Run("resign", jcfw, "--key", newPrivate, "--out", resigned, "--trusted", TrustedDir).Code);
        Assert.Equal(0, Run("resign", jcfw, "--key", newPrivate, "--out", resigned, "--trusted", TrustedDir, "--force").Code);
        Assert.Equal(1, Run("resign", jcfw, "--key", newPrivate, "--out", jcfw, "--trusted", TrustedDir, "--force").Code);
    }

    [Fact]
    public void ResignRefusesAPackageThatDoesNotVerify()
    {
        KeyGen();
        var jcfw = _dir.File("fw.jcfw");
        Assert.Equal(0, Run("pack", "--build", FakeBuild(), "--key", PrivateKey, "--out", jcfw).Code);
        var tampered = _dir.File("tampered.jcfw");
        File.WriteAllBytes(tampered, TestPackages.Replace(File.ReadAllBytes(jcfw), "joycon_esp.bin", TestPackages.FakeImage(120_000, 77)));

        var r = Run("resign", tampered, "--key", PrivateKey, "--out", _dir.File("out.jcfw"), "--trusted", TrustedDir);
        Assert.Equal(2, r.Code);
        Assert.Contains("HashMismatch", r.Err, StringComparison.Ordinal);
        Assert.False(File.Exists(_dir.File("out.jcfw")));

        var emptyTrust = _dir.File("empty");
        Directory.CreateDirectory(emptyTrust);
        r = Run("resign", jcfw, "--key", PrivateKey, "--out", _dir.File("out.jcfw"), "--trusted", emptyTrust);
        Assert.Equal(2, r.Code);
        Assert.Contains("UntrustedKey", r.Err, StringComparison.Ordinal);
    }

    [Fact]
    public void PackRefusesVersionMismatchUnlessAllowed()
    {
        KeyGen();
        var build = FakeBuild(appVersion: "9158e39-dirty", projectVersion: "9158e39-dirty");

        var noVersion = Run("pack", "--build", build, "--key", PrivateKey, "--out", _dir.File("a.jcfw"));
        Assert.Equal(1, noVersion.Code);
        Assert.Contains("SemVer", noVersion.Err, StringComparison.Ordinal);

        var mismatch = Run("pack", "--build", build, "--key", PrivateKey, "--out", _dir.File("b.jcfw"), "--version", "1.0.0");
        Assert.Equal(2, mismatch.Code);
        Assert.Contains("PROJECT_VER", mismatch.Err, StringComparison.Ordinal);

        var allowed = Run("pack", "--build", build, "--key", PrivateKey, "--out", _dir.File("c.jcfw"), "--version", "1.0.0", "--allow-version-mismatch");
        Assert.True(allowed.Code == 0, allowed.Err);
        Assert.Contains("warning", allowed.Err, StringComparison.Ordinal);
    }

    [Fact]
    public void PackRejectsPublicKeyAndMissingBuild()
    {
        KeyGen();
        Assert.Equal(2, Run("pack", "--build", FakeBuild(), "--key", Path.Combine(KeyDir, "public.pem"), "--out", _dir.File("x.jcfw")).Code);
        Assert.Equal(2, Run("pack", "--build", _dir.File("nope"), "--key", PrivateKey, "--out", _dir.File("x.jcfw")).Code);
    }

    [Fact]
    public void FeedCreateUpdateAndVerify()
    {
        KeyGen();
        var build = FakeBuild();
        var jcfw = _dir.File("joyconesp-1.2.3.jcfw");
        Assert.Equal(0, Run("pack", "--build", build, "--key", PrivateKey, "--out", jcfw).Code);
        var feed = _dir.File("feed/firmware-feed.json");

        var r = Run("feed", "--feed", feed, "--key", PrivateKey, "--add", jcfw, "--url", "https://example.test/v1.2.3/joyconesp-1.2.3.jcfw", "--channel", "beta", "--trusted", TrustedDir);
        Assert.True(r.Code == 0, r.Err);
        r = Run("feed", "--feed", feed, "--key", PrivateKey, "--add", jcfw, "--url", "https://example.test/v1.2.3/joyconesp-1.2.3.jcfw", "--channel", "stable", "--trusted", TrustedDir);
        Assert.True(r.Code == 0, r.Err);
        // Re-adding the same version and channel replaces the entry.
        r = Run("feed", "--feed", feed, "--key", PrivateKey, "--add", jcfw, "--url", "https://example.test/v1.2.3/joyconesp-1.2.3.jcfw", "--trusted", TrustedDir);
        Assert.True(r.Code == 0, r.Err);

        Assert.Equal(64, File.ReadAllBytes(feed + ".sig").Length);
        var verify = Run("verify", feed, "--trusted", TrustedDir);
        Assert.True(verify.Code == 0, verify.Err);
        Assert.Contains("VALID feed", verify.Out, StringComparison.Ordinal);

        var keys = TrustedKeys.FromDirectory(TrustedDir);
        var doc = Updates.FirmwareFeedClient.VerifyFeed(File.ReadAllBytes(feed), File.ReadAllBytes(feed + ".sig"), File.ReadAllText(feed + ".keyid"), keys);
        var releases = Updates.FirmwareFeedClient.ParseReleases(doc);
        Assert.Equal(2, releases.Count);
        var stable = Assert.Single(releases, x => x.Channel == UpdateChannel.Stable);
        Assert.Equal(new FileInfo(jcfw).Length, stable.Size);

        // Tampering with the feed breaks it.
        File.WriteAllText(feed, File.ReadAllText(feed).Replace("1.2.3", "1.2.4", StringComparison.Ordinal));
        Assert.Equal(2, Run("verify", feed, "--trusted", TrustedDir).Code);
    }

    [Fact]
    public void FeedRefusesHttpUrl()
    {
        KeyGen();
        var jcfw = _dir.File("fw.jcfw");
        Assert.Equal(0, Run("pack", "--build", FakeBuild(), "--key", PrivateKey, "--out", jcfw).Code);
        Assert.Equal(1, Run("feed", "--feed", _dir.File("f.json"), "--key", PrivateKey, "--add", jcfw, "--url", "http://example.test/fw.jcfw").Code);
    }

    [Fact]
    public void ReadsAppDescriptionFromImage()
    {
        var app = new byte[200];
        BinaryPrimitives.WriteUInt32LittleEndian(app.AsSpan(32), 0xABCD5432);
        Encoding.ASCII.GetBytes("1.0.0").CopyTo(app, 48);
        Encoding.ASCII.GetBytes("joycon_esp").CopyTo(app, 80);
        Assert.Equal(("1.0.0", "joycon_esp"), EspIdfBuild.ReadAppDescription(app));
        Assert.Equal((null, null), EspIdfBuild.ReadAppDescription(new byte[200]));
    }
}
