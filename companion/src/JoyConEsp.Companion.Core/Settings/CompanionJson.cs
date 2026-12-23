using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace JoyConEsp.Companion.Core.Settings;

/// <summary>The JSON settings every file the app writes uses (settings, amiibo index, profiles).</summary>
public static class CompanionJson
{
    /// <summary>
    /// camelCase, indented, enums as strings, comments and trailing commas allowed, unknown
    /// properties ignored. Read-only: copy it (<c>new JsonSerializerOptions(CompanionJson.Options)</c>) to change.
    /// </summary>
    public static JsonSerializerOptions Options { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DictionaryKeyPolicy = null,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            PropertyNameCaseInsensitive = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };
        options.Converters.Add(new JsonStringEnumConverter());
        options.MakeReadOnly();
        return options;
    }

    /// <summary>
    /// Skips a leading UTF-8 byte-order mark. Files edited in Notepad or written by PowerShell often have
    /// one, and System.Text.Json rejects it.
    /// </summary>
    public static ReadOnlySpan<byte> StripBom(ReadOnlySpan<byte> utf8) =>
        utf8.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? utf8[3..] : utf8;
}
