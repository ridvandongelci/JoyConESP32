namespace JoyConEsp.Companion.Input;

/// <summary>What a reading did to a <see cref="ButtonDetector"/>.</summary>
public enum ButtonDetectResult
{
    /// <summary>No button is down.</summary>
    Waiting,

    /// <summary>The last button is still held; the next press counts once it is let go.</summary>
    NeedRelease,

    /// <summary>The press was taken; <see cref="ButtonDetector.Step"/> moved on.</summary>
    Captured,

    /// <summary>That button is already another one (<see cref="ButtonDetector.Duplicate"/>); press another.</summary>
    Retry,

    /// <summary>Every button is in: see <see cref="ButtonDetector.Found"/>.</summary>
    Finished,
}

/// <summary>
/// Finds the HID button number of each gamepad button: the user presses them one at a time, in the order
/// of <see cref="Steps"/>, letting go in between. Buttons held when it starts are ignored (some pads keep
/// a bit set). A button can be skipped when the pad doesn't have it.
/// </summary>
public sealed class ButtonDetector
{
    private readonly ulong _ignored;
    private readonly Dictionary<GamepadButton, int> _found = [];
    private bool _armed = true;

    /// <param name="steps">The buttons to ask for, in order.</param>
    /// <param name="heldAtStart">HID buttons held when the set-up starts (bit n-1 = button n).</param>
    public ButtonDetector(IReadOnlyList<GamepadButton> steps, ulong heldAtStart)
    {
        ArgumentNullException.ThrowIfNull(steps);
        Steps = steps;
        _ignored = heldAtStart;
        _armed = true;
    }

    /// <summary>The buttons asked for, in order.</summary>
    public IReadOnlyList<GamepadButton> Steps { get; }

    /// <summary>0..<see cref="Steps"/>.Count: how many are done (found or skipped).</summary>
    public int StepIndex { get; private set; }

    /// <summary>The button asked for now (the last one once finished).</summary>
    public GamepadButton Step => Steps[Math.Min(StepIndex, Steps.Count - 1)];

    /// <summary>Every step is done.</summary>
    public bool IsFinished => StepIndex >= Steps.Count;

    /// <summary>The HID button number (1 = the first) of each button found so far.</summary>
    public IReadOnlyDictionary<GamepadButton, int> Found => _found;

    /// <summary>After <see cref="ButtonDetectResult.Retry"/>: the button the pressed one already is.</summary>
    public GamepadButton? Duplicate { get; private set; }

    /// <summary>Takes one reading of the pad's HID buttons (bit n-1 = button n).</summary>
    public ButtonDetectResult Feed(ulong buttons)
    {
        if (IsFinished) return ButtonDetectResult.Finished;
        buttons &= ~_ignored;
        if (!_armed)
        {
            if (buttons != 0) return ButtonDetectResult.NeedRelease;
            _armed = true;
        }
        if (buttons == 0) return ButtonDetectResult.Waiting;

        _armed = false;
        int number = System.Numerics.BitOperations.TrailingZeroCount(buttons) + 1;
        foreach (var (button, n) in _found)
        {
            if (n != number) continue;
            Duplicate = button;
            return ButtonDetectResult.Retry;
        }
        Duplicate = null;
        _found[Step] = number;
        StepIndex++;
        return IsFinished ? ButtonDetectResult.Finished : ButtonDetectResult.Captured;
    }

    /// <summary>The pad doesn't have the button asked for: move on without it.</summary>
    public ButtonDetectResult Skip()
    {
        if (IsFinished) return ButtonDetectResult.Finished;
        Duplicate = null;
        StepIndex++;
        return IsFinished ? ButtonDetectResult.Finished : ButtonDetectResult.Captured;
    }
}
