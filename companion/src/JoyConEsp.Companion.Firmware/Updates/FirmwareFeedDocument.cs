using System.Text.Json.Serialization;
using JoyConEsp.Companion.Firmware.Packaging;

namespace JoyConEsp.Companion.Firmware.Updates;

/// <summary><c>firmware-feed.json</c> (docs/FIRMWARE-PACKAGE.md, "Update feed").</summary>
public sealed class FirmwareFeedDocument
{
    /// <summary>The only feed format this app understands.</summary>
    public const int CurrentFormat = 1;

    /// <summary>Feed format, 1.</summary>
    public int? Format { get; set; }

    /// <summary>When the feed was generated (UTC).</summary>
    [JsonConverter(typeof(UtcTimestampConverter))]
    public DateTimeOffset? GeneratedUtc { get; set; }

    /// <summary>Available firmware releases.</summary>
    public List<FirmwareFeedEntry>? Firmware { get; set; }
}

/// <summary>One release in the feed.</summary>
public sealed class FirmwareFeedEntry
{
    /// <summary>Firmware version (SemVer).</summary>
    public string? Version { get; set; }

    /// <summary>"stable" or "beta".</summary>
    public string? Channel { get; set; }

    /// <summary>Companion protocol version.</summary>
    public int? Protocol { get; set; }

    /// <summary>Oldest app version that may install it.</summary>
    public string? MinAppVersion { get; set; }

    /// <summary>HTTPS URL of the .jcfw file.</summary>
    public string? Url { get; set; }

    /// <summary>Size of the .jcfw file in bytes.</summary>
    public long? Size { get; set; }

    /// <summary>SHA-256 of the .jcfw file, 64 hex digits.</summary>
    public string? Sha256 { get; set; }

    /// <summary>Markdown release notes.</summary>
    public string? ReleaseNotes { get; set; }

    /// <summary>When it was published (UTC).</summary>
    [JsonConverter(typeof(UtcTimestampConverter))]
    public DateTimeOffset? PublishedUtc { get; set; }
}
