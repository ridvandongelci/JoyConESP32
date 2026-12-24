using JoyConEsp.Companion.Input.Mapping;
using JoyConEsp.Companion.Input.Platform.Hid;

namespace JoyConEsp.Companion.Input.Tests;

public class StickAxisTests
{
    /// <summary>A pad's axes: the ones named are present (with their value), the rest are missing (NaN).</summary>
    private static float[] Axes(params (PadAxis Axis, float Value)[] values)
    {
        var v = PadAxesSnapshot.EmptyValues();
        foreach (var (axis, value) in values) v[(int)axis] = value;
        return v;
    }

    private static PadAxesSnapshot Pad(float[] values) => new("ABCD:0001", "Test pad", values);

    /// <summary>A generic pad: left stick X/Y, right stick Z/Rz, triggers on Rx/Ry resting at one end.</summary>
    private static float[] Generic(float x = 0, float y = 0, float z = 0, float rz = 0) =>
        Axes((PadAxis.X, x), (PadAxis.Y, y), (PadAxis.Z, z), (PadAxis.Rz, rz), (PadAxis.Rx, -1), (PadAxis.Ry, -1));

    /// <summary>Feeds right, centre, left, centre, up, centre, down (each push is a ramp, as a real stick moves).</summary>
    private static StickDetectResult Run(StickAxisDetector d, Func<float, float, float[]> stick)
    {
        StickDetectResult last = StickDetectResult.Waiting;
        foreach (var (dx, dy) in new (float, float)[] { (1, 0), (-1, 0), (0, -1), (0, 1) }) // HID: up = -1
        {
            for (float t = 0.2f; t <= 1.0f; t += 0.2f) last = d.Feed(stick(dx * t, dy * t));
            d.Feed(stick(0, 0));
        }
        return last;
    }

    [Fact]
    public void FindsAStandardLeftStick()
    {
        var d = new StickAxisDetector(Pad(Generic()));
        Assert.Equal(StickDetectResult.Finished, Run(d, (x, y) => Generic(x: x, y: y)));
        Assert.True(d.IsFinished);
        Assert.Equal(new PadAxisBinding(PadAxis.X, false), d.X);
        Assert.Equal(new PadAxisBinding(PadAxis.Y, true), d.Y); // HID Y grows downwards
    }

    [Fact]
    public void FindsARightStickOnZAndRzWithTriggersRestingAtOneEnd()
    {
        var d = new StickAxisDetector(Pad(Generic()));
        Run(d, (x, y) => Generic(z: x, rz: y));
        Assert.Equal(new PadAxisBinding(PadAxis.Z, false), d.X);
        Assert.Equal(new PadAxisBinding(PadAxis.Rz, true), d.Y);
    }

    [Fact]
    public void FindsReversedAxesAndSliders()
    {
        var rest = Axes((PadAxis.Rx, 0), (PadAxis.Slider, 0));
        var d = new StickAxisDetector(Pad(rest));
        // Right reads -1 on Rx; up reads +1 on the slider.
        Run(d, (x, y) => Axes((PadAxis.Rx, -x), (PadAxis.Slider, -y)));
        Assert.Equal(new PadAxisBinding(PadAxis.Rx, true), d.X);
        Assert.Equal(new PadAxisBinding(PadAxis.Slider, false), d.Y);
    }

    [Fact]
    public void ANewPushOnlyCountsAfterTheStickCameBackToTheMiddle()
    {
        var d = new StickAxisDetector(Pad(Generic()));
        Assert.Equal(StickDetectResult.Captured, d.Feed(Generic(x: 1)));
        Assert.Equal(StickSetupStep.Left, d.Step);
        // Swinging straight from right to left without letting go isn't taken.
        Assert.Equal(StickDetectResult.NeedCentre, d.Feed(Generic(x: 0.5f)));
        Assert.Equal(StickDetectResult.NeedCentre, d.Feed(Generic(x: -1)));
        Assert.Equal(StickSetupStep.Left, d.Step);
        Assert.Equal(StickDetectResult.Waiting, d.Feed(Generic()));
        Assert.Equal(StickDetectResult.Captured, d.Feed(Generic(x: -1)));
        Assert.Equal(StickSetupStep.Up, d.Step);
    }

    [Fact]
    public void ADiagonalPushIsTakenAsItsStrongerAxis()
    {
        var d = new StickAxisDetector(Pad(Generic()));
        Assert.Equal(StickDetectResult.Captured, d.Feed(Generic(x: 0.9f, y: 0.3f)));
        d.Feed(Generic());
        d.Feed(Generic(x: -0.8f, y: -0.4f));
        Assert.Equal(new PadAxisBinding(PadAxis.X, false), d.X);
    }

    [Fact]
    public void LeftOnAnotherAxisStartsOverFromRight()
    {
        var d = new StickAxisDetector(Pad(Generic()));
        d.Feed(Generic(x: 1));
        d.Feed(Generic());
        Assert.Equal(StickDetectResult.Retry, d.Feed(Generic(z: -1)));
        Assert.Equal(StickSetupStep.Right, d.Step);
        Assert.Contains("different axes", d.Problem, StringComparison.Ordinal);
        Assert.Null(d.X);
    }

    [Fact]
    public void LeftTheSameWayAsRightIsRefused()
    {
        var d = new StickAxisDetector(Pad(Generic()));
        d.Feed(Generic(x: 1));
        d.Feed(Generic());
        Assert.Equal(StickDetectResult.Retry, d.Feed(Generic(x: 1)));
        Assert.Equal(StickSetupStep.Right, d.Step);
        Assert.NotNull(d.Problem);
    }

    [Fact]
    public void UpOnTheLeftRightAxisIsRefusedAndAskedAgain()
    {
        var d = new StickAxisDetector(Pad(Generic()));
        d.Feed(Generic(x: 1)); d.Feed(Generic());
        d.Feed(Generic(x: -1)); d.Feed(Generic());
        Assert.Equal(StickDetectResult.Retry, d.Feed(Generic(x: 1)));
        Assert.Equal(StickSetupStep.Up, d.Step);
        d.Feed(Generic());
        Assert.Equal(StickDetectResult.Captured, d.Feed(Generic(y: -1)));
        Assert.Null(d.Problem);
    }

    [Fact]
    public void DownOnAnotherAxisGoesBackToUp()
    {
        var d = new StickAxisDetector(Pad(Generic()));
        d.Feed(Generic(x: 1)); d.Feed(Generic());
        d.Feed(Generic(x: -1)); d.Feed(Generic());
        d.Feed(Generic(y: -1)); d.Feed(Generic());
        Assert.Equal(StickDetectResult.Retry, d.Feed(Generic(rz: 1)));
        Assert.Equal(StickSetupStep.Up, d.Step);
        Assert.Null(d.Y);
    }

    [Fact]
    public void SmallMovesAndMissingAxesAreIgnored()
    {
        var d = new StickAxisDetector(Pad(Generic()));
        Assert.Equal(StickDetectResult.Waiting, d.Feed(Generic(x: 0.4f)));
        Assert.Equal(StickDetectResult.Waiting, d.Feed(Axes((PadAxis.Dial, 1)))); // not on this pad when it rested
        Assert.Equal(0, d.StepIndex);
    }

    [Fact]
    public void ALayoutPutsTheSticksOnTheChosenAxes()
    {
        var layout = new PadAxisLayout
        {
            RightX = new PadAxisBinding(PadAxis.Slider, false),
            RightY = new PadAxisBinding(PadAxis.Dial, true),
        };
        var pad = new GamepadState { LeftX = 0.25f, LeftY = 0.5f, RightX = 0.9f, RightY = 0.9f };
        HidPadMapper.ApplyAxisLayout(layout, Axes((PadAxis.Slider, -0.75f), (PadAxis.Dial, -0.5f)), ref pad);
        Assert.Equal(0.25f, pad.LeftX); // not set up: unchanged
        Assert.Equal(0.5f, pad.LeftY);
        Assert.Equal(-0.75f, pad.RightX);
        Assert.Equal(0.5f, pad.RightY); // reversed: HID -0.5 is up
    }

    [Fact]
    public void ALayoutAxisThePadDoesNotHaveReadsCentred()
    {
        var layout = new PadAxisLayout { LeftX = new PadAxisBinding(PadAxis.Rz, false), LeftY = new PadAxisBinding(PadAxis.None, false) };
        var pad = new GamepadState { LeftX = 1, LeftY = 1 };
        HidPadMapper.ApplyAxisLayout(layout, Axes((PadAxis.X, 1)), ref pad);
        Assert.Equal(0f, pad.LeftX);
        Assert.Equal(0f, pad.LeftY);
        Assert.True(layout.Uses(PadAxis.Rz));
        Assert.False(layout.Uses(PadAxis.None));
    }

    [Theory]
    [InlineData((ushort)0x30, PadAxis.X)]
    [InlineData((ushort)0x35, PadAxis.Rz)]
    [InlineData((ushort)0x36, PadAxis.Slider)]
    [InlineData((ushort)0x37, PadAxis.Dial)]
    [InlineData((ushort)0x39, PadAxis.None)] // the hat
    public void HidUsagesNameTheirAxis(ushort usage, PadAxis expected) => Assert.Equal(expected, HidPadMapper.AxisFor(usage));

    [Theory]
    [InlineData((ushort)0x01, (ushort)0x32, PadAxis.Z)]
    [InlineData((ushort)0x02, (ushort)0xBA, PadAxis.Rudder)]
    [InlineData((ushort)0x02, (ushort)0xBB, PadAxis.Throttle)]
    [InlineData((ushort)0x02, (ushort)0xC4, PadAxis.Accelerator)]
    [InlineData((ushort)0x02, (ushort)0xC5, PadAxis.Brake)]
    [InlineData((ushort)0x02, (ushort)0xC8, PadAxis.None)] // steering
    [InlineData((ushort)0x09, (ushort)0x01, PadAxis.None)] // a button
    public void SimulationAxesCountToo(ushort page, ushort usage, PadAxis expected) => Assert.Equal(expected, HidPadMapper.AxisFor(page, usage));

    [Fact]
    public void FindsARightStickWhoseUpDownIsTheBrake()
    {
        // The 0075:0100 Bluetooth pad: right stick left/right on Z (-127..127), up/down on Brake (0..255,
        // read the HID way as -1..1 around its middle), and Rz parked (reads centred).
        static float[] Pad75(float x = 0, float y = 0) =>
            Axes((PadAxis.X, 0), (PadAxis.Y, 0), (PadAxis.Z, x), (PadAxis.Rz, 0), (PadAxis.Accelerator, 0), (PadAxis.Brake, y));
        var d = new StickAxisDetector(Pad(Pad75()));
        Assert.Equal(StickDetectResult.Finished, Run(d, (x, y) => Pad75(x, y)));
        Assert.Equal(new PadAxisBinding(PadAxis.Z, false), d.X);
        Assert.Equal(new PadAxisBinding(PadAxis.Brake, true), d.Y);
    }

    [Fact]
    public void ModelKeysAreVidColonPid() => Assert.Equal("054C:0CE6", PadAxesSnapshot.KeyFor(0x054C, 0x0CE6));
}
