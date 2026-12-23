using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace JoyConEsp.Companion.Firmware.Packaging;

/// <summary>The <c>manifest.json</c> of a .jcfw package (docs/FIRMWARE-PACKAGE.md). Property order is the file order.</summary>
public sealed class FirmwareManifest
{
    /// <summary>The only package format this app understands.</summary>
    public const int CurrentFormat = 1;

    /// <summary>Product id every JoyConESP package carries.</summary>
    public const string ProductId = "joyconesp";

    /// <summary>The chip JoyConESP firmware runs on.</summary>
    public const string SupportedChip = "esp32";

    /// <summary>Package format, 1.</summary>
    public int? Format { get; set; }

    /// <summary>"joyconesp".</summary>
    public string? Product { get; set; }

    /// <summary>Firmware version (SemVer 2.0), equal to what the firmware reports in HELLO.</summary>
    public string? Version { get; set; }

    /// <summary>"esp32".</summary>
    public string? Chip { get; set; }

    /// <summary>Companion protocol version the firmware speaks.</summary>
    public int? Protocol { get; set; }

    /// <summary>Oldest app version that may install this firmware.</summary>
    public string? MinAppVersion { get; set; }

    /// <summary>When the package was made (UTC).</summary>
    [JsonConverter(typeof(UtcTimestampConverter))]
    public DateTimeOffset? CreatedUtc { get; set; }

    /// <summary>Markdown release notes shown before installing.</summary>
    public string? ReleaseNotes { get; set; }

    /// <summary>SPI flash settings the images were built for.</summary>
    public FirmwareManifestFlash? Flash { get; set; }

    /// <summary>The images, each written at its offset.</summary>
    public List<FirmwareManifestImage>? Images { get; set; }
}

/// <summary><c>flash</c> object of the manifest.</summary>
public sealed class FirmwareManifestFlash
{
    /// <summary>"dio", "qio", "dout", "qout".</summary>
    public string? Mode { get; set; }

    /// <summary>"40m", "80m", "26m", "20m".</summary>
    public string? Freq { get; set; }

    /// <summary>"4MB".</summary>
    public string? Size { get; set; }
}

/// <summary>One entry of the manifest's <c>images</c> array.</summary>
public sealed class FirmwareManifestImage
{
    /// <summary>"bootloader", "partition-table", "app", …</summary>
    public string? Name { get; set; }

    /// <summary>File name inside the archive (no directories).</summary>
    public string? File { get; set; }

    /// <summary>Flash offset in bytes.</summary>
    public uint? Offset { get; set; }

    /// <summary>Exact size in bytes.</summary>
    public long? Size { get; set; }

    /// <summary>SHA-256 of the file, 64 hex digits.</summary>
    public string? Sha256 { get; set; }
}

/// <summary>Writes timestamps as "2026-12-22T10:00:00Z"; reads any ISO 8601 form.</summary>
public sealed class UtcTimestampConverter : JsonConverter<DateTimeOffset>
{
    /// <inheritdoc />
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var s = reader.GetString();
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var v)
            ? v
            : throw new JsonException($"'{s}' is not a valid timestamp.");
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
}
