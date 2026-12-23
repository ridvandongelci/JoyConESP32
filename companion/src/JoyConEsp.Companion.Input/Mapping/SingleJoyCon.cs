using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Input.Mapping;

/// <summary>
/// Turns a Pro Controller–style <see cref="ControllerInput"/> into what one Joy-Con held sideways
/// has. Profiles and gamepads speak "Pro Controller", but a lone Joy-Con has one stick, four face
/// buttons and SL/SR as shoulders, and the Switch rotates its input itself. So:
/// <list type="bullet">
/// <item>The stick is whichever of the two sticks is tilted further, rotated into the Joy-Con's own upright frame.</item>
/// <item>Face buttons and the D-pad press the face button in the same place once the Joy-Con is turned sideways.</item>
/// <item>L/ZL press SL and R/ZR press SR, so L+R is the SL+SR that Change Grip/Order asks for.</item>
/// <item>+ and − both press the Joy-Con's own one; both stick presses press its stick.</item>
/// </list>
/// Upright (one half of a pair with another Joy-Con) and the Pro Controller pass through unchanged.
/// </summary>
public static class SingleJoyCon
{
    /// <summary>The input as the emulated controller type has it (unchanged for a Pro Controller or an upright Joy-Con).</summary>
    public static ControllerInput Adapt(in ControllerInput input, ControllerType type, JoyConGrip grip)
    {
        if (type == ControllerType.Pro || grip != JoyConGrip.Sideways) return input;
        bool left = type == ControllerType.LeftJoyCon;
        if (!left && type != ControllerType.RightJoyCon) return input;

        var b = input.Buttons;
        var o = SwitchButton.None;
        // Positions once sideways: bottom, right, top, left.
        bool bottom = Has(b, SwitchButton.B) || Has(b, SwitchButton.Down);
        bool right = Has(b, SwitchButton.A) || Has(b, SwitchButton.Right);
        bool top = Has(b, SwitchButton.X) || Has(b, SwitchButton.Up);
        bool leftFace = Has(b, SwitchButton.Y) || Has(b, SwitchButton.Left);
        bool sl = Has(b, SwitchButton.L) || Has(b, SwitchButton.ZL) || Has(b, left ? SwitchButton.LeftSL : SwitchButton.RightSL);
        bool sr = Has(b, SwitchButton.R) || Has(b, SwitchButton.ZR) || Has(b, left ? SwitchButton.LeftSR : SwitchButton.RightSR);
        bool menu = Has(b, SwitchButton.Plus) || Has(b, SwitchButton.Minus);
        bool stickPress = Has(b, SwitchButton.LeftStick) || Has(b, SwitchButton.RightStick);

        if (left)
        {
            // The left Joy-Con turns a quarter anticlockwise: its ← is at the bottom, ↓ right, → top, ↑ left.
            if (bottom) o |= SwitchButton.Left;
            if (right) o |= SwitchButton.Down;
            if (top) o |= SwitchButton.Right;
            if (leftFace) o |= SwitchButton.Up;
            if (sl) o |= SwitchButton.LeftSL;
            if (sr) o |= SwitchButton.LeftSR;
            if (menu) o |= SwitchButton.Minus;
            if (stickPress) o |= SwitchButton.LeftStick;
            o |= b & SwitchButton.Capture;
        }
        else
        {
            // The right Joy-Con turns a quarter clockwise: its A is at the bottom, X right, Y top, B left.
            if (bottom) o |= SwitchButton.A;
            if (right) o |= SwitchButton.X;
            if (top) o |= SwitchButton.Y;
            if (leftFace) o |= SwitchButton.B;
            if (sl) o |= SwitchButton.RightSL;
            if (sr) o |= SwitchButton.RightSR;
            if (menu) o |= SwitchButton.Plus;
            if (stickPress) o |= SwitchButton.RightStick;
            o |= b & SwitchButton.Home;
        }

        var s = input.RightStick.Magnitude > input.LeftStick.Magnitude ? input.RightStick : input.LeftStick;
        // Sideways (x, y) in the Joy-Con's upright frame.
        var upright = left ? new StickVector(s.Y, -s.X) : new StickVector(-s.Y, s.X);
        return left
            ? input with { Buttons = o, LeftStick = upright, RightStick = StickVector.Center }
            : input with { Buttons = o, LeftStick = StickVector.Center, RightStick = upright };
    }

    private static bool Has(SwitchButton b, SwitchButton x) => (b & x) != 0;
}
