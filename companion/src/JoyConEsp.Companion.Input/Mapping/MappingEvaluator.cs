using JoyConEsp.Companion.Input.Profiles;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Input.Mapping;

/// <summary>
/// Applies a <see cref="MappingProfile"/> to <see cref="InputSnapshot"/>s, one tick at a time.
/// Stateful (toggles, turbo phase, wheel pulses, ramps, mouse smoothing, macros) and not
/// thread-safe: the engine drives it from its tick thread only. <see cref="Evaluate"/> doesn't allocate.
/// <para>Rules:</para>
/// <list type="bullet">
/// <item>Binding modes: Hold (while held), Toggle (each press flips), Turbo (press/release at TurboHz, 50% duty, starting pressed).</item>
/// <item>Keyboard stick directions are summed per stick; opposite directions cancel; diagonals are normalised to the circle when <see cref="StickSettings.NormalizeDiagonals"/>; <see cref="EngineAction.StickModifier"/> scales by <see cref="StickSettings.ModifierScale"/>; <see cref="StickSettings.RampMs"/> ramps the magnitude from 0 after the first key goes down.</item>
/// <item>A wheel notch is a <see cref="WheelPulseDuration"/> press, followed by a <see cref="WheelPulseGap"/> release before the next queued notch (so quick scrolling gives separate presses).</item>
/// <item>Gamepad passthrough (when enabled): sticks with a radial deadzone rescaled to full range, then inverted and routed per <see cref="GamepadSettings.LeftStick"/>/<see cref="GamepadSettings.RightStick"/> (to either stick, the D-pad, or nowhere); buttons and triggers (past the threshold) by position or by letter. A gamepad button or trigger that has a binding of its own does only what its bindings say, not its usual button; bindings work even with passthrough off.</item>
/// <item>Merging: buttons are OR-ed across all sources; per stick, the source with the larger magnitude wins (keys, mouse, gamepad); a running macro step that sets a stick overrides it.</item>
/// <item>Actions are reported in <see cref="TriggeredActions"/> on the press edge; <see cref="EngineAction.StickModifier"/> is a held state (<see cref="StickModifierActive"/>). ReleaseAll and RecenterGyro are also handled here.</item>
/// </list>
/// </summary>
public sealed class MappingEvaluator
{
    /// <summary>How long a wheel notch holds its binding.</summary>
    public static readonly TimeSpan WheelPulseDuration = TimeSpan.FromMilliseconds(60);

    /// <summary>Release time between two queued wheel notches.</summary>
    public static readonly TimeSpan WheelPulseGap = TimeSpan.FromMilliseconds(30);

    /// <summary>How long <see cref="EngineAction.RecenterGyro"/> forces zero rotation.</summary>
    public static readonly TimeSpan RecenterDuration = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Mouse → gyro base scale: °/s per (count/ms) at Sensitivity 1. 30 means one count turns the
    /// controller by 0.03°, about 95° per 10 cm of mouse travel at 800 DPI.
    /// </summary>
    public const float GyroBaseScale = 30f;

    /// <summary>Tick length assumed for the very first evaluation (ms).</summary>
    public const double NominalTickMs = 4.0;

    private const int MaxQueuedNotches = 10;
    private const float Diagonal = 0.70710677f;

    /// <summary>How far a stick routed to the D-pad must tilt on an axis to press that direction.</summary>
    private const float DPadThreshold = 0.5f;

    private static readonly SwitchButton[] s_byPosition = BuildPadMap(byPosition: true);
    private static readonly SwitchButton[] s_byLetter = BuildPadMap(byPosition: false);

    private struct CompiledBinding
    {
        public InputSourceKind Kind;
        public int Code;
        public TargetKind Target;
        public SwitchButton Button;
        public int StickBit;
        public int MacroIndex;
        public EngineAction Action;
        public BindingMode Mode;
        public double TurboPeriodMs;

        public bool PrevRaw;
        public bool PrevActive;
        public bool ToggleOn;
        public bool Latched;
        public TimeSpan TurboStart;
    }

    private struct WheelPulse
    {
        public int Pending;
        public bool Pressed;
        public TimeSpan PhaseEnd;
    }

    private readonly MacroPlayer _macros = new();
    private readonly MouseMotionFilter _mouse = new();
    private readonly List<EngineAction> _actions = new(8);
    private readonly WheelPulse[] _wheel = new WheelPulse[4];
    private MappingProfile _profile = null!;
    private CompiledBinding[] _bindings = [];
    /// <summary>Gamepad buttons (bit per <see cref="GamepadButton"/>) that have bindings, so passthrough skips them.</summary>
    private uint _boundPadButtons;
    private float _rampLeft, _rampRight;
    private TimeSpan? _lastNow;
    private TimeSpan _recenterUntil;
    private bool _latchHeldSources;

    /// <summary>Creates an evaluator for a profile (a private copy is taken).</summary>
    public MappingEvaluator(MappingProfile profile) => SetProfile(profile, latchHeldSources: false);

    /// <summary>The evaluator's private copy of the active profile. Don't modify it.</summary>
    public MappingProfile Profile => _profile;

    /// <summary>The macro player (for the engine's "play macro" button and tests).</summary>
    public MacroPlayer Macros => _macros;

    /// <summary>Actions whose binding went down during the last <see cref="Evaluate"/> (no StickModifier).</summary>
    public IReadOnlyList<EngineAction> TriggeredActions => _actions;

    /// <summary>False: macro bindings don't start macros (the licence). Set on the tick thread.</summary>
    public bool MacrosAllowed { get; set; } = true;

    /// <summary>True when, during the last <see cref="Evaluate"/>, a macro key was pressed while <see cref="MacrosAllowed"/> was false.</summary>
    public bool MacroBlocked { get; private set; }

    /// <summary>True while a StickModifier binding is held (as of the last evaluation).</summary>
    public bool StickModifierActive { get; private set; }

    /// <summary>
    /// Switches profile: a private copy is taken and all state is released (toggles, macros, ramps).
    /// With <paramref name="latchHeldSources"/>, inputs that are still held when the next tick runs
    /// are ignored until they're released, so the key that switched profile doesn't fire in the new one.
    /// </summary>
    public void SetProfile(MappingProfile profile, bool latchHeldSources = true)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var p = ProfileCloner.DeepClone(profile);
        p.Bindings ??= [];
        p.Macros ??= [];
        p.Sticks ??= new StickSettings();
        p.Mouse ??= new MouseMotionMapping();
        p.Gamepad ??= new GamepadSettings();

        _macros.Load(p.Macros);
        var compiled = new List<CompiledBinding>(p.Bindings.Count);
        foreach (var b in p.Bindings)
        {
            if (b?.Source is null || b.Target is null) continue;
            var c = new CompiledBinding
            {
                Kind = b.Source.Kind,
                Code = b.Source.Code,
                Target = b.Target.Kind,
                Button = b.Target.Button,
                StickBit = StickBit(b.Target.Stick, b.Target.Direction),
                MacroIndex = b.Target.MacroId is { } id ? _macros.IndexOf(id) : -1,
                Action = b.Target.Action,
                Mode = b.Mode,
                TurboPeriodMs = 1000.0 / Math.Clamp(b.TurboHz, 1, 30),
            };
            compiled.Add(c);
        }
        _bindings = [.. compiled];
        _boundPadButtons = 0;
        foreach (var c in compiled)
        {
            if (c.Kind == InputSourceKind.GamepadButton && (uint)c.Code < 32) _boundPadButtons |= 1u << c.Code;
        }
        _profile = p;
        ResetState();
        _latchHeldSources = latchHeldSources;
    }

    /// <summary>Releases everything: toggles off, macros stopped, wheel queue, ramps and mouse motion cleared.</summary>
    public void ReleaseAll()
    {
        for (int i = 0; i < _bindings.Length; i++)
        {
            _bindings[i].ToggleOn = false;
        }
        _macros.StopAll();
        Array.Clear(_wheel);
        _rampLeft = _rampRight = 0;
        _mouse.Reset();
    }

    private void ResetState()
    {
        for (int i = 0; i < _bindings.Length; i++)
        {
            ref var b = ref _bindings[i];
            b.PrevRaw = b.PrevActive = b.ToggleOn = b.Latched = false;
        }
        ReleaseAll();
        _actions.Clear();
        _recenterUntil = TimeSpan.Zero;
        StickModifierActive = false;
    }

    /// <summary>Computes the controller state for this tick.</summary>
    /// <param name="snapshot">Current input. Its mouse delta and wheel notches are "since the previous tick".</param>
    /// <param name="now">Current time (monotonic).</param>
    public ControllerInput Evaluate(InputSnapshot snapshot, TimeSpan now)
    {
        MacroBlocked = false;
        ArgumentNullException.ThrowIfNull(snapshot);
        _actions.Clear();
        double dtMs = _lastNow is { } last ? Math.Clamp((now - last).TotalMilliseconds, 0, 100) : NominalTickMs;
        _lastNow = now;

        var p = _profile;
        UpdateWheel(snapshot, now);

        SwitchButton buttons = SwitchButton.None;
        int stickBits = 0;
        bool modifier = false, releaseAll = false;
        bool latch = _latchHeldSources;
        _latchHeldSources = false;
        float threshold = p.Gamepad.TriggerThreshold;

        var bindings = _bindings;
        for (int i = 0; i < bindings.Length; i++)
        {
            ref var b = ref bindings[i];
            bool raw = IsDown(in b, snapshot, threshold);
            if (latch && raw) b.Latched = true;
            if (b.Latched)
            {
                if (raw)
                {
                    b.PrevRaw = true;
                    b.PrevActive = false;
                    continue;
                }
                b.Latched = false;
            }

            bool rising = raw && !b.PrevRaw;
            b.PrevRaw = raw;

            bool active;
            switch (b.Mode)
            {
                case BindingMode.Toggle:
                    if (rising) b.ToggleOn = !b.ToggleOn;
                    active = b.ToggleOn;
                    break;
                case BindingMode.Turbo:
                    if (rising) b.TurboStart = now;
                    active = raw && ((now - b.TurboStart).TotalMilliseconds % b.TurboPeriodMs) < b.TurboPeriodMs / 2;
                    break;
                default:
                    active = raw;
                    break;
            }

            bool pressed = active && !b.PrevActive;
            bool released = !active && b.PrevActive;
            b.PrevActive = active;

            switch (b.Target)
            {
                case TargetKind.Button:
                    if (active) buttons |= b.Button;
                    break;
                case TargetKind.StickDirection:
                    if (active) stickBits |= b.StickBit;
                    break;
                case TargetKind.Macro:
                    if (b.MacroIndex >= 0)
                    {
                        if (MacrosAllowed) _macros.OnTrigger(b.MacroIndex, pressed, released, now);
                        else if (pressed) MacroBlocked = true;
                    }
                    break;
                case TargetKind.Action:
                    if (b.Action == EngineAction.StickModifier)
                    {
                        modifier |= active;
                    }
                    else if (pressed && b.Action != EngineAction.None)
                    {
                        if (!_actions.Contains(b.Action)) _actions.Add(b.Action);
                        if (b.Action == EngineAction.ReleaseAll) releaseAll = true;
                        else if (b.Action == EngineAction.RecenterGyro) _recenterUntil = now + RecenterDuration;
                    }
                    break;
            }
        }

        if (releaseAll)
        {
            ReleaseAll();
            buttons = SwitchButton.None;
            stickBits = 0;
        }
        StickModifierActive = modifier;

        // Keyboard sticks.
        var sticks = p.Sticks;
        var keyLeft = KeyStick(stickBits & 0xF, sticks, modifier, dtMs, ref _rampLeft);
        var keyRight = KeyStick((stickBits >> 4) & 0xF, sticks, modifier, dtMs, ref _rampRight);

        // Mouse motion.
        var mouse = p.Mouse;
        StickVector mouseStick = StickVector.Center;
        MotionVector? gyro = null;
        switch (mouse.Target)
        {
            case MouseMotionTarget.LeftStick:
            case MouseMotionTarget.RightStick:
                mouseStick = _mouse.UpdateStick(snapshot.MouseDeltaX, snapshot.MouseDeltaY, now, dtMs, mouse);
                break;
            case MouseMotionTarget.Gyro:
                if (now < _recenterUntil)
                {
                    _mouse.Reset();
                    gyro = new MotionVector(0, 0, 0);
                }
                else
                {
                    gyro = _mouse.UpdateGyro(snapshot.MouseDeltaX, snapshot.MouseDeltaY, now, dtMs, mouse);
                }
                break;
            default:
                _mouse.Reset();
                break;
        }

        // Gamepad passthrough.
        StickVector padLeft = StickVector.Center, padRight = StickVector.Center;
        var gp = p.Gamepad;
        var pad = snapshot.Gamepad;
        if (gp.Enabled && pad.Connected)
        {
            float dz = Math.Clamp(float.IsFinite(gp.StickDeadzone) ? gp.StickDeadzone : 0f, 0f, 0.9f);
            RouteStick(ApplyRadialDeadzone(pad.LeftX, pad.LeftY, dz), gp.LeftStick, ref padLeft, ref padRight, ref buttons);
            RouteStick(ApplyRadialDeadzone(pad.RightX, pad.RightY, dz), gp.RightStick, ref padLeft, ref padRight, ref buttons);
            // A button with a binding of its own does only that (Buttons tab and the others).
            uint bound = _boundPadButtons;
            uint bits = pad.Buttons & ~bound;
            var map = gp.MatchButtonPositions || pad.NintendoLayout ? s_byPosition : s_byLetter;
            for (int i = 0; i < map.Length; i++)
            {
                if ((bits & (1u << i)) != 0) buttons |= map[i];
            }
            if (pad.LeftTrigger > threshold && (bound & GamepadState.Bit(GamepadButton.LeftTrigger)) == 0) buttons |= SwitchButton.ZL;
            if (pad.RightTrigger > threshold && (bound & GamepadState.Bit(GamepadButton.RightTrigger)) == 0) buttons |= SwitchButton.ZR;
        }

        // Macros.
        var frame = _macros.Update(now);
        buttons |= frame.Buttons;

        var left = Larger(keyLeft, padLeft);
        var right = Larger(keyRight, padRight);
        if (mouse.Target == MouseMotionTarget.LeftStick) left = Larger(left, mouseStick);
        else if (mouse.Target == MouseMotionTarget.RightStick) right = Larger(right, mouseStick);
        if (frame.LeftStick is { } ml) left = ml;
        if (frame.RightStick is { } mr) right = mr;

        return new ControllerInput(buttons, left, right, gyro);
    }

    /// <summary>Radial deadzone: below <paramref name="deadzone"/> → centre; above, rescaled so the edge of the deadzone is 0 and full tilt is 1.</summary>
    public static StickVector ApplyRadialDeadzone(float x, float y, float deadzone)
    {
        float m = MathF.Sqrt(x * x + y * y);
        if (m <= deadzone || m < 1e-6f) return StickVector.Center;
        float scaled = MathF.Min(1f, (m - deadzone) / (1f - deadzone));
        return new StickVector(x / m * scaled, y / m * scaled);
    }

    /// <summary>Switch button for an Xbox button: by position (A→B, B→A, X→Y, Y→X) or by letter.</summary>
    public static SwitchButton MapGamepadButton(GamepadButton button, bool byPosition)
    {
        var map = byPosition ? s_byPosition : s_byLetter;
        return (uint)button < (uint)map.Length ? map[(int)button] : SwitchButton.None;
    }

    /// <summary>A gamepad stick, after its dead zone, to where the profile sends it.</summary>
    private static void RouteStick(StickVector v, PadStickMapping? mapping, ref StickVector left, ref StickVector right, ref SwitchButton buttons)
    {
        if (mapping is null || v == StickVector.Center) return;
        if (mapping.InvertX) v = v with { X = -v.X };
        if (mapping.InvertY) v = v with { Y = -v.Y };
        switch (mapping.Target)
        {
            case PadStickTarget.LeftStick:
                left = Larger(left, v);
                break;
            case PadStickTarget.RightStick:
                right = Larger(right, v);
                break;
            case PadStickTarget.DPad:
                if (v.Y > DPadThreshold) buttons |= SwitchButton.Up;
                else if (v.Y < -DPadThreshold) buttons |= SwitchButton.Down;
                if (v.X > DPadThreshold) buttons |= SwitchButton.Right;
                else if (v.X < -DPadThreshold) buttons |= SwitchButton.Left;
                break;
        }
    }

    private static SwitchButton[] BuildPadMap(bool byPosition)
    {
        var map = new SwitchButton[(int)GamepadButton.Share + 1]; // the trigger entries stay None: triggers are analog
        map[(int)GamepadButton.A] = byPosition ? SwitchButton.B : SwitchButton.A;
        map[(int)GamepadButton.B] = byPosition ? SwitchButton.A : SwitchButton.B;
        map[(int)GamepadButton.X] = byPosition ? SwitchButton.Y : SwitchButton.X;
        map[(int)GamepadButton.Y] = byPosition ? SwitchButton.X : SwitchButton.Y;
        map[(int)GamepadButton.LeftShoulder] = SwitchButton.L;
        map[(int)GamepadButton.RightShoulder] = SwitchButton.R;
        map[(int)GamepadButton.Back] = SwitchButton.Minus;
        map[(int)GamepadButton.Start] = SwitchButton.Plus;
        map[(int)GamepadButton.Guide] = SwitchButton.Home;
        map[(int)GamepadButton.LeftThumb] = SwitchButton.LeftStick;
        map[(int)GamepadButton.RightThumb] = SwitchButton.RightStick;
        map[(int)GamepadButton.DPadUp] = SwitchButton.Up;
        map[(int)GamepadButton.DPadDown] = SwitchButton.Down;
        map[(int)GamepadButton.DPadLeft] = SwitchButton.Left;
        map[(int)GamepadButton.DPadRight] = SwitchButton.Right;
        map[(int)GamepadButton.Share] = SwitchButton.Capture;
        return map;
    }

    private bool IsDown(in CompiledBinding b, InputSnapshot s, float triggerThreshold) => b.Kind switch
    {
        InputSourceKind.Key => s.IsKeyDown(b.Code),
        InputSourceKind.MouseButton => s.IsMouseButtonDown((MouseButton)b.Code),
        InputSourceKind.MouseWheel => (uint)b.Code < 4 && _wheel[b.Code].Pressed,
        InputSourceKind.GamepadButton => s.Gamepad.Connected && s.Gamepad.IsDown((GamepadButton)b.Code, triggerThreshold),
        _ => false,
    };

    private void UpdateWheel(InputSnapshot s, TimeSpan now)
    {
        for (int d = 0; d < 4; d++)
        {
            ref var w = ref _wheel[d];
            w.Pending = Math.Min(MaxQueuedNotches, w.Pending + s.GetWheelNotches((WheelDirection)d));
            if (w.Pressed && now >= w.PhaseEnd)
            {
                w.Pressed = false;
                w.PhaseEnd = now + WheelPulseGap;
            }
            if (!w.Pressed && now >= w.PhaseEnd && w.Pending > 0)
            {
                w.Pending--;
                w.Pressed = true;
                w.PhaseEnd = now + WheelPulseDuration;
            }
        }
    }

    // Bits: left stick up=1 down=2 left=4 right=8; right stick the same << 4.
    private static int StickBit(StickSide side, StickDirection dir)
    {
        int bit = dir switch
        {
            StickDirection.Up => 1,
            StickDirection.Down => 2,
            StickDirection.Left => 4,
            _ => 8,
        };
        return side == StickSide.Right ? bit << 4 : bit;
    }

    private static StickVector KeyStick(int bits, StickSettings settings, bool modifier, double dtMs, ref float ramp)
    {
        float x = ((bits & 8) != 0 ? 1f : 0f) - ((bits & 4) != 0 ? 1f : 0f);
        float y = ((bits & 1) != 0 ? 1f : 0f) - ((bits & 2) != 0 ? 1f : 0f);
        if (bits == 0)
        {
            ramp = 0;
            return StickVector.Center;
        }

        float scale = 1f;
        if (settings.RampMs > 0)
        {
            ramp = MathF.Min(1f, ramp + (float)(dtMs / settings.RampMs));
            scale = ramp;
        }
        else
        {
            ramp = 1f;
        }

        if (x == 0 && y == 0) return StickVector.Center;
        if (x != 0 && y != 0 && settings.NormalizeDiagonals) scale *= Diagonal;
        if (modifier) scale *= Math.Clamp(float.IsFinite(settings.ModifierScale) ? settings.ModifierScale : 1f, 0.1f, 1f);
        return new StickVector(x * scale, y * scale);
    }

    private static StickVector Larger(StickVector a, StickVector b) => b.Magnitude > a.Magnitude ? b : a;
}
