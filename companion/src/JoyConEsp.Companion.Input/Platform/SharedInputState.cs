using JoyConEsp.Companion.Input.Mapping;

namespace JoyConEsp.Companion.Input.Platform;

/// <summary>
/// Keyboard/mouse state handed from the capture thread (writer) to the tick thread (reader)
/// without locks: levels via volatile writes, motion and wheel via interlocked accumulators.
/// </summary>
internal sealed class SharedInputState
{
    private readonly int[] _keys = new int[InputSnapshot.KeyCount];
    private readonly int[] _buttons = new int[5];
    private readonly int[] _wheel = new int[4];
    private long _dx, _dy;

    public void SetKey(int vk, bool down)
    {
        if ((uint)vk < (uint)_keys.Length) Volatile.Write(ref _keys[vk], down ? 1 : 0);
    }

    public bool IsKeyDown(int vk) => (uint)vk < (uint)_keys.Length && Volatile.Read(ref _keys[vk]) != 0;

    public void SetMouseButton(int button, bool down)
    {
        if ((uint)button < (uint)_buttons.Length) Volatile.Write(ref _buttons[button], down ? 1 : 0);
    }

    public void AddMotion(int dx, int dy)
    {
        if (dx != 0) Interlocked.Add(ref _dx, dx);
        if (dy != 0) Interlocked.Add(ref _dy, dy);
    }

    public void AddWheel(int direction, int notches)
    {
        if ((uint)direction < (uint)_wheel.Length && notches > 0) Interlocked.Add(ref _wheel[direction], notches);
    }

    /// <summary>Releases everything and drops pending motion.</summary>
    public void Clear()
    {
        for (int i = 0; i < _keys.Length; i++) Volatile.Write(ref _keys[i], 0);
        for (int i = 0; i < _buttons.Length; i++) Volatile.Write(ref _buttons[i], 0);
        DiscardMotion();
    }

    /// <summary>Drops pending motion and wheel notches (when nobody consumes them).</summary>
    public void DiscardMotion()
    {
        Interlocked.Exchange(ref _dx, 0);
        Interlocked.Exchange(ref _dy, 0);
        for (int i = 0; i < _wheel.Length; i++) Interlocked.Exchange(ref _wheel[i], 0);
    }

    /// <summary>Copies levels and takes (resets) the accumulated motion and wheel into the snapshot.</summary>
    public void TakeInto(InputSnapshot s)
    {
        for (int i = 0; i < _keys.Length; i++) s.SetKey(i, Volatile.Read(ref _keys[i]) != 0);
        for (int i = 0; i < _buttons.Length; i++) s.SetMouseButton((MouseButton)i, Volatile.Read(ref _buttons[i]) != 0);
        long dx = Interlocked.Exchange(ref _dx, 0);
        long dy = Interlocked.Exchange(ref _dy, 0);
        s.MouseDeltaX = (int)Math.Clamp(dx, int.MinValue, int.MaxValue);
        s.MouseDeltaY = (int)Math.Clamp(dy, int.MinValue, int.MaxValue);
        for (int i = 0; i < _wheel.Length; i++) s.SetWheelNotches((WheelDirection)i, Interlocked.Exchange(ref _wheel[i], 0));
    }
}

/// <summary>Which inputs the active profile maps (read by the hooks to decide what to swallow). Immutable.</summary>
internal sealed class HookFilter
{
    public static HookFilter Empty { get; } = new(new bool[256], new bool[5], new bool[4], false);

    private HookFilter(bool[] keys, bool[] mouseButtons, bool[] wheel, bool mouseMotionMapped)
    {
        Keys = keys;
        MouseButtons = mouseButtons;
        Wheel = wheel;
        MouseMotionMapped = mouseMotionMapped;
    }

    public bool[] Keys { get; }
    public bool[] MouseButtons { get; }
    public bool[] Wheel { get; }
    public bool MouseMotionMapped { get; }

    public static HookFilter From(MappingProfile profile)
    {
        var keys = new bool[256];
        var buttons = new bool[5];
        var wheel = new bool[4];
        foreach (var b in profile.Bindings ?? [])
        {
            if (b?.Source is not { } s) continue;
            switch (s.Kind)
            {
                case InputSourceKind.Key when (uint)s.Code < 256:
                    keys[s.Code] = true;
                    if (s.Code == VirtualKey.Shift) keys[VirtualKey.LeftShift] = keys[VirtualKey.RightShift] = true;
                    if (s.Code == VirtualKey.Control) keys[VirtualKey.LeftControl] = keys[VirtualKey.RightControl] = true;
                    if (s.Code == VirtualKey.Alt) keys[VirtualKey.LeftAlt] = keys[VirtualKey.RightAlt] = true;
                    break;
                case InputSourceKind.MouseButton when (uint)s.Code < 5:
                    buttons[s.Code] = true;
                    break;
                case InputSourceKind.MouseWheel when (uint)s.Code < 4:
                    wheel[s.Code] = true;
                    break;
            }
        }
        return new HookFilter(keys, buttons, wheel, profile.Mouse is { Target: not MouseMotionTarget.None });
    }
}

/// <summary>Hook-relevant capture settings. Immutable.</summary>
internal sealed record HookConfig(int HotkeyVk, ModifierKeys HotkeyModifiers, bool BlockMappedKeys, bool LockMouse)
{
    public static HookConfig From(CaptureSettings s)
    {
        var hk = s.ToggleHotkey ?? Hotkey.DefaultCaptureToggle;
        return new HookConfig(hk.VirtualKey, hk.Modifiers, s.BlockMappedKeys, s.LockMouse);
    }
}

/// <summary>The capture state rules (pure).</summary>
internal static class CaptureStateLogic
{
    /// <summary>
    /// Off unless enabled. Suspended while listening for a binding, while the app isn't focused in
    /// WhenAppFocused mode, or while the session is locked / on the secure desktop (when
    /// AutoReleaseOnSecureDesktop). Otherwise Active.
    /// </summary>
    public static CaptureState Compute(bool enabled, CaptureMode mode, bool appFocused, bool sessionLocked, bool autoReleaseOnSecureDesktop, bool listening)
    {
        if (!enabled) return CaptureState.Off;
        if (listening) return CaptureState.Suspended;
        if (mode == CaptureMode.WhenAppFocused && !appFocused) return CaptureState.Suspended;
        if (sessionLocked && autoReleaseOnSecureDesktop) return CaptureState.Suspended;
        return CaptureState.Active;
    }
}
