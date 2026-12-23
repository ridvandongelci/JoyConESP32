namespace JoyConEsp.Companion.Input.Mapping;

/// <summary>State of one gamepad (buttons by Xbox position), normalised.</summary>
public struct GamepadState
{
    /// <summary>A pad is connected (and selected by the profile's player index).</summary>
    public bool Connected { get; set; }

    /// <summary>Digital buttons: bit <c>(int)GamepadButton</c> is set while held. Triggers are analog, see <see cref="LeftTrigger"/>.</summary>
    public uint Buttons { get; set; }

    /// <summary>Left stick X, -1..1, +X right.</summary>
    public float LeftX { get; set; }

    /// <summary>Left stick Y, -1..1, +Y up.</summary>
    public float LeftY { get; set; }

    /// <summary>Right stick X, -1..1, +X right.</summary>
    public float RightX { get; set; }

    /// <summary>Right stick Y, -1..1, +Y up.</summary>
    public float RightY { get; set; }

    /// <summary>Left trigger 0..1.</summary>
    public float LeftTrigger { get; set; }

    /// <summary>Right trigger 0..1.</summary>
    public float RightTrigger { get; set; }

    /// <summary>
    /// A Nintendo pad: its buttons already sit where the Switch's do, so they always map by position
    /// (the "by letter" option is for Xbox pads, whose A and B are swapped).
    /// </summary>
    public bool NintendoLayout { get; set; }

    /// <summary>The bit for <paramref name="button"/> in <see cref="Buttons"/>.</summary>
    public static uint Bit(GamepadButton button) => 1u << (int)button;

    /// <summary>
    /// Whether <paramref name="button"/> is held. Triggers count as held past <paramref name="triggerThreshold"/>.
    /// </summary>
    public readonly bool IsDown(GamepadButton button, float triggerThreshold) => button switch
    {
        GamepadButton.LeftTrigger => LeftTrigger > triggerThreshold,
        GamepadButton.RightTrigger => RightTrigger > triggerThreshold,
        _ => (uint)button < 32 && (Buttons & Bit(button)) != 0,
    };
}

/// <summary>
/// Everything the mapping evaluator needs for one tick: pressed keys and mouse buttons, mouse
/// motion and wheel notches accumulated since the previous tick, and the gamepad. Reusable (the
/// engine keeps one instance and refills it every tick, without allocating). Not thread-safe.
/// </summary>
public sealed class InputSnapshot
{
    /// <summary>Number of virtual-key codes tracked (0..255).</summary>
    public const int KeyCount = 256;

    private readonly bool[] _keys = new bool[KeyCount];
    private readonly bool[] _mouseButtons = new bool[5];
    private readonly int[] _wheel = new int[4];

    /// <summary>Mouse X movement in counts since the previous tick (+X right).</summary>
    public int MouseDeltaX { get; set; }

    /// <summary>Mouse Y movement in counts since the previous tick (+Y down, as Windows reports it).</summary>
    public int MouseDeltaY { get; set; }

    /// <summary>The gamepad selected by the profile (Connected = false if none).</summary>
    public GamepadState Gamepad { get; set; }

    /// <summary>When the snapshot was taken (engine clock).</summary>
    public TimeSpan Timestamp { get; set; }

    /// <summary>Whether the key is held. Generic Shift/Ctrl/Alt match either side.</summary>
    public bool IsKeyDown(int virtualKey) => virtualKey switch
    {
        VirtualKey.Shift => _keys[VirtualKey.LeftShift] || _keys[VirtualKey.RightShift],
        VirtualKey.Control => _keys[VirtualKey.LeftControl] || _keys[VirtualKey.RightControl],
        VirtualKey.Alt => _keys[VirtualKey.LeftAlt] || _keys[VirtualKey.RightAlt],
        >= 0 and < KeyCount => _keys[virtualKey],
        _ => false,
    };

    /// <summary>Sets a key's state. Codes outside 0..255 are ignored.</summary>
    public void SetKey(int virtualKey, bool down)
    {
        if ((uint)virtualKey < KeyCount) _keys[virtualKey] = down;
    }

    /// <summary>Whether the mouse button is held.</summary>
    public bool IsMouseButtonDown(MouseButton button) => (uint)button < 5 && _mouseButtons[(int)button];

    /// <summary>Sets a mouse button's state.</summary>
    public void SetMouseButton(MouseButton button, bool down)
    {
        if ((uint)button < 5) _mouseButtons[(int)button] = down;
    }

    /// <summary>Wheel notches in that direction since the previous tick.</summary>
    public int GetWheelNotches(WheelDirection direction) => (uint)direction < 4 ? _wheel[(int)direction] : 0;

    /// <summary>Sets the wheel notches in that direction for this tick.</summary>
    public void SetWheelNotches(WheelDirection direction, int notches)
    {
        if ((uint)direction < 4) _wheel[(int)direction] = Math.Max(0, notches);
    }

    /// <summary>Adds wheel notches in that direction.</summary>
    public void AddWheelNotches(WheelDirection direction, int notches = 1)
    {
        if ((uint)direction < 4) _wheel[(int)direction] += Math.Max(0, notches);
    }

    /// <summary>
    /// Whether the source is held. Wheel sources report whether notches arrived this tick (the
    /// evaluator turns notches into short presses). Gamepad triggers use <paramref name="triggerThreshold"/>.
    /// </summary>
    public bool IsPressed(InputSource source, float triggerThreshold = 0.35f)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.Kind switch
        {
            InputSourceKind.Key => IsKeyDown(source.Code),
            InputSourceKind.MouseButton => IsMouseButtonDown((MouseButton)source.Code),
            InputSourceKind.MouseWheel => GetWheelNotches((WheelDirection)source.Code) > 0,
            InputSourceKind.GamepadButton => Gamepad.Connected && Gamepad.IsDown((GamepadButton)source.Code, triggerThreshold),
            _ => false,
        };
    }

    /// <summary>Presses a source (keys, mouse buttons, gamepad buttons/triggers; a wheel source adds one notch).</summary>
    public void Press(InputSource source) => SetPressed(source, true);

    /// <summary>Releases a source.</summary>
    public void Release(InputSource source) => SetPressed(source, false);

    private void SetPressed(InputSource source, bool down)
    {
        ArgumentNullException.ThrowIfNull(source);
        switch (source.Kind)
        {
            case InputSourceKind.Key:
                SetKey(source.Code, down);
                break;
            case InputSourceKind.MouseButton:
                SetMouseButton((MouseButton)source.Code, down);
                break;
            case InputSourceKind.MouseWheel:
                if (down) AddWheelNotches((WheelDirection)source.Code);
                break;
            case InputSourceKind.GamepadButton:
                var pad = Gamepad;
                pad.Connected = true;
                var button = (GamepadButton)source.Code;
                if (button == GamepadButton.LeftTrigger) pad.LeftTrigger = down ? 1f : 0f;
                else if (button == GamepadButton.RightTrigger) pad.RightTrigger = down ? 1f : 0f;
                else if (down) pad.Buttons |= GamepadState.Bit(button);
                else pad.Buttons &= ~GamepadState.Bit(button);
                Gamepad = pad;
                break;
        }
    }

    /// <summary>True if any key or mouse button is held.</summary>
    public bool AnyKeyboardMouseDown()
    {
        foreach (bool k in _keys) if (k) return true;
        foreach (bool b in _mouseButtons) if (b) return true;
        return false;
    }

    /// <summary>Releases all keys and mouse buttons and clears this tick's motion and wheel.</summary>
    public void ClearKeyboardMouse()
    {
        Array.Clear(_keys);
        Array.Clear(_mouseButtons);
        ClearFrameData();
    }

    /// <summary>Clears per-tick data (mouse delta and wheel notches) but keeps held keys.</summary>
    public void ClearFrameData()
    {
        MouseDeltaX = 0;
        MouseDeltaY = 0;
        Array.Clear(_wheel);
    }

    /// <summary>Clears everything, including the gamepad.</summary>
    public void Clear()
    {
        ClearKeyboardMouse();
        Gamepad = default;
    }
}
