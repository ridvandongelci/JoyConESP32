using System.Text;

namespace JoyConEsp.Companion.Input;

/// <summary>Display names for inputs ("W", "Left Shift", "Mouse 4", "Wheel up", "Gamepad LB/L").</summary>
public static class InputNames
{
    private static readonly Dictionary<int, string> s_keys = BuildKeyNames();

    public static string Describe(InputSource source) => source.Kind switch
    {
        InputSourceKind.Key => KeyName(source.Code),
        InputSourceKind.MouseButton => (MouseButton)source.Code switch
        {
            MouseButton.Left => "Left click",
            MouseButton.Right => "Right click",
            MouseButton.Middle => "Middle click",
            MouseButton.X1 => "Mouse 4 (back)",
            MouseButton.X2 => "Mouse 5 (forward)",
            _ => $"Mouse button {source.Code}",
        },
        InputSourceKind.MouseWheel => (WheelDirection)source.Code switch
        {
            WheelDirection.Up => "Wheel up",
            WheelDirection.Down => "Wheel down",
            WheelDirection.Left => "Wheel left",
            WheelDirection.Right => "Wheel right",
            _ => $"Wheel {source.Code}",
        },
        // Named by position with both the Xbox and the Switch label, since a Switch Pro Controller's
        // bottom button (B) arrives as the Xbox bottom button (A).
        InputSourceKind.GamepadButton => "Gamepad " + (GamepadButton)source.Code switch
        {
            GamepadButton.A => "bottom (A/B)",
            GamepadButton.B => "right (B/A)",
            GamepadButton.X => "left (X/Y)",
            GamepadButton.Y => "top (Y/X)",
            GamepadButton.LeftShoulder => "LB/L",
            GamepadButton.RightShoulder => "RB/R",
            GamepadButton.LeftTrigger => "LT/ZL",
            GamepadButton.RightTrigger => "RT/ZR",
            GamepadButton.LeftThumb => "L-stick press",
            GamepadButton.RightThumb => "R-stick press",
            GamepadButton.Back => "View/−",
            GamepadButton.Start => "Menu/+",
            GamepadButton.Guide => "Guide/Home",
            GamepadButton.Share => "Share/Capture",
            GamepadButton.DPadUp => "D-pad ↑",
            GamepadButton.DPadDown => "D-pad ↓",
            GamepadButton.DPadLeft => "D-pad ←",
            GamepadButton.DPadRight => "D-pad →",
            var b when NumberedPadButtons.NumberOf(b) is { } n => $"button {n}",
            var b => b.ToString(),
        },
        _ => "?",
    };

    public static string Describe(Hotkey hotkey)
    {
        var sb = new StringBuilder();
        if (hotkey.Modifiers.HasFlag(ModifierKeys.Control)) sb.Append("Ctrl+");
        if (hotkey.Modifiers.HasFlag(ModifierKeys.Alt)) sb.Append("Alt+");
        if (hotkey.Modifiers.HasFlag(ModifierKeys.Shift)) sb.Append("Shift+");
        if (hotkey.Modifiers.HasFlag(ModifierKeys.Windows)) sb.Append("Win+");
        sb.Append(KeyName(hotkey.VirtualKey));
        return sb.ToString();
    }

    /// <summary>Name for a Windows virtual-key code.</summary>
    public static string KeyName(int vk)
    {
        if (s_keys.TryGetValue(vk, out var name)) return name;
        if (vk is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A) return ((char)vk).ToString();
        if (vk is >= 0x70 and <= 0x87) return "F" + (vk - 0x6F);
        if (vk is >= 0x60 and <= 0x69) return "Num " + (vk - 0x60);
        return $"Key 0x{vk:X2}";
    }

    private static Dictionary<int, string> BuildKeyNames() => new()
    {
        [0x08] = "Backspace", [0x09] = "Tab", [0x0C] = "Clear", [0x0D] = "Enter",
        [0x10] = "Shift", [0x11] = "Ctrl", [0x12] = "Alt", [0x13] = "Pause", [0x14] = "Caps Lock",
        [0x1B] = "Esc", [0x20] = "Space", [0x21] = "Page Up", [0x22] = "Page Down",
        [0x23] = "End", [0x24] = "Home", [0x25] = "←", [0x26] = "↑", [0x27] = "→", [0x28] = "↓",
        [0x2C] = "Print Screen", [0x2D] = "Insert", [0x2E] = "Delete",
        [0x5B] = "Left Win", [0x5C] = "Right Win", [0x5D] = "Menu",
        [0x6A] = "Num *", [0x6B] = "Num +", [0x6D] = "Num −", [0x6E] = "Num .", [0x6F] = "Num /",
        [0x90] = "Num Lock", [0x91] = "Scroll Lock",
        [0xA0] = "Left Shift", [0xA1] = "Right Shift", [0xA2] = "Left Ctrl", [0xA3] = "Right Ctrl",
        [0xA4] = "Left Alt", [0xA5] = "Right Alt",
        [0xBA] = ";", [0xBB] = "=", [0xBC] = ",", [0xBD] = "-", [0xBE] = ".", [0xBF] = "/",
        [0xC0] = "`", [0xDB] = "[", [0xDC] = "\\", [0xDD] = "]", [0xDE] = "'", [0xE2] = "\\ (102)",
    };
}
