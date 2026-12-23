using System.Text;
using JoyConEsp.Companion.Firmware.Packaging;
using JoyConEsp.Companion.Firmware.Tests.Fakes;

namespace JoyConEsp.Companion.Firmware.Tests;

public sealed class PackageReaderTests : IDisposable
{
    private readonly System.Security.Cryptography.ECDsa _key = TestPackages.NewKey();
    private readonly TempDir _dir = new();

    public void Dispose()
    {
        _key.Dispose();
        _dir.Dispose();
    }

    private FirmwarePackage Read(byte[] package, bool allowUntrusted = false, string appVersion = "1.0.0", TrustedKeys? keys = null)
    {
        var path = _dir.File(Guid.NewGuid().ToString("N") + ".jcfw");
        File.WriteAllBytes(path, package);
        return TestPackages.Reader(keys ?? TestPackages.Trust(_key), appVersion).Read(path, allowUntrusted);
    }

    private FirmwareRejectReason Reject(byte[] package, bool allowUntrusted = false, string appVersion = "1.0.0", TrustedKeys? keys = null) =>
        Assert.Throws<FirmwarePackageException>(() => Read(package, allowUntrusted, appVersion, keys)).Reason;

    /// <summary>Re-signs a changed manifest so only the intended check fails.</summary>
    private byte[] WithManifest(byte[] package, Func<string, string> edit)
    {
        var entries = TestPackages.Entries(package);
        var manifest = Encoding.UTF8.GetBytes(edit(Encoding.UTF8.GetString(entries.First(e => e.Key == "manifest.json").Value)));
        var sig = TestPackages.Sign(manifest, _key);
        return TestPackages.Zip(entries.Select(e => e.Key switch
        {
            "manifest.json" => new KeyValuePair<string, byte[]>(e.Key, manifest),
            "manifest.sig" => new KeyValuePair<string, byte[]>(e.Key, sig),
            _ => e,
        }));
    }

    [Fact]
    public void ReadsValidPackage()
    {
        var bytes = TestPackages.Build(_key, version: "1.2.3-beta.1");
        var p = Read(bytes);

        Assert.Equal("1.2.3-beta.1", p.Version);
        Assert.Equal(1, p.ProtocolVersion);
        Assert.Equal("1.0.0", p.MinAppVersion);
        Assert.Equal("dio", p.FlashMode);
        Assert.Equal("40m", p.FlashFrequency);
        Assert.Equal("4MB", p.FlashSize);
        Assert.Equal("Test release.", p.ReleaseNotes);
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero), p.CreatedUtc);
        Assert.True(p.IsTrusted);
        Assert.Equal(TestPackages.KeyId(_key), p.KeyId);
        Assert.Equal(["bootloader", "partition-table", "app"], p.Images.Select(i => i.Name));
        Assert.Equal([0x1000u, 0x8000u, 0x10000u], p.Images.Select(i => i.Offset));
        var (_, files) = TestPackages.Sample();
        Assert.Equal(files["joycon_esp.bin"], p.Images[2].Data);
        Assert.EndsWith(".jcfw", p.SourcePath, StringComparison.Ordinal);
    }

    [Fact]
    public void WriterProducesSpecLayout()
    {
        var entries = TestPackages.Entries(TestPackages.Build(_key));
        Assert.Equal(["manifest.json", "manifest.sig", "manifest.keyid", "bootloader.bin", "partition-table.bin", "joycon_esp.bin"], entries.Select(e => e.Key));
        var manifest = entries[0].Value;
        Assert.False(manifest.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]), "manifest.json must not have a BOM");
        var json = Encoding.UTF8.GetString(manifest);
        Assert.Contains("\"minAppVersion\": \"1.0.0\"", json, StringComparison.Ordinal);
        Assert.Contains("\"createdUtc\": \"2026-12-22T10:00:00Z\"", json, StringComparison.Ordinal);
        Assert.Contains("\"offset\": 65536", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\n", json, StringComparison.Ordinal);
        Assert.Equal(64, entries[1].Value.Length);
        Assert.Equal(TestPackages.KeyId(_key), Encoding.ASCII.GetString(entries[2].Value));
    }

    [Fact]
    public void TamperedManifestIsBadSignature()
    {
        var bytes = TestPackages.Build(_key);
        var entries = TestPackages.Entries(bytes);
        var json = Encoding.UTF8.GetString(entries[0].Value).Replace("\"1.0.0\"", "\"9.9.9\"", StringComparison.Ordinal);
        var tampered = TestPackages.Replace(bytes, "manifest.json", Encoding.UTF8.GetBytes(json));
        Assert.Equal(FirmwareRejectReason.BadSignature, Reject(tampered));
    }

    [Fact]
    public void TruncatedSignatureIsBadSignature() =>
        Assert.Equal(FirmwareRejectReason.BadSignature, Reject(TestPackages.Replace(TestPackages.Build(_key), "manifest.sig", new byte[63])));

    [Fact]
    public void UntrustedKeyIsRejectedUnlessDeveloperMode()
    {
        using var other = TestPackages.NewKey();
        var bytes = TestPackages.Build(other);

        Assert.Equal(FirmwareRejectReason.UntrustedKey, Reject(bytes));

        var p = Read(bytes, allowUntrusted: true);
        Assert.False(p.IsTrusted);
        Assert.Equal(TestPackages.KeyId(other), p.KeyId);
    }

    [Fact]
    public void DeveloperModeStillChecksHashes()
    {
        using var other = TestPackages.NewKey();
        var bytes = TestPackages.Replace(TestPackages.Build(other), "joycon_esp.bin", TestPackages.FakeImage(150_000, 99));
        Assert.Equal(FirmwareRejectReason.HashMismatch, Reject(bytes, allowUntrusted: true));
    }

    [Fact]
    public void ModifiedImageIsHashMismatch()
    {
        var bytes = TestPackages.Build(_key);
        var image = TestPackages.FakeImage(150_000, 3);
        image[1000] ^= 0x01;
        Assert.Equal(FirmwareRejectReason.HashMismatch, Reject(TestPackages.Replace(bytes, "joycon_esp.bin", image)));
    }

    [Fact]
    public void ResizedImageIsHashMismatch() =>
        Assert.Equal(FirmwareRejectReason.HashMismatch, Reject(TestPackages.Replace(TestPackages.Build(_key), "joycon_esp.bin", TestPackages.FakeImage(150_001, 3))));

    [Theory]
    [InlineData("../evil.bin")]
    [InlineData("dir/evil.bin")]
    [InlineData("dir\\evil.bin")]
    [InlineData("C:evil.bin")]
    public void ZipSlipEntryIsMalformed(string entryName)
    {
        var entries = TestPackages.Entries(TestPackages.Build(_key));
        entries.Add(new(entryName, [1, 2, 3]));
        Assert.Equal(FirmwareRejectReason.Malformed, Reject(TestPackages.Zip(entries)));
    }

    [Fact]
    public void OversizePackageIsTooLarge()
    {
        var entries = TestPackages.Entries(TestPackages.Build(_key));
        entries.Add(new("padding.bin", new byte[17 * 1024 * 1024]));
        Assert.Equal(FirmwareRejectReason.TooLarge, Reject(TestPackages.Zip(entries)));
    }

    [Fact]
    public void WrongChipIsRejected() =>
        Assert.Equal(FirmwareRejectReason.WrongChip, Reject(TestPackages.Build(_key, m => m.Chip = "esp32s3")));

    [Fact]
    public void WrongProductIsMalformed() =>
        Assert.Equal(FirmwareRejectReason.Malformed, Reject(TestPackages.Build(_key, m => m.Product = "other")));

    [Fact]
    public void UnknownFormatIsMalformed() =>
        Assert.Equal(FirmwareRejectReason.Malformed, Reject(TestPackages.Build(_key, m => m.Format = 2)));

    [Fact]
    public void InvalidVersionIsMalformed() =>
        Assert.Equal(FirmwareRejectReason.Malformed, Reject(TestPackages.Build(_key, m => m.Version = "9158e39-dirty")));

    [Fact]
    public void AppTooOld()
    {
        var bytes = TestPackages.Build(_key, m => m.MinAppVersion = "1.1.0");
        var ex = Assert.Throws<FirmwarePackageException>(() => Read(bytes, appVersion: "1.0.5"));
        Assert.Equal(FirmwareRejectReason.AppTooOld, ex.Reason);
        Assert.Contains("Update the app", ex.Message, StringComparison.Ordinal);
        Assert.Equal("1.1.0", Read(bytes, appVersion: "1.1.0").MinAppVersion);
    }

    [Fact]
    public void ProtocolUnsupported() =>
        Assert.Equal(FirmwareRejectReason.ProtocolUnsupported, Reject(TestPackages.Build(_key, m => m.Protocol = 2)));

    [Fact]
    public void MissingAppImageIsMalformed() =>
        Assert.Equal(FirmwareRejectReason.Malformed, Reject(TestPackages.Build(_key, m => m.Images!.RemoveAt(2))));

    [Fact]
    public void AppAtWrongOffsetIsMalformed() =>
        Assert.Equal(FirmwareRejectReason.Malformed, Reject(TestPackages.Build(_key, m => m.Images![2].Offset = 0x20000)));

    [Fact]
    public void MissingImageFileIsMalformed()
    {
        var entries = TestPackages.Entries(TestPackages.Build(_key)).Where(e => e.Key != "partition-table.bin");
        Assert.Equal(FirmwareRejectReason.Malformed, Reject(TestPackages.Zip(entries)));
    }

    [Fact]
    public void OverlappingImagesAreMalformed() =>
        Assert.Equal(FirmwareRejectReason.Malformed, Reject(TestPackages.Build(_key, m => m.Images![1].Offset = 0x7000)));

    [Fact]
    public void UnalignedOffsetIsMalformed() =>
        Assert.Equal(FirmwareRejectReason.Malformed, Reject(TestPackages.Build(_key, m => m.Images![1].Offset = 0x8100)));

    [Fact]
    public void ImageBeyondFlashSizeIsMalformed() =>
        Assert.Equal(FirmwareRejectReason.Malformed, Reject(TestPackages.Build(_key, m => m.Flash!.Size = "256KB", appSize: 300_000)));

    [Fact]
    public void BadFlashModeIsMalformed() =>
        Assert.Equal(FirmwareRejectReason.Malformed, Reject(WithManifest(TestPackages.Build(_key), j => j.Replace("\"dio\"", "\"xyz\"", StringComparison.Ordinal))));

    [Fact]
    public void InvalidJsonIsMalformed() =>
        Assert.Equal(FirmwareRejectReason.Malformed, Reject(WithManifest(TestPackages.Build(_key), j => j[..^5])));

    [Fact]
    public void MissingManifestEntriesAreMalformed()
    {
        foreach (var name in new[] { "manifest.json", "manifest.sig", "manifest.keyid" })
        {
            var entries = TestPackages.Entries(TestPackages.Build(_key)).Where(e => e.Key != name);
            Assert.Equal(FirmwareRejectReason.Malformed, Reject(TestPackages.Zip(entries)));
        }
    }

    [Fact]
    public void DuplicateEntryIsMalformed()
    {
        var entries = TestPackages.Entries(TestPackages.Build(_key));
        entries.Add(entries[3]);
        Assert.Equal(FirmwareRejectReason.Malformed, Reject(TestPackages.Zip(entries)));
    }

    [Fact]
    public void NotAZipIsMalformed() => Assert.Equal(FirmwareRejectReason.Malformed, Reject(Encoding.ASCII.GetBytes("hello, not a zip")));

    [Fact]
    public void RawBinIsRejected()
    {
        var path = _dir.File("joycon_esp.bin");
        File.WriteAllBytes(path, TestPackages.FakeImage(1000, 1));
        var ex = Assert.Throws<FirmwarePackageException>(() => TestPackages.Reader(TestPackages.Trust(_key)).Read(path));
        Assert.Equal(FirmwareRejectReason.Malformed, ex.Reason);
        Assert.Contains(".jcfw", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void KeyIdMatchesSpec()
    {
        // First 8 bytes of SHA-256 over the DER SPKI, lowercase hex.
        var spki = _key.ExportSubjectPublicKeyInfo();
        var expected = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(spki)[..8]);
        Assert.Equal(expected, TrustedKeys.ComputeKeyId(_key));
        Assert.True(TrustedKeys.IsValidKeyId(expected));
    }

    [Fact]
    public void TrustedKeysRefusePrivateKeysAndOtherCurves()
    {
        Assert.Throws<ArgumentException>(() => new TrustedKeys([_key.ExportPkcs8PrivateKeyPem()]));
        using var p384 = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP384);
        Assert.Throws<ArgumentException>(() => new TrustedKeys([p384.ExportSubjectPublicKeyInfoPem()]));
    }

    [Fact]
    public void EmbeddedKeysIncludeTheDevKey()
    {
        var keys = TrustedKeys.LoadEmbedded();
        Assert.NotEmpty(keys.KeyIds);
        Assert.All(keys.KeyIds, id => Assert.True(TrustedKeys.IsValidKeyId(id)));
    }
}
