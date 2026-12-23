using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace JoyConEsp.SignTool;

/// <summary>One image from an ESP-IDF build.</summary>
/// <param name="Name">Manifest name ("bootloader", "partition-table", "app", …).</param>
/// <param name="FileName">File name inside the package.</param>
/// <param name="Offset">Flash offset.</param>
/// <param name="Data">Image bytes.</param>
public sealed record EspIdfImage(string Name, string FileName, uint Offset, byte[] Data);

/// <summary>Reads the outputs of <c>idf.py build</c>: <c>flasher_args.json</c> and <c>project_description.json</c>.</summary>
public sealed class EspIdfBuild
{
    private const uint AppDescMagic = 0xABCD5432;

    private EspIdfBuild()
    {
    }

    /// <summary>Images in flash order.</summary>
    public required IReadOnlyList<EspIdfImage> Images { get; init; }

    /// <summary>"dio".</summary>
    public required string FlashMode { get; init; }

    /// <summary>"40m".</summary>
    public required string FlashFrequency { get; init; }

    /// <summary>"4MB".</summary>
    public required string FlashSize { get; init; }

    /// <summary>Target chip ("esp32").</summary>
    public required string Chip { get; init; }

    /// <summary>project_version from project_description.json, if present.</summary>
    public string? ProjectVersion { get; init; }

    /// <summary>The version string embedded in the app image (esp_app_desc_t, = PROJECT_VER), if found.</summary>
    public string? AppDescVersion { get; init; }

    /// <summary>Project name from the app image.</summary>
    public string? AppDescProjectName { get; init; }

    /// <summary>Non-fatal findings (for example a bootloader header that disagrees with flash_settings).</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>Loads a build directory. Throws <see cref="InvalidOperationException"/> with a readable message.</summary>
    public static EspIdfBuild Load(string buildDirectory)
    {
        var dir = Path.GetFullPath(buildDirectory);
        var flasherArgsPath = Path.Combine(dir, "flasher_args.json");
        if (!File.Exists(flasherArgsPath))
        {
            throw new InvalidOperationException($"{flasherArgsPath} not found. Run 'idf.py build' first, or pass the right --build folder.");
        }

        using var flasherArgs = JsonDocument.Parse(File.ReadAllBytes(flasherArgsPath));
        var root = flasherArgs.RootElement;

        var settings = root.GetProperty("flash_settings");
        var mode = settings.GetProperty("flash_mode").GetString() ?? throw new InvalidOperationException("flash_mode missing");
        var freq = settings.GetProperty("flash_freq").GetString() ?? throw new InvalidOperationException("flash_freq missing");
        var size = settings.GetProperty("flash_size").GetString() ?? throw new InvalidOperationException("flash_size missing");

        var chip = root.TryGetProperty("extra_esptool_args", out var extra) && extra.TryGetProperty("chip", out var c) ? c.GetString() ?? "" : "";

        // Names come from the top-level objects that have "offset" and "file" (bootloader, app, partition-table, otadata).
        var namesByOffset = new Dictionary<uint, string>();
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Object &&
                prop.Value.TryGetProperty("offset", out var off) && prop.Value.TryGetProperty("file", out _))
            {
                if (prop.Value.TryGetProperty("encrypted", out var enc) && string.Equals(enc.GetString(), "true", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Image '{prop.Name}' is marked encrypted; flash encryption isn't supported by the companion flasher.");
                }

                namesByOffset[ParseOffset(off.GetString())] = prop.Name;
            }
        }

        var images = new List<EspIdfImage>();
        var fileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in root.GetProperty("flash_files").EnumerateObject())
        {
            var offset = ParseOffset(f.Name);
            var rel = f.Value.GetString() ?? throw new InvalidOperationException($"flash_files[{f.Name}] is empty");
            var path = Path.GetFullPath(Path.Combine(dir, rel));
            if (!File.Exists(path))
            {
                throw new InvalidOperationException($"{path} not found (listed in flasher_args.json).");
            }

            var fileName = Path.GetFileName(path);
            if (!fileNames.Add(fileName))
            {
                throw new InvalidOperationException($"Two images are called '{fileName}'; package entries must have unique names.");
            }

            var name = namesByOffset.TryGetValue(offset, out var n) ? n : Path.GetFileNameWithoutExtension(fileName);
            images.Add(new EspIdfImage(name, fileName, offset, File.ReadAllBytes(path)));
        }

        images.Sort((a, b) => a.Offset.CompareTo(b.Offset));

        string? projectVersion = null;
        var descPath = Path.Combine(dir, "project_description.json");
        if (File.Exists(descPath))
        {
            using var desc = JsonDocument.Parse(File.ReadAllBytes(descPath));
            if (desc.RootElement.TryGetProperty("project_version", out var pv))
            {
                projectVersion = pv.GetString();
            }
        }

        var warnings = new List<string>();
        string? appVersion = null;
        string? appName = null;
        var app = images.FirstOrDefault(i => i.Name == "app");
        if (app is not null)
        {
            (appVersion, appName) = ReadAppDescription(app.Data);
            if (app.Data.Length == 0 || app.Data[0] != 0xE9)
            {
                warnings.Add("The app image doesn't start with the ESP image magic byte 0xE9.");
            }
        }

        var bootloader = images.FirstOrDefault(i => i.Name == "bootloader");
        if (bootloader is not null)
        {
            CheckBootloaderHeader(bootloader.Data, mode, freq, size, warnings);
        }

        return new EspIdfBuild
        {
            Images = images,
            FlashMode = mode,
            FlashFrequency = freq,
            FlashSize = size,
            Chip = chip,
            ProjectVersion = projectVersion,
            AppDescVersion = appVersion,
            AppDescProjectName = appName,
            Warnings = warnings,
        };
    }

    /// <summary>Reads esp_app_desc_t (version and project name) from an app image, if present.</summary>
    public static (string? Version, string? ProjectName) ReadAppDescription(byte[] app)
    {
        // esp_image_header_t (24 bytes) + first segment header (8 bytes), then esp_app_desc_t:
        // magic u32, secure_version u32, reserved u32[2], version char[32], project_name char[32], ...
        const int Desc = 24 + 8;
        if (app.Length < Desc + 80 || BinaryPrimitives.ReadUInt32LittleEndian(app.AsSpan(Desc)) != AppDescMagic)
        {
            return (null, null);
        }

        return (CString(app.AsSpan(Desc + 16, 32)), CString(app.AsSpan(Desc + 48, 32)));
    }

    private static string CString(ReadOnlySpan<byte> s)
    {
        var end = s.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end >= 0 ? s[..end] : s);
    }

    private static uint ParseOffset(string? text)
    {
        var s = (text ?? "").Trim();
        var ok = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? uint.TryParse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)
            : uint.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out v);
        return ok ? v : throw new InvalidOperationException($"Invalid flash offset '{text}' in flasher_args.json.");
    }

    private static void CheckBootloaderHeader(byte[] bl, string mode, string freq, string size, List<string> warnings)
    {
        if (bl.Length < 4 || bl[0] != 0xE9)
        {
            warnings.Add("The bootloader image doesn't start with the ESP image magic byte 0xE9.");
            return;
        }

        string? hMode = bl[2] switch { 0 => "qio", 1 => "qout", 2 => "dio", 3 => "dout", _ => null };
        string? hSize = (bl[3] >> 4) switch { 0 => "1MB", 1 => "2MB", 2 => "4MB", 3 => "8MB", 4 => "16MB", 5 => "32MB", 6 => "64MB", 7 => "128MB", _ => null };
        string? hFreq = (bl[3] & 0xF) switch { 0 => "40m", 1 => "26m", 2 => "20m", 0xF => "80m", _ => null };
        if (hMode != mode || hSize != size || hFreq != freq)
        {
            warnings.Add($"The bootloader header says {hMode}/{hFreq}/{hSize} but flasher_args.json says {mode}/{freq}/{size}. The package writes the bootloader unchanged.");
        }
    }
}
