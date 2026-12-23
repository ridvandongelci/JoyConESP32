using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Input.Mapping;

/// <summary>Output of the running macros for one tick.</summary>
/// <param name="Buttons">Buttons of the current step of every running macro, OR-ed.</param>
/// <param name="LeftStick">Left stick set by a running macro's current step, or null (no override).</param>
/// <param name="RightStick">Right stick set by a running macro's current step, or null (no override).</param>
public readonly record struct MacroFrame(SwitchButton Buttons, StickVector? LeftStick, StickVector? RightStick)
{
    /// <summary>True if no macro contributes anything.</summary>
    public bool IsEmpty => Buttons == SwitchButton.None && LeftStick is null && RightStick is null;
}

/// <summary>
/// Plays <see cref="MacroDefinition"/>s by time. Several macros can run at once: their buttons are
/// OR-ed; a step that sets a stick overrides that stick (if two running macros set the same stick,
/// the larger deflection wins). Not thread-safe; driven by the evaluator on the engine tick thread.
/// </summary>
public sealed class MacroPlayer
{
    private sealed class Runtime
    {
        public required MacroDefinition Definition { get; init; }
        public required double[] StepEndsMs { get; init; }
        public required double TotalMs { get; init; }
        public bool Running;
        public bool Loop;
        public int Repeats;
        public TimeSpan Start;
    }

    private Runtime[] _macros = [];
    private Dictionary<Guid, int> _index = [];

    /// <summary>Number of loaded macros.</summary>
    public int Count => _macros.Length;

    /// <summary>True while any macro is playing.</summary>
    public bool AnyRunning
    {
        get
        {
            foreach (var m in _macros) if (m.Running) return true;
            return false;
        }
    }

    /// <summary>Replaces the macro set (stops everything). Macros without steps never play.</summary>
    public void Load(IReadOnlyList<MacroDefinition> macros)
    {
        ArgumentNullException.ThrowIfNull(macros);
        var list = new List<Runtime>(macros.Count);
        var index = new Dictionary<Guid, int>(macros.Count);
        foreach (var def in macros)
        {
            if (def is null || index.ContainsKey(def.Id)) continue;
            var steps = def.Steps ?? [];
            var ends = new double[steps.Count];
            double total = 0;
            for (int i = 0; i < steps.Count; i++)
            {
                total += Math.Clamp(steps[i]?.DurationMs ?? 0, 1, 60_000);
                ends[i] = total;
            }
            index[def.Id] = list.Count;
            list.Add(new Runtime { Definition = def, StepEndsMs = ends, TotalMs = total });
        }
        _macros = [.. list];
        _index = index;
    }

    /// <summary>Index of the macro with that id, or -1.</summary>
    public int IndexOf(Guid id) => _index.TryGetValue(id, out int i) ? i : -1;

    /// <summary>Whether the macro at <paramref name="index"/> is playing.</summary>
    public bool IsRunning(int index) => (uint)index < (uint)_macros.Length && _macros[index].Running;

    /// <summary>Plays the macro <paramref name="repeats"/> times from the start (restarts it if playing).</summary>
    public void Play(int index, TimeSpan now, int repeats)
    {
        if ((uint)index >= (uint)_macros.Length) return;
        var m = _macros[index];
        if (m.TotalMs <= 0) return;
        m.Running = true;
        m.Loop = false;
        m.Repeats = Math.Clamp(repeats, 1, 1000);
        m.Start = now;
    }

    /// <summary>Loops the macro from the start until <see cref="Stop"/>.</summary>
    public void StartLoop(int index, TimeSpan now)
    {
        if ((uint)index >= (uint)_macros.Length) return;
        var m = _macros[index];
        if (m.TotalMs <= 0) return;
        m.Running = true;
        m.Loop = true;
        m.Repeats = 1;
        m.Start = now;
    }

    /// <summary>Plays the macro once per its definition (UI test button): <see cref="MacroDefinition.Repeat"/> times for Once, one pass for loop modes.</summary>
    public void PlayOnce(int index, TimeSpan now)
    {
        if ((uint)index >= (uint)_macros.Length) return;
        var def = _macros[index].Definition;
        Play(index, now, def.PlayMode == MacroPlayMode.Once ? def.Repeat : 1);
    }

    /// <summary>Stops one macro.</summary>
    public void Stop(int index)
    {
        if ((uint)index < (uint)_macros.Length) _macros[index].Running = false;
    }

    /// <summary>Stops every macro.</summary>
    public void StopAll()
    {
        foreach (var m in _macros) m.Running = false;
    }

    /// <summary>
    /// Applies a binding's activation edges according to the macro's <see cref="MacroPlayMode"/>:
    /// Once plays <see cref="MacroDefinition.Repeat"/> times per press; WhileHeld loops from press to
    /// release (stops immediately on release); Toggle starts looping on one press and stops on the next.
    /// </summary>
    public void OnTrigger(int index, bool pressed, bool released, TimeSpan now)
    {
        if ((uint)index >= (uint)_macros.Length) return;
        var m = _macros[index];
        switch (m.Definition.PlayMode)
        {
            case MacroPlayMode.Once:
                if (pressed) Play(index, now, m.Definition.Repeat);
                break;
            case MacroPlayMode.WhileHeld:
                if (pressed) StartLoop(index, now);
                else if (released) Stop(index);
                break;
            case MacroPlayMode.Toggle:
                if (pressed)
                {
                    if (m.Running) Stop(index);
                    else StartLoop(index, now);
                }
                break;
        }
    }

    /// <summary>Advances time: finishes macros that are done and returns the combined output of the rest.</summary>
    public MacroFrame Update(TimeSpan now)
    {
        SwitchButton buttons = SwitchButton.None;
        StickVector? left = null, right = null;
        foreach (var m in _macros)
        {
            if (!m.Running) continue;
            double elapsed = (now - m.Start).TotalMilliseconds;
            if (elapsed < 0) elapsed = 0;
            if (!m.Loop && elapsed >= m.TotalMs * m.Repeats)
            {
                m.Running = false;
                continue;
            }

            double pos = elapsed % m.TotalMs;
            int step = FindStep(m.StepEndsMs, pos);
            var s = m.Definition.Steps[step];
            if (s is null) continue;
            buttons |= s.Buttons;
            if (s.LeftStick is { } l) left = Larger(left, l.Clamped());
            if (s.RightStick is { } r) right = Larger(right, r.Clamped());
        }
        return new MacroFrame(buttons, left, right);
    }

    private static int FindStep(double[] ends, double pos)
    {
        int lo = 0, hi = ends.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (pos < ends[mid]) hi = mid;
            else lo = mid + 1;
        }
        return lo;
    }

    private static StickVector Larger(StickVector? current, StickVector candidate) =>
        current is { } c && c.Magnitude >= candidate.Magnitude ? c : candidate;
}
