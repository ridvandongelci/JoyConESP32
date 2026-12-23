namespace JoyConEsp.Companion.Input;

/// <summary>
/// Windows virtual-key codes used by the built-in profiles and the capture code. Bindings store
/// the raw VK code (<see cref="InputSource.Code"/>); left/right modifier keys use their sided codes
/// (<see cref="LeftShift"/>, ...). A binding to a generic modifier (<see cref="Shift"/>,
/// <see cref="Control"/>, <see cref="Alt"/>) matches either side.
/// </summary>
public static class VirtualKey
{
#pragma warning disable CS1591 // The names are self-explanatory.
    public const int LeftButton = 0x01, RightButton = 0x02, MiddleButton = 0x04, XButton1 = 0x05, XButton2 = 0x06;
    public const int Backspace = 0x08, Tab = 0x09, Enter = 0x0D;
    public const int Shift = 0x10, Control = 0x11, Alt = 0x12, Pause = 0x13, CapsLock = 0x14;
    public const int Escape = 0x1B, Space = 0x20, PageUp = 0x21, PageDown = 0x22, End = 0x23, Home = 0x24;
    public const int Left = 0x25, Up = 0x26, Right = 0x27, Down = 0x28;
    public const int Insert = 0x2D, Delete = 0x2E;
    public const int D0 = 0x30, D1 = 0x31, D2 = 0x32, D3 = 0x33, D4 = 0x34, D5 = 0x35, D6 = 0x36, D7 = 0x37, D8 = 0x38, D9 = 0x39;
    public const int A = 0x41, B = 0x42, C = 0x43, D = 0x44, E = 0x45, F = 0x46, G = 0x47, H = 0x48, I = 0x49, J = 0x4A,
        K = 0x4B, L = 0x4C, M = 0x4D, N = 0x4E, O = 0x4F, P = 0x50, Q = 0x51, R = 0x52, S = 0x53, T = 0x54, U = 0x55,
        V = 0x56, W = 0x57, X = 0x58, Y = 0x59, Z = 0x5A;
    public const int LeftWin = 0x5B, RightWin = 0x5C, Apps = 0x5D;
    public const int F1 = 0x70, F2 = 0x71, F3 = 0x72, F4 = 0x73, F5 = 0x74, F6 = 0x75, F7 = 0x76, F8 = 0x77,
        F9 = 0x78, F10 = 0x79, F11 = 0x7A, F12 = 0x7B;
    public const int LeftShift = 0xA0, RightShift = 0xA1, LeftControl = 0xA2, RightControl = 0xA3, LeftAlt = 0xA4, RightAlt = 0xA5;
#pragma warning restore CS1591

    /// <summary>True for Shift/Ctrl/Alt/Win keys (generic or sided).</summary>
    public static bool IsModifier(int vk) => vk is Shift or Control or Alt or LeftWin or RightWin
        or (>= LeftShift and <= RightAlt);
}
