using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Input.Mapping;

/// <summary>
/// Turns a stream of computed <see cref="ControllerInput"/> samples into <see cref="MacroStep"/>s.
/// A new step starts whenever the buttons or (quantised) sticks change. Rules:
/// <list type="bullet">
/// <item>Sticks are quantised to 0.01 and treated as centred below 0.02 so analog noise doesn't create thousands of steps; a centred stick is recorded as null (no override).</item>
/// <item>Each step lasts at least <see cref="MinStepMs"/> ms (shorter ones are rounded up so quick taps are kept).</item>
/// <item>Steps longer than 60 s are split. Leading and trailing neutral steps are dropped (the idle time before the first press and after the last release).</item>
/// <item>At most <see cref="MaxSteps"/> steps; later changes are ignored.</item>
/// </list>
/// Not thread-safe; the engine serialises access.
/// </summary>
public sealed class MacroRecorder
{
    /// <summary>Shortest step written.</summary>
    public const int MinStepMs = 10;

    /// <summary>Longest step; longer holds are split.</summary>
    public const int MaxStepMs = 60_000;

    /// <summary>Most steps a recording keeps.</summary>
    public const int MaxSteps = 5_000;

    private readonly List<MacroStep> _steps = [];
    private State _state;
    private TimeSpan _stateStart;

    private readonly record struct State(SwitchButton Buttons, StickVector? Left, StickVector? Right)
    {
        public bool IsNeutral => Buttons == SwitchButton.None && Left is null && Right is null;
    }

    /// <summary>True between <see cref="Start"/> and <see cref="Stop"/>.</summary>
    public bool IsRecording { get; private set; }

    /// <summary>Starts a new recording (discarding any previous one).</summary>
    public void Start(TimeSpan now)
    {
        _steps.Clear();
        _state = default;
        _stateStart = now;
        IsRecording = true;
    }

    /// <summary>Feeds the current computed input. Call every tick (or whenever the input changes).</summary>
    public void Sample(in ControllerInput input, TimeSpan now)
    {
        if (!IsRecording) return;
        var next = new State(input.Buttons, Quantise(input.LeftStick), Quantise(input.RightStick));
        if (next == _state) return;
        Close(now);
        _state = next;
        _stateStart = now;
    }

    /// <summary>Stops recording and returns the steps (empty if nothing was pressed).</summary>
    public IReadOnlyList<MacroStep> Stop(TimeSpan now)
    {
        if (!IsRecording) return [];
        if (!_state.IsNeutral) Close(now);
        IsRecording = false;

        // Drop the trailing neutral step (the leading one is never written, see Close).
        while (_steps.Count > 0 && IsNeutralStep(_steps[^1])) _steps.RemoveAt(_steps.Count - 1);
        var result = _steps.ToArray();
        _steps.Clear();
        _state = default;
        return result;
    }

    private void Close(TimeSpan now)
    {
        if (_state.IsNeutral && _steps.Count == 0) return; // leading idle time
        int ms = (int)Math.Round((now - _stateStart).TotalMilliseconds);
        ms = Math.Max(ms, MinStepMs);
        while (ms > 0 && _steps.Count < MaxSteps)
        {
            int chunk = Math.Min(ms, MaxStepMs);
            if (ms - chunk is > 0 and < MinStepMs) chunk = ms - MinStepMs; // keep the remainder >= 10 ms
            _steps.Add(new MacroStep
            {
                Buttons = _state.Buttons,
                LeftStick = _state.Left,
                RightStick = _state.Right,
                DurationMs = chunk,
            });
            ms -= chunk;
        }
    }

    private static bool IsNeutralStep(MacroStep s) => s.Buttons == SwitchButton.None && s.LeftStick is null && s.RightStick is null;

    private static StickVector? Quantise(StickVector v)
    {
        if (v.Magnitude < 0.02f) return null;
        return new StickVector(MathF.Round(v.X, 2), MathF.Round(v.Y, 2));
    }
}
