using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using JoyConEsp.Companion.Firmware.Packaging;

namespace JoyConEsp.Companion.Firmware.Tests.Fakes;

/// <summary>Builds signed (and deliberately broken) packages for tests.</summary>
internal static class TestPackages
{
    public static ECDsa NewKey() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public static TrustedKeys Trust(params ECDsa[] keys) => new(keys.Select(k => k.ExportSubjectPublicKeyInfoPem()));

    public static FirmwarePackageReader Reader(TrustedKeys keys, string appVersion = "1.0.0") =>
        new(keys, SemVersion.Parse(appVersion), [1]);

    /// <summary>Deterministic pseudo-firmware: compressible but not trivial.</summary>
    public static byte[] FakeImage(int size, int seed)
    {
        var data = new byte[size];
        var rng = new Random(seed);
        for (var i = 0; i < size; i++)
        {
            data[i] = (i / 64 % 3) switch
            {
                0 => (byte)rng.Next(256),
                1 => (byte)(i & 0xFF),
                _ => 0xFF,
            };
        }

        data[0] = 0xE9;
        return data;
    }

    public static (FirmwareManifest Manifest, Dictionary<string, byte[]> Files) Sample(string version = "1.0.0", int appSize = 150_000)
    {
        var files = new Dictionary<string, byte[]>
        {
            ["bootloader.bin"] = FakeImage(26_144, 1),
            ["partition-table.bin"] = FakeImage(3072, 2),
            ["joycon_esp.bin"] = FakeImage(appSize, 3),
        };
        var manifest = new FirmwareManifest
        {
            Format = 1,
            Product = "joyconesp",
            Version = version,
            Chip = "esp32",
            Protocol = 1,
            MinAppVersion = "1.0.0",
            CreatedUtc = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero),
            ReleaseNotes = "Test release.",
            Flash = new FirmwareManifestFlash { Mode = "dio", Freq = "40m", Size = "4MB" },
            Images =
            [
                new FirmwareManifestImage { Name = "bootloader", File = "bootloader.bin", Offset = 0x1000 },
                new FirmwareManifestImage { Name = "partition-table", File = "partition-table.bin", Offset = 0x8000 },
                new FirmwareManifestImage { Name = "app", File = "joycon_esp.bin", Offset = 0x10000 },
            ],
        };
        return (manifest, files);
    }

    /// <summary>A correctly signed package, optionally with a changed manifest (still signed).</summary>
    public static byte[] Build(ECDsa key, Action<FirmwareManifest>? mutate = null, string version = "1.0.0", int appSize = 150_000)
    {
        var (m, files) = Sample(version, appSize);
        mutate?.Invoke(m);
        using var ms = new MemoryStream();
        FirmwarePackageWriter.Write(ms, m, files, key);
        return ms.ToArray();
    }

    /// <summary>A zip with exactly these entries, in order.</summary>
    public static byte[] Zip(IEnumerable<KeyValuePair<string, byte[]>> entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in entries)
            {
                var e = zip.CreateEntry(name, CompressionLevel.Fastest);
                using var s = e.Open();
                s.Write(data);
            }
        }

        return ms.ToArray();
    }

    /// <summary>Reads a package's entries so a test can change some and re-zip.</summary>
    public static List<KeyValuePair<string, byte[]>> Entries(byte[] package)
    {
        using var zip = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read);
        var list = new List<KeyValuePair<string, byte[]>>();
        foreach (var e in zip.Entries)
        {
            using var s = e.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            list.Add(new(e.FullName, ms.ToArray()));
        }

        return list;
    }

    public static byte[] Replace(byte[] package, string entry, byte[] data) =>
        Zip(Entries(package).Select(e => e.Key == entry ? new KeyValuePair<string, byte[]>(entry, data) : e));

    public static byte[] Sign(byte[] data, ECDsa key) => FirmwarePackageWriter.Sign(data, key);

    public static string KeyId(ECDsa key) => TrustedKeys.ComputeKeyId(key);

    public static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);
}

/// <summary>Collects progress synchronously (no SynchronizationContext).</summary>
internal sealed class SyncProgress<T>(Action<T>? onReport = null) : IProgress<T>
{
    private readonly object _lock = new();

    public List<T> Reports { get; } = [];

    public void Report(T value)
    {
        lock (_lock)
        {
            Reports.Add(value);
        }

        onReport?.Invoke(value);
    }
}

/// <summary>A temp folder deleted on dispose.</summary>
internal sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "jcfw-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
