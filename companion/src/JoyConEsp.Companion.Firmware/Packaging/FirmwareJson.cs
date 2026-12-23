using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JoyConEsp.Companion.Firmware.Updates;

namespace JoyConEsp.Companion.Firmware.Packaging;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true,
    NewLine = "\n",
    ReadCommentHandling = JsonCommentHandling.Disallow,
    AllowTrailingCommas = false)]
[JsonSerializable(typeof(FirmwareManifest))]
[JsonSerializable(typeof(FirmwareFeedDocument))]
internal sealed partial class FirmwareJsonContext : JsonSerializerContext;

/// <summary>Serialises manifests and feeds exactly as the app expects them (UTF-8 without BOM, LF newlines).</summary>
public static class FirmwareJson
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Serialises a manifest to UTF-8 bytes (no BOM). These exact bytes get signed.</summary>
    public static byte[] SerializeManifest(FirmwareManifest manifest) =>
        Utf8NoBom.GetBytes(JsonSerializer.Serialize(manifest, FirmwareJsonContext.Default.FirmwareManifest) + "\n");

    /// <summary>Parses a manifest. Throws <see cref="JsonException"/>.</summary>
    public static FirmwareManifest DeserializeManifest(ReadOnlySpan<byte> utf8) =>
        JsonSerializer.Deserialize(StripBom(utf8), FirmwareJsonContext.Default.FirmwareManifest) ?? throw new JsonException("The manifest is empty.");

    /// <summary>Serialises a feed to UTF-8 bytes (no BOM). These exact bytes get signed.</summary>
    public static byte[] SerializeFeed(FirmwareFeedDocument feed) =>
        Utf8NoBom.GetBytes(JsonSerializer.Serialize(feed, FirmwareJsonContext.Default.FirmwareFeedDocument) + "\n");

    /// <summary>Parses a feed. Throws <see cref="JsonException"/>.</summary>
    public static FirmwareFeedDocument DeserializeFeed(ReadOnlySpan<byte> utf8) =>
        JsonSerializer.Deserialize(StripBom(utf8), FirmwareJsonContext.Default.FirmwareFeedDocument) ?? throw new JsonException("The feed is empty.");

    private static ReadOnlySpan<byte> StripBom(ReadOnlySpan<byte> utf8) =>
        utf8.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? utf8[3..] : utf8;
}
