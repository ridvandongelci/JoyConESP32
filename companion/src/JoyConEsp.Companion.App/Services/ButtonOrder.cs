using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.App.Services;

/// <summary>Switch buttons in the order people expect to see them (face, shoulders, sticks, D-pad, system).</summary>
public static class ButtonOrder
{
    public static IReadOnlyList<SwitchButton> All { get; } =
    [
        SwitchButton.A, SwitchButton.B, SwitchButton.X, SwitchButton.Y,
        SwitchButton.L, SwitchButton.R, SwitchButton.ZL, SwitchButton.ZR,
        SwitchButton.LeftStick, SwitchButton.RightStick,
        SwitchButton.Up, SwitchButton.Down, SwitchButton.Left, SwitchButton.Right,
        SwitchButton.Minus, SwitchButton.Plus, SwitchButton.Home, SwitchButton.Capture,
        SwitchButton.LeftSL, SwitchButton.LeftSR, SwitchButton.RightSL, SwitchButton.RightSR,
    ];

    /// <summary>The buttons a controller type has, in display order.</summary>
    public static IReadOnlyList<SwitchButton> For(ControllerType type)
    {
        var valid = SwitchButtonInfo.ValidFor(type);
        return All.Where(b => (valid & b) == b).ToList();
    }

    /// <summary>Label with the side for SL/SR so they're distinguishable in lists.</summary>
    public static string LongLabel(SwitchButton b) => b switch
    {
        SwitchButton.LeftSL => "SL (left Joy-Con)",
        SwitchButton.LeftSR => "SR (left Joy-Con)",
        SwitchButton.RightSL => "SL (right Joy-Con)",
        SwitchButton.RightSR => "SR (right Joy-Con)",
        SwitchButton.Minus => "− (Minus)",
        SwitchButton.Plus => "+ (Plus)",
        _ => SwitchButtonInfo.Label(b),
    };
}
