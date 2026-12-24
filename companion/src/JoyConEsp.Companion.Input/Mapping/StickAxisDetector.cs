namespace JoyConEsp.Companion.Input;

/// <summary>The four pushes of the stick set-up, in order.</summary>
public enum StickSetupStep
{
    /// <summary>Push the stick all the way right.</summary>
    Right,

    /// <summary>Then all the way left.</summary>
    Left,

    /// <summary>Then all the way up.</summary>
    Up,

    /// <summary>Then all the way down.</summary>
    Down,
}

/// <summary>What a reading did to a <see cref="StickAxisDetector"/>.</summary>
public enum StickDetectResult
{
    /// <summary>Nothing yet: the stick isn't pushed far enough.</summary>
    Waiting,

    /// <summary>The stick has to come back to the middle before the next push counts.</summary>
    NeedCentre,

    /// <summary>The push was taken; <see cref="StickAxisDetector.Step"/> moved on.</summary>
    Captured,

    /// <summary>The push didn't fit the earlier one (see <see cref="StickAxisDetector.Problem"/>); the step goes back.</summary>
    Retry,

    /// <summary>All four pushes are in: <see cref="StickAxisDetector.X"/> and <see cref="StickAxisDetector.Y"/> are set.</summary>
    Finished,
}

/// <summary>
/// Finds which HID axes a stick is on: the user pushes it right, left, up and down, letting it go back to
/// the middle in between. Each push is the axis that moved furthest from where it rested when the set-up
/// began (so triggers that rest at one end don't get in the way). Right and left must move the same axis
/// in opposite directions, and so must up and down, on another axis.
/// </summary>
public sealed class StickAxisDetector
{
    /// <summary>How far (of the axis's half-range) an axis has to move for a push to count.</summary>
    public const float PushThreshold = 0.6f;

    /// <summary>Every axis has to be this close to its resting value before the next push counts.</summary>
    public const float CentreThreshold = 0.25f;

    private readonly float[] _rest;
    private readonly (PadAxis Axis, int Sign)[] _pushes = new (PadAxis, int)[4];
    private bool _armed = true;

    /// <param name="atRest">The pad's axes with the stick let go.</param>
    public StickAxisDetector(PadAxesSnapshot atRest)
    {
        ArgumentNullException.ThrowIfNull(atRest);
        DeviceKey = atRest.DeviceKey;
        _rest = (float[])atRest.Values.Clone();
    }

    /// <summary>The pad being set up; readings from another pad should restart the set-up.</summary>
    public string DeviceKey { get; }

    /// <summary>0..4: how many pushes are taken.</summary>
    public int StepIndex { get; private set; }

    /// <summary>The push asked for now (Down once finished).</summary>
    public StickSetupStep Step => (StickSetupStep)Math.Min(StepIndex, 3);

    /// <summary>All four pushes are taken.</summary>
    public bool IsFinished => StepIndex >= 4;

    /// <summary>Why the last push was refused, for the user; null after a good push.</summary>
    public string? Problem { get; private set; }

    /// <summary>Right/left: set after the left push.</summary>
    public PadAxisBinding? X { get; private set; }

    /// <summary>Up/down: set after the down push.</summary>
    public PadAxisBinding? Y { get; private set; }

    /// <summary>The axis that has moved furthest from rest, and how far (signed); (None, 0) if none moved.</summary>
    public (PadAxis Axis, float Offset) Strongest(float[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        PadAxis best = PadAxis.None;
        float offset = 0f;
        int n = Math.Min(values.Length, _rest.Length);
        for (int i = 1; i < n; i++)
        {
            if (float.IsNaN(values[i]) || float.IsNaN(_rest[i])) continue;
            float d = values[i] - _rest[i];
            if (Math.Abs(d) > Math.Abs(offset))
            {
                offset = d;
                best = (PadAxis)i;
            }
        }
        return (best, offset);
    }

    /// <summary>Takes one reading of the pad's axes (indexed by <see cref="PadAxis"/>).</summary>
    public StickDetectResult Feed(float[] values)
    {
        if (IsFinished) return StickDetectResult.Finished;
        var (axis, offset) = Strongest(values);
        float distance = Math.Abs(offset);
        if (!_armed)
        {
            if (distance >= CentreThreshold) return StickDetectResult.NeedCentre;
            _armed = true;
        }
        if (distance < PushThreshold || axis == PadAxis.None) return StickDetectResult.Waiting;

        _armed = false;
        int sign = Math.Sign(offset);
        _pushes[StepIndex] = (axis, sign);
        switch (Step)
        {
            case StickSetupStep.Right:
                Problem = null;
                StepIndex = 1;
                return StickDetectResult.Captured;

            case StickSetupStep.Left:
            {
                var right = _pushes[0];
                if (axis != right.Axis || sign == right.Sign)
                {
                    Problem = axis != right.Axis
                        ? "Right and left moved different axes. Push straight right, then straight left."
                        : "Left moved the axis the same way as right. Push right, then the other way.";
                    StepIndex = 0;
                    return StickDetectResult.Retry;
                }
                X = new PadAxisBinding(axis, right.Sign < 0);
                Problem = null;
                StepIndex = 2;
                return StickDetectResult.Captured;
            }

            case StickSetupStep.Up:
                if (axis == X!.Axis)
                {
                    Problem = "Up moved the same axis as right and left. Push straight up.";
                    return StickDetectResult.Retry;
                }
                Problem = null;
                StepIndex = 3;
                return StickDetectResult.Captured;

            default:
            {
                var up = _pushes[2];
                if (axis != up.Axis || sign == up.Sign)
                {
                    Problem = axis != up.Axis
                        ? "Up and down moved different axes. Push straight up, then straight down."
                        : "Down moved the axis the same way as up. Push up, then the other way.";
                    StepIndex = 2;
                    return StickDetectResult.Retry;
                }
                // Up must read +1: invert when pushing up made the axis go down (the HID way).
                Y = new PadAxisBinding(axis, up.Sign < 0);
                Problem = null;
                StepIndex = 4;
                return StickDetectResult.Finished;
            }
        }
    }
}
