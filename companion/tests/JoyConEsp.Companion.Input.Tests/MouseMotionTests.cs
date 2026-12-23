using JoyConEsp.Companion.Input.Mapping;
using JoyConEsp.Companion.Switch;
using VK = JoyConEsp.Companion.Input.VirtualKey;

namespace JoyConEsp.Companion.Input.Tests;

public class MouseMotionTests
{
    private static Rig StickRig(Action<MouseMotionMapping> configure)
    {
        return new Rig(P.Empty(p =>
        {
            p.Mouse = new MouseMotionMapping
            {
                Target = MouseMotionTarget.RightStick,
                Sensitivity = 0.5f,
                Exponent = 1f,
                AntiDeadzone = 0f,
                Smoothing = 0f,
                DecayMs = 40,
            };
            configure(p.Mouse);
        }));
    }

    private static ControllerInput Move(Rig rig, int dx, int dy)
    {
        rig.Input.MouseDeltaX = dx;
        rig.Input.MouseDeltaY = dy;
        return rig.Tick();
    }

    [Fact]
    public void LinearCurve()
    {
        var rig = StickRig(_ => { });
        rig.Tick();
        var o = Move(rig, 4, 0); // 1 count/ms × 0.5
        P.Near(0.5f, o.RightStick.X);
        P.Near(0f, o.RightStick.Y);
        Assert.Equal(StickVector.Center, o.LeftStick);
    }

    [Fact]
    public void ScreenDownIsStickDown()
    {
        var rig = StickRig(_ => { });
        rig.Tick();
        P.Near(-0.5f, Move(rig, 0, 4).RightStick.Y);
    }

    [Fact]
    public void ExponentTwoCurve()
    {
        var rig = StickRig(m => m.Exponent = 2f);
        rig.Tick();
        P.Near(0.25f, Move(rig, 4, 0).RightStick.X);
    }

    [Fact]
    public void AntiDeadzoneAppliesOnceMoving()
    {
        var rig = StickRig(m => m.AntiDeadzone = 0.2f);
        Assert.Equal(StickVector.Center, rig.Tick().RightStick);
        P.Near(0.6f, Move(rig, 4, 0).RightStick.X); // 0.2 + 0.8 × 0.5
        // Tiny movement still clears the game's deadzone.
        var rig2 = StickRig(m => m.AntiDeadzone = 0.2f);
        rig2.Tick();
        Assert.True(Move(rig2, 1, 0).RightStick.X >= 0.2f);
    }

    [Fact]
    public void ClampedToUnitCircle()
    {
        var rig = StickRig(_ => { });
        rig.Tick();
        var o = Move(rig, 400, -400);
        P.Near(1f, o.RightStick.Magnitude);
        P.Near(0.70710677f, o.RightStick.X);
        P.Near(0.70710677f, o.RightStick.Y);
    }

    [Fact]
    public void InvertFlags()
    {
        var rig = StickRig(m => { m.InvertX = true; m.InvertY = true; });
        rig.Tick();
        var o = Move(rig, 4, 4);
        Assert.True(o.RightStick.X < 0);
        Assert.True(o.RightStick.Y > 0);
    }

    [Fact]
    public void SmoothingConvergesToTheUnsmoothedValue()
    {
        var rig = StickRig(m => m.Smoothing = 0.5f);
        rig.Tick();
        float first = Move(rig, 4, 0).RightStick.X;
        P.Near(0.25f, first); // half-way after one reference tick
        float prev = first;
        for (int i = 0; i < 30; i++)
        {
            float x = Move(rig, 4, 0).RightStick.X;
            Assert.True(x >= prev - 1e-6f);
            prev = x;
        }
        P.Near(0.5f, prev, 1e-4f);
    }

    [Fact]
    public void ReturnsToCentreAfterDecayMs()
    {
        var rig = StickRig(m => m.DecayMs = 40);
        rig.Tick();
        Move(rig, 4, 0);
        for (int t = 4; t < 40; t += 4)
        {
            P.Near(0.5f, rig.Tick().RightStick.X); // held between reports
        }
        Assert.Equal(StickVector.Center, rig.Tick().RightStick); // 40 ms after the last movement
    }

    [Fact]
    public void LowRateMouseKeepsCorrectSpeed()
    {
        // A 125 Hz mouse: 8 counts every 8 ms is 1 count/ms, even though only every other tick sees data.
        var rig = StickRig(_ => { });
        rig.Tick();
        Move(rig, 8, 0);
        rig.Tick();
        for (int i = 0; i < 10; i++)
        {
            P.Near(0.5f, Move(rig, 8, 0).RightStick.X);
            P.Near(0.5f, rig.Tick().RightStick.X);
        }
    }

    [Fact]
    public void LeftStickTargetAndBiggerStickWins()
    {
        var rig = new Rig(P.Empty(p =>
        {
            p.Mouse = new MouseMotionMapping { Target = MouseMotionTarget.LeftStick, Sensitivity = 0.25f, AntiDeadzone = 0, Smoothing = 0 };
            p.Bindings.Add(P.Stick(VK.W, StickSide.Left, StickDirection.Up));
        }));
        rig.Tick();
        rig.Input.MouseDeltaX = 4;
        var o = rig.Tick();
        P.Near(0.25f, o.LeftStick.X);
        rig.Press(InputSource.Key(VK.W));
        rig.Input.MouseDeltaX = 4;
        o = rig.Tick();
        Assert.Equal(new StickVector(0, 1), o.LeftStick); // the keys deflect more
    }

    [Fact]
    public void GyroScalingAndIdleIsNull()
    {
        var rig = new Rig(P.Empty(p => p.Mouse = new MouseMotionMapping
        {
            Target = MouseMotionTarget.Gyro,
            Sensitivity = 2f,
            Smoothing = 0f,
            DecayMs = 20,
        }));
        Assert.Null(rig.Tick().Gyro);
        rig.Input.MouseDeltaX = 4;   // 1 count/ms to the right
        rig.Input.MouseDeltaY = -8;  // 2 counts/ms up
        var g = rig.Tick().Gyro;
        Assert.NotNull(g);
        float k = 2f * MappingEvaluator.GyroBaseScale;
        P.Near(0f, g.Value.X);
        P.Near(-2f * k, g.Value.Y); // aim up = negative rotation about +Y
        P.Near(-1f * k, g.Value.Z); // turn right = negative rotation about +Z
        Assert.Equal(StickVector.Center, rig.Last.RightStick);

        rig.Run(20);
        Assert.Null(rig.Last.Gyro);
        Assert.True(rig.Last.IsNeutral);
    }

    [Fact]
    public void RecenterGyroForcesZeroBriefly()
    {
        var rig = new Rig(P.Empty(p =>
        {
            p.Mouse = new MouseMotionMapping { Target = MouseMotionTarget.Gyro, Sensitivity = 1f, Smoothing = 0f, DecayMs = 40 };
            p.Bindings.Add(P.Action(InputSource.Key(VK.F1), EngineAction.RecenterGyro));
        }));
        rig.Tick();
        rig.Press(InputSource.Key(VK.F1));
        rig.Input.MouseDeltaX = 40;
        Assert.Equal(new MotionVector(0, 0, 0), rig.Tick().Gyro);
        Assert.Contains(EngineAction.RecenterGyro, rig.Actions);
        rig.Release(InputSource.Key(VK.F1));
        rig.Run(140, o => Assert.Equal(new MotionVector(0, 0, 0), o.Gyro));
        rig.Input.MouseDeltaX = 40;
        rig.Tick(12);
        Assert.NotEqual(new MotionVector(0, 0, 0), rig.Last.Gyro);
    }

    [Fact]
    public void TargetNoneIgnoresMotion()
    {
        var rig = new Rig(P.Empty());
        rig.Input.MouseDeltaX = 100;
        Assert.True(rig.Tick().IsNeutral);
    }
}
