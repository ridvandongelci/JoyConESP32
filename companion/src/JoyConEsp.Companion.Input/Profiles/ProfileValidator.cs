using System.Globalization;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Input.Profiles;

/// <summary>Checks profiles for problems and fixes the ones that can be fixed automatically (on import).</summary>
public static class ProfileValidator
{
    /// <summary>Newest profile schema this build understands.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>Allowed ranges (inclusive).</summary>
    public static class Limits
    {
#pragma warning disable CS1591
        public const int TurboHzMin = 1, TurboHzMax = 30;
        public const float ModifierScaleMin = 0.1f, ModifierScaleMax = 1f;
        public const int RampMsMin = 0, RampMsMax = 2000;
        public const float SensitivityMin = 0.05f, SensitivityMax = 20f;
        public const float ExponentMin = 0.2f, ExponentMax = 5f;
        public const float AntiDeadzoneMin = 0f, AntiDeadzoneMax = 0.5f;
        public const float SmoothingMin = 0f, SmoothingMax = 0.9f;
        public const int DecayMsMin = 0, DecayMsMax = 1000;
        public const int PlayerIndexMin = -1, PlayerIndexMax = 3;
        public const float StickDeadzoneMin = 0f, StickDeadzoneMax = 0.9f;
        public const float TriggerThresholdMin = 0.05f, TriggerThresholdMax = 0.95f;
        public const float RumbleStrengthMin = 0f, RumbleStrengthMax = 1f;
        public const int StepMsMin = 10, StepMsMax = 60_000;
        public const int RepeatMin = 1, RepeatMax = 1000;
        public const int MaxBindings = 1000, MaxMacros = 200, MaxStepsPerMacro = 5000;
#pragma warning restore CS1591
    }

    /// <summary>Human-readable problems; empty when the profile is fine.</summary>
    public static IReadOnlyList<string> Validate(MappingProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var problems = new List<string>();
        void Add(string message) => problems.Add(message);

        if (string.IsNullOrWhiteSpace(profile.Name)) Add("The profile has no name.");
        else if (profile.Name.Length > 100) Add("The profile name is longer than 100 characters.");
        if (profile.SchemaVersion > CurrentSchemaVersion) Add($"The profile was made by a newer version of the app (schema {profile.SchemaVersion}).");
        if (profile.Id == Guid.Empty) Add("The profile has no id.");

        var macros = profile.Macros ?? [];
        var bindings = profile.Bindings ?? [];
        if (bindings.Count > Limits.MaxBindings) Add($"Too many bindings ({bindings.Count}, at most {Limits.MaxBindings}).");
        if (macros.Count > Limits.MaxMacros) Add($"Too many macros ({macros.Count}, at most {Limits.MaxMacros}).");

        var macroIds = new HashSet<Guid>();
        foreach (var m in macros)
        {
            if (m is null) continue;
            string name = string.IsNullOrWhiteSpace(m.Name) ? "(unnamed)" : m.Name;
            if (!macroIds.Add(m.Id)) Add($"Macro \"{name}\": another macro has the same id.");
            if (string.IsNullOrWhiteSpace(m.Name)) Add("A macro has no name.");
            var steps = m.Steps ?? [];
            if (steps.Count == 0) Add($"Macro \"{name}\" has no steps.");
            if (steps.Count > Limits.MaxStepsPerMacro) Add($"Macro \"{name}\" has too many steps ({steps.Count}).");
            if (m.Repeat is < Limits.RepeatMin or > Limits.RepeatMax) Add($"Macro \"{name}\": repeat count {m.Repeat} is outside {Limits.RepeatMin}..{Limits.RepeatMax}.");
            if (!Enum.IsDefined(m.PlayMode)) Add($"Macro \"{name}\": unknown play mode.");
            for (int i = 0; i < steps.Count; i++)
            {
                var s = steps[i];
                if (s is null) continue;
                if (s.DurationMs is < Limits.StepMsMin or > Limits.StepMsMax) Add($"Macro \"{name}\", step {i + 1}: duration {s.DurationMs} ms is outside {Limits.StepMsMin}..{Limits.StepMsMax}.");
                if (!StickOk(s.LeftStick) || !StickOk(s.RightStick)) Add($"Macro \"{name}\", step {i + 1}: stick values must be between -1 and 1.");
                if (!ButtonsOk(s.Buttons)) Add($"Macro \"{name}\", step {i + 1}: unknown buttons.");
            }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < bindings.Count; i++)
        {
            var b = bindings[i];
            if (b is null) continue;
            string where = b.Source is null ? $"Binding {i + 1}" : $"Binding \"{InputNames.Describe(b.Source)}\"";
            if (b.Source is null) { Add($"{where} has no input."); continue; }
            if (b.Target is null) { Add($"{where} has no target."); continue; }
            if (!SourceOk(b.Source)) Add($"{where}: the input code {b.Source.Code} isn't valid for {b.Source.Kind}.");
            if (!Enum.IsDefined(b.Mode)) Add($"{where}: unknown mode.");
            if (b.Mode == BindingMode.Turbo && b.TurboHz is < Limits.TurboHzMin or > Limits.TurboHzMax)
                Add($"{where}: turbo rate {b.TurboHz} Hz is outside {Limits.TurboHzMin}..{Limits.TurboHzMax}.");

            switch (b.Target.Kind)
            {
                case TargetKind.Button:
                    if (b.Target.Button == SwitchButton.None) Add($"{where} targets no button.");
                    else if (!ButtonsOk(b.Target.Button)) Add($"{where} targets an unknown button.");
                    break;
                case TargetKind.StickDirection:
                    if (!Enum.IsDefined(b.Target.Stick) || !Enum.IsDefined(b.Target.Direction)) Add($"{where}: unknown stick or direction.");
                    break;
                case TargetKind.Macro:
                    if (b.Target.MacroId is not { } id) Add($"{where} targets no macro.");
                    else if (!macroIds.Contains(id)) Add($"{where} targets a macro that doesn't exist.");
                    break;
                case TargetKind.Action:
                    if (b.Target.Action == EngineAction.None) Add($"{where} targets no action.");
                    else if (!Enum.IsDefined(b.Target.Action)) Add($"{where}: unknown action.");
                    break;
                default:
                    Add($"{where}: unknown target kind.");
                    break;
            }

            if (!seen.Add(BindingKey(b))) Add($"{where} is listed twice with the same target.");
        }

        var st = profile.Sticks;
        if (st is not null)
        {
            Range(problems, "Walk speed (stick modifier scale)", st.ModifierScale, Limits.ModifierScaleMin, Limits.ModifierScaleMax);
            if (st.RampMs is < Limits.RampMsMin or > Limits.RampMsMax) Add($"Stick ramp {st.RampMs} ms is outside {Limits.RampMsMin}..{Limits.RampMsMax}.");
        }

        var mo = profile.Mouse;
        if (mo is not null)
        {
            if (!Enum.IsDefined(mo.Target)) Add("Unknown mouse motion target.");
            Range(problems, "Mouse sensitivity", mo.Sensitivity, Limits.SensitivityMin, Limits.SensitivityMax);
            Range(problems, "Mouse curve exponent", mo.Exponent, Limits.ExponentMin, Limits.ExponentMax);
            Range(problems, "Mouse anti-deadzone", mo.AntiDeadzone, Limits.AntiDeadzoneMin, Limits.AntiDeadzoneMax);
            Range(problems, "Mouse smoothing", mo.Smoothing, Limits.SmoothingMin, Limits.SmoothingMax);
            if (mo.DecayMs is < Limits.DecayMsMin or > Limits.DecayMsMax) Add($"Mouse decay {mo.DecayMs} ms is outside {Limits.DecayMsMin}..{Limits.DecayMsMax}.");
        }

        var gp = profile.Gamepad;
        if (gp is not null)
        {
            if (gp.PlayerIndex is < Limits.PlayerIndexMin or > Limits.PlayerIndexMax) Add($"Gamepad player index {gp.PlayerIndex} is outside {Limits.PlayerIndexMin}..{Limits.PlayerIndexMax}.");
            Range(problems, "Gamepad stick deadzone", gp.StickDeadzone, Limits.StickDeadzoneMin, Limits.StickDeadzoneMax);
            Range(problems, "Gamepad trigger threshold", gp.TriggerThreshold, Limits.TriggerThresholdMin, Limits.TriggerThresholdMax);
            Range(problems, "Gamepad rumble strength", gp.RumbleStrength, Limits.RumbleStrengthMin, Limits.RumbleStrengthMax);
        }

        return problems;
    }

    /// <summary>
    /// Fixes what can be fixed without guessing: clamps numbers into range, drops bindings with no
    /// valid target or input, exact duplicates and references to missing macros, gives unnamed
    /// macros a name. Returns what it changed (for the log).
    /// </summary>
    public static IReadOnlyList<string> Sanitize(MappingProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ProfileJson.Normalize(profile);
        var fixes = new List<string>();

        var macroIds = new HashSet<Guid>();
        profile.Macros.RemoveAll(m =>
        {
            if (macroIds.Add(m.Id)) return false;
            fixes.Add($"Removed macro \"{m.Name}\" with a duplicate id.");
            return true;
        });
        foreach (var m in profile.Macros)
        {
            if (string.IsNullOrWhiteSpace(m.Name)) { m.Name = "Macro"; fixes.Add("Named an unnamed macro."); }
            m.Repeat = ClampInt(m.Repeat, Limits.RepeatMin, Limits.RepeatMax, fixes, "macro repeat");
            if (!Enum.IsDefined(m.PlayMode)) m.PlayMode = MacroPlayMode.Once;
            if (m.Steps.Count > Limits.MaxStepsPerMacro) m.Steps.RemoveRange(Limits.MaxStepsPerMacro, m.Steps.Count - Limits.MaxStepsPerMacro);
            foreach (var s in m.Steps)
            {
                s.DurationMs = ClampInt(s.DurationMs, Limits.StepMsMin, Limits.StepMsMax, fixes, "macro step duration");
                s.Buttons &= AllButtons;
                s.LeftStick = ClampStick(s.LeftStick);
                s.RightStick = ClampStick(s.RightStick);
            }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        profile.Bindings.RemoveAll(b =>
        {
            string? why = null;
            if (!SourceOk(b.Source)) why = "an invalid input";
            else if (b.Target.Kind == TargetKind.Button && (b.Target.Button & AllButtons) == SwitchButton.None) why = "no button";
            else if (b.Target.Kind == TargetKind.Macro && (b.Target.MacroId is not { } id || !macroIds.Contains(id))) why = "a missing macro";
            else if (b.Target.Kind == TargetKind.Action && (b.Target.Action == EngineAction.None || !Enum.IsDefined(b.Target.Action))) why = "no action";
            else if (!Enum.IsDefined(b.Target.Kind)) why = "an unknown target";
            else if (!seen.Add(BindingKey(b))) why = "a duplicate";
            if (why is null) return false;
            fixes.Add($"Removed a binding with {why}.");
            return true;
        });
        if (profile.Bindings.Count > Limits.MaxBindings) profile.Bindings.RemoveRange(Limits.MaxBindings, profile.Bindings.Count - Limits.MaxBindings);
        foreach (var b in profile.Bindings)
        {
            if (b.Id == Guid.Empty) b.Id = Guid.NewGuid();
            b.Target.Button &= AllButtons;
            if (!Enum.IsDefined(b.Mode)) b.Mode = BindingMode.Hold;
            b.TurboHz = ClampInt(b.TurboHz, Limits.TurboHzMin, Limits.TurboHzMax, fixes, "turbo rate");
        }

        var st = profile.Sticks;
        st.ModifierScale = ClampF(st.ModifierScale, Limits.ModifierScaleMin, Limits.ModifierScaleMax, 0.5f, fixes, "walk speed");
        st.RampMs = ClampInt(st.RampMs, Limits.RampMsMin, Limits.RampMsMax, fixes, "stick ramp");

        var mo = profile.Mouse;
        if (!Enum.IsDefined(mo.Target)) mo.Target = MouseMotionTarget.None;
        mo.Sensitivity = ClampF(mo.Sensitivity, Limits.SensitivityMin, Limits.SensitivityMax, 1f, fixes, "mouse sensitivity");
        mo.Exponent = ClampF(mo.Exponent, Limits.ExponentMin, Limits.ExponentMax, 1f, fixes, "mouse curve");
        mo.AntiDeadzone = ClampF(mo.AntiDeadzone, Limits.AntiDeadzoneMin, Limits.AntiDeadzoneMax, 0.15f, fixes, "anti-deadzone");
        mo.Smoothing = ClampF(mo.Smoothing, Limits.SmoothingMin, Limits.SmoothingMax, 0.3f, fixes, "smoothing");
        mo.DecayMs = ClampInt(mo.DecayMs, Limits.DecayMsMin, Limits.DecayMsMax, fixes, "mouse decay");

        var gp = profile.Gamepad;
        gp.PlayerIndex = ClampInt(gp.PlayerIndex, Limits.PlayerIndexMin, Limits.PlayerIndexMax, fixes, "player index");
        gp.StickDeadzone = ClampF(gp.StickDeadzone, Limits.StickDeadzoneMin, Limits.StickDeadzoneMax, 0.12f, fixes, "stick deadzone");
        gp.TriggerThreshold = ClampF(gp.TriggerThreshold, Limits.TriggerThresholdMin, Limits.TriggerThresholdMax, 0.35f, fixes, "trigger threshold");
        gp.RumbleStrength = ClampF(gp.RumbleStrength, Limits.RumbleStrengthMin, Limits.RumbleStrengthMax, 1f, fixes, "rumble strength");
        if (gp.ButtonMap is { } map)
        {
            var seenPads = new HashSet<GamepadButton>();
            int before = map.Count;
            map.RemoveAll(m => m.Pad is < GamepadButton.A or > GamepadButton.Share || !seenPads.Add(m.Pad));
            if (map.Count != before) fixes.Add("Removed invalid or repeated gamepad layout entries.");
            for (int i = 0; i < map.Count; i++)
            {
                if ((map[i].Target & ~AllButtons) != 0) map[i] = map[i] with { Target = map[i].Target & AllButtons };
            }
        }
        foreach (var stick in new[] { gp.LeftStick, gp.RightStick })
        {
            if (!Enum.IsDefined(stick.Target)) { stick.Target = PadStickTarget.None; fixes.Add("Reset an unknown gamepad stick target."); }
        }

        return fixes;
    }

    /// <summary>Every defined button bit.</summary>
    public static SwitchButton AllButtons { get; } = Enum.GetValues<SwitchButton>().Aggregate(SwitchButton.None, (a, b) => a | b);

    private static bool ButtonsOk(SwitchButton b) => (b & ~AllButtons) == 0;

    private static bool StickOk(StickVector? v) =>
        v is not { } s || (float.IsFinite(s.X) && float.IsFinite(s.Y) && s.X is >= -1f and <= 1f && s.Y is >= -1f and <= 1f);

    private static StickVector? ClampStick(StickVector? v) => v is { } s
        ? new StickVector(float.IsFinite(s.X) ? Math.Clamp(s.X, -1f, 1f) : 0f, float.IsFinite(s.Y) ? Math.Clamp(s.Y, -1f, 1f) : 0f)
        : null;

    internal static bool SourceOk(InputSource? s) => s is not null && s.Kind switch
    {
        InputSourceKind.Key => s.Code is > 0 and < 255,
        InputSourceKind.MouseButton => s.Code is >= 0 and <= (int)MouseButton.X2,
        InputSourceKind.MouseWheel => s.Code is >= 0 and <= (int)WheelDirection.Right,
        InputSourceKind.GamepadButton => s.Code is >= 0 and <= (int)GamepadButton.Share,
        _ => false,
    };

    private static string BindingKey(Binding b) => string.Create(CultureInfo.InvariantCulture,
        $"{b.Source.Kind}:{b.Source.Code}>{b.Target.Kind}:{(uint)b.Target.Button}:{b.Target.Stick}:{b.Target.Direction}:{b.Target.MacroId}:{b.Target.Action}|{b.Mode}:{(b.Mode == BindingMode.Turbo ? b.TurboHz : 0)}");

    private static void Range(List<string> problems, string what, float value, float min, float max)
    {
        if (!float.IsFinite(value) || value < min || value > max)
            problems.Add(string.Create(CultureInfo.InvariantCulture, $"{what} {value:0.###} is outside {min:0.###}..{max:0.###}."));
    }

    private static int ClampInt(int value, int min, int max, List<string> fixes, string what)
    {
        int c = Math.Clamp(value, min, max);
        if (c != value) fixes.Add($"Clamped {what} to {c}.");
        return c;
    }

    private static float ClampF(float value, float min, float max, float fallback, List<string> fixes, string what)
    {
        float c = float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
        if (c != value) fixes.Add(string.Create(CultureInfo.InvariantCulture, $"Clamped {what} to {c:0.###}."));
        return c;
    }
}
