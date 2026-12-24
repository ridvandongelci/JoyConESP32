using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using JoyConEsp.Companion.Switch;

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
        if (p.Gamepad.ButtonMap is { } oldLayout)
        {
            MigrateButtonMap(p, oldLayout);
            p.Gamepad.ButtonMap = null;
        }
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

    /// <summary>
    /// Turns an old per-button gamepad layout into bindings: each gamepad button that pressed something
    /// other than its usual button gets a binding per Switch button. Buttons the layout turned off go
    /// back to their usual button (bind one to something else to stop it doing that).
    /// </summary>
    private static void MigrateButtonMap(MappingProfile p, List<PadButtonMapping> layout)
    {
        var usual = GamepadSettings.DefaultButtonMap(p.Gamepad.MatchButtonPositions).ToDictionary(m => m.Pad, m => m.Target);
        foreach (var entry in layout.Where(m => m is not null && m.Pad is >= GamepadButton.A and <= GamepadButton.Share).GroupBy(m => m.Pad))
        {
            var target = entry.Aggregate(SwitchButton.None, (a, m) => a | m.Target);
            if (target == SwitchButton.None || target == usual.GetValueOrDefault(entry.Key)) continue;
            var source = InputSource.Pad(entry.Key);
            foreach (var button in Enum.GetValues<SwitchButton>())
            {
                if (!BitOperations.IsPow2((uint)button) || (target & button) == 0) continue;
                if (p.Bindings.Any(b => b.Source == source && b.Target.Kind == TargetKind.Button && b.Target.Button == button)) continue;
                p.Bindings.Add(new Binding { Source = source, Target = BindingTarget.ForButton(button) });
            }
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
