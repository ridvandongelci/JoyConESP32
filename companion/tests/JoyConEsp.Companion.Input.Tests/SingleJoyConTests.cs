using JoyConEsp.Companion.Input.Mapping;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Input.Tests;

public class SingleJoyConTests
{
    private static ControllerInput In(SwitchButton b, StickVector l = default, StickVector r = default) => new(b, l, r);

    [Fact]
    public void ProAndUprightPassThrough()
    {
        var input = In(SwitchButton.B | SwitchButton.ZR, new StickVector(0.5f, 0.1f), new StickVector(0, 1));
        Assert.Equal(input, SingleJoyCon.Adapt(input, ControllerType.Pro, JoyConGrip.Sideways));
        Assert.Equal(input, SingleJoyCon.Adapt(input, ControllerType.LeftJoyCon, JoyConGrip.Upright));
        Assert.Equal(input, SingleJoyCon.Adapt(input, ControllerType.RightJoyCon, JoyConGrip.Upright));
    }

    [Theory]
    [InlineData(SwitchButton.B, SwitchButton.Left)]
    [InlineData(SwitchButton.A, SwitchButton.Down)]
    [InlineData(SwitchButton.X, SwitchButton.Right)]
    [InlineData(SwitchButton.Y, SwitchButton.Up)]
    [InlineData(SwitchButton.Down, SwitchButton.Left)]
    [InlineData(SwitchButton.Up, SwitchButton.Right)]
    [InlineData(SwitchButton.L, SwitchButton.LeftSL)]
    [InlineData(SwitchButton.ZR, SwitchButton.LeftSR)]
    [InlineData(SwitchButton.Plus, SwitchButton.Minus)]
    [InlineData(SwitchButton.RightStick, SwitchButton.LeftStick)]
    [InlineData(SwitchButton.Capture, SwitchButton.Capture)]
    [InlineData(SwitchButton.Home, SwitchButton.None)]
    public void LeftJoyConButtons(SwitchButton pro, SwitchButton joyCon) =>
        Assert.Equal(joyCon, SingleJoyCon.Adapt(In(pro), ControllerType.LeftJoyCon, JoyConGrip.Sideways).Buttons);

    [Theory]
    [InlineData(SwitchButton.B, SwitchButton.A)]
    [InlineData(SwitchButton.A, SwitchButton.X)]
    [InlineData(SwitchButton.X, SwitchButton.Y)]
    [InlineData(SwitchButton.Y, SwitchButton.B)]
    [InlineData(SwitchButton.Left, SwitchButton.B)]
    [InlineData(SwitchButton.ZL, SwitchButton.RightSL)]
    [InlineData(SwitchButton.R, SwitchButton.RightSR)]
    [InlineData(SwitchButton.Minus, SwitchButton.Plus)]
    [InlineData(SwitchButton.LeftStick, SwitchButton.RightStick)]
    [InlineData(SwitchButton.Home, SwitchButton.Home)]
    [InlineData(SwitchButton.Capture, SwitchButton.None)]
    public void RightJoyConButtons(SwitchButton pro, SwitchButton joyCon) =>
        Assert.Equal(joyCon, SingleJoyCon.Adapt(In(pro), ControllerType.RightJoyCon, JoyConGrip.Sideways).Buttons);

    [Fact]
    public void LAndRGiveSlAndSrForChangeGripOrder()
    {
        Assert.Equal(SwitchButton.LeftSL | SwitchButton.LeftSR,
            SingleJoyCon.Adapt(In(SwitchButton.L | SwitchButton.R), ControllerType.LeftJoyCon, JoyConGrip.Sideways).Buttons);
        Assert.Equal(SwitchButton.RightSL | SwitchButton.RightSR,
            SingleJoyCon.Adapt(In(SwitchButton.L | SwitchButton.R), ControllerType.RightJoyCon, JoyConGrip.Sideways).Buttons);
    }

    [Theory]
    // sideways up / right → the left Joy-Con's upright right / down
    [InlineData(0f, 1f, 1f, 0f)]
    [InlineData(1f, 0f, 0f, -1f)]
    public void LeftJoyConStickIsRotated(float x, float y, float ex, float ey)
    {
        var o = SingleJoyCon.Adapt(In(SwitchButton.None, new StickVector(x, y)), ControllerType.LeftJoyCon, JoyConGrip.Sideways);
        P.Near(ex, o.LeftStick.X);
        P.Near(ey, o.LeftStick.Y);
        Assert.Equal(StickVector.Center, o.RightStick);
    }

    [Theory]
    // sideways up / right → the right Joy-Con's upright left / up
    [InlineData(0f, 1f, -1f, 0f)]
    [InlineData(1f, 0f, 0f, 1f)]
    public void RightJoyConStickIsRotated(float x, float y, float ex, float ey)
    {
        var o = SingleJoyCon.Adapt(In(SwitchButton.None, new StickVector(x, y)), ControllerType.RightJoyCon, JoyConGrip.Sideways);
        P.Near(ex, o.RightStick.X);
        P.Near(ey, o.RightStick.Y);
        Assert.Equal(StickVector.Center, o.LeftStick);
    }

    [Fact]
    public void TheFurtherTiltedStickWins()
    {
        var o = SingleJoyCon.Adapt(In(SwitchButton.None, new StickVector(0.2f, 0), new StickVector(0, 0.9f)), ControllerType.RightJoyCon, JoyConGrip.Sideways);
        P.Near(-0.9f, o.RightStick.X);
    }
}
