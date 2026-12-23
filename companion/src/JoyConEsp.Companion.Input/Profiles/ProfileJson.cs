using System.Text.Json;
using System.Text.Json.Serialization;

namespace JoyConEsp.Companion.Input.Profiles;

/// <summary>
/// JSON settings for profile files: camelCase, indented, enums as strings (flags as "A, B"),
/// tolerant reading (comments, trailing commas, case-insensitive names, numbers in strings,
/// unknown properties ignored).
/// </summary>
public static class ProfileJson
{
    /// <summary>Shared, read-only serializer options.</summary>
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.AllowNamedFloatingPointLiterals,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            MaxDepth = 32,
        };
        o.Converters.Add(new JsonStringEnumConverter());
        o.MakeReadOnly(populateMissingResolver: true);
        return o;
    }

    /// <summary>Serialises a profile to UTF-8 JSON.</summary>
    public static byte[] Serialize(MappingProfile profile) => JsonSerializer.SerializeToUtf8Bytes(profile, Options);

    /// <summary>Parses a profile; throws <see cref="JsonException"/> if the JSON is invalid or empty.</summary>
    public static MappingProfile Deserialize(ReadOnlySpan<byte> utf8Json)
    {
        // Files edited in Notepad or written by PowerShell often start with a UTF-8 BOM.
        if (utf8Json.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            utf8Json = utf8Json[3..];
        }

        var p = JsonSerializer.Deserialize<MappingProfile>(utf8Json, Options) ?? throw new JsonException("The file contains no profile.");
        Normalize(p);
        return p;
    }

    /// <summary>Replaces nulls left by hand-edited files with defaults.</summary>
    public static void Normalize(MappingProfile p)
    {
        ArgumentNullException.ThrowIfNull(p);
        p.Name ??= "";
        p.Bindings ??= [];
        p.Bindings.RemoveAll(b => b is null);
        foreach (var b in p.Bindings)
        {
            b.Source ??= InputSource.Key(0);
            b.Target ??= new BindingTarget();
        }
        p.Sticks ??= new StickSettings();
        p.Mouse ??= new MouseMotionMapping();
        p.Gamepad ??= new GamepadSettings();
        p.Gamepad.ButtonMap?.RemoveAll(m => m is null);
        p.Gamepad.LeftStick ??= new PadStickMapping { Target = PadStickTarget.LeftStick };
        p.Gamepad.RightStick ??= new PadStickMapping { Target = PadStickTarget.RightStick };
        p.Macros ??= [];
        p.Macros.RemoveAll(m => m is null);
        foreach (var m in p.Macros)
        {
            m.Name ??= "";
            m.Steps ??= [];
            m.Steps.RemoveAll(s => s is null);
        }
    }
}

/// <summary>Deep copies and duplicates of profiles.</summary>
public static class ProfileCloner
{
    /// <summary>An exact deep copy (same ids, same <see cref="MappingProfile.IsBuiltIn"/>).</summary>
    public static MappingProfile DeepClone(MappingProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var copy = ProfileJson.Deserialize(ProfileJson.Serialize(profile));
        copy.IsBuiltIn = profile.IsBuiltIn;
        return copy;
    }

    /// <summary>
    /// A deep copy with new ids for the profile, its bindings and macros (macro references are
    /// remapped), a new name, and <see cref="MappingProfile.IsBuiltIn"/> false.
    /// </summary>
    public static MappingProfile Duplicate(MappingProfile profile, string newName)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var copy = DeepClone(profile);
        copy.Id = Guid.NewGuid();
        copy.Name = newName ?? "";
        copy.IsBuiltIn = false;

        var macroIds = new Dictionary<Guid, Guid>();
        foreach (var m in copy.Macros)
        {
            if (!macroIds.TryGetValue(m.Id, out var fresh))
            {
                fresh = Guid.NewGuid();
                macroIds[m.Id] = fresh;
            }
            m.Id = fresh;
        }
        foreach (var b in copy.Bindings)
        {
            b.Id = Guid.NewGuid();
            if (b.Target.MacroId is { } old && macroIds.TryGetValue(old, out var mapped)) b.Target.MacroId = mapped;
        }
        return copy;
    }
}
