using System.Runtime.InteropServices;
using JoyConEsp.Companion.Input.Mapping;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.Input.Platform.XInput;

/// <summary>
/// Polls XInput pads (xinput1_4.dll). Connected slots are read every call; empty slots only every
/// <see cref="ProbeIntervalMs"/> ms, because XInputGetState on an empty slot is slow (it scans for
/// devices). The Guide button comes from the undocumented XInputGetStateEx (ordinal 100) when
/// available. Rumble writes are only sent on change and at most every <see cref="RumbleMinIntervalMs"/> ms.
/// Used from the engine tick thread only, except <see cref="Gamepads"/>.
/// </summary>
internal sealed unsafe class XInputPoller
{
    public const int SlotCount = 4;
    public const long ProbeIntervalMs = 2000;
    public const long RumbleMinIntervalMs = 10;

    private readonly ILogger _log;
    private readonly bool[] _connected = new bool[SlotCount];
    private readonly long[] _nextProbeMs = new long[SlotCount];
    private readonly delegate* unmanaged<uint, XINPUT_STATE*, uint> _getStateEx;
    private GamepadInfo[] _infos = [];
    private bool _available = true;

    // Rumble
    private int _rumbleSlot = -1;
    private ushort _sentLow, _sentHigh;
    private long _lastRumbleMs = long.MinValue / 2;

    public XInputPoller(ILogger log)
    {
        _log = log;
        try
        {
            if (NativeLibrary.TryLoad(XInputNative.Dll, out var lib))
            {
                var p = Native.GetProcAddress(lib, 100);
                if (p != 0) _getStateEx = (delegate* unmanaged<uint, XINPUT_STATE*, uint>)p;
            }
            else
            {
                _available = false;
                _log.LogWarning("xinput1_4.dll isn't available; gamepads are disabled.");
            }
        }
        catch (Exception ex)
        {
            _available = false;
            _log.LogWarning(ex, "Couldn't load XInput; gamepads are disabled.");
        }
    }

    /// <summary>Connected pads (immutable snapshot, any thread).</summary>
    public IReadOnlyList<GamepadInfo> Gamepads => Volatile.Read(ref _infos);

    /// <summary>
    /// Polls the pads. Returns true if the set of connected pads changed. <paramref name="state"/> is
    /// the pad chosen by <paramref name="playerIndex"/> (-1 = first connected); <paramref name="selected"/> its slot or -1.
    /// </summary>
    public bool Poll(int playerIndex, long nowMs, out GamepadState state, out int selected)
    {
        state = default;
        selected = -1;
        if (!_available) return false;

        bool changed = false;
        XINPUT_STATE chosen = default;
        for (int i = 0; i < SlotCount; i++)
        {
            if (!_connected[i] && nowMs < _nextProbeMs[i]) continue;
            XINPUT_STATE s;
            uint r;
            try
            {
                r = _getStateEx != null ? _getStateEx((uint)i, &s) : XInputNative.XInputGetState((uint)i, &s);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                _available = false;
                _log.LogWarning(ex, "XInput failed; gamepads are disabled.");
                return false;
            }

            if (r == XInputNative.ERROR_SUCCESS)
            {
                if (!_connected[i])
                {
                    _connected[i] = true;
                    changed = true;
                }
                if (selected < 0 && (playerIndex < 0 || playerIndex == i))
                {
                    selected = i;
                    chosen = s;
                }
            }
            else
            {
                if (_connected[i])
                {
                    _connected[i] = false;
                    changed = true;
                    if (_rumbleSlot == i) { _rumbleSlot = -1; _sentLow = _sentHigh = 0; }
                }
                _nextProbeMs[i] = nowMs + ProbeIntervalMs;
            }
        }

        if (selected >= 0) state = Convert(in chosen.Gamepad);
        if (changed) RefreshInfos();
        return changed;
    }

    /// <summary>
    /// Sets the motors of <paramref name="slot"/> (or stops the previous pad when the slot changes).
    /// Sends only on change and at most every 10 ms; returns false if it had to wait (call again next tick).
    /// </summary>
    public bool SetRumble(int slot, ushort low, ushort high, long nowMs)
    {
        if (!_available) return true;
        if (slot != _rumbleSlot)
        {
            if (_rumbleSlot >= 0 && (_sentLow != 0 || _sentHigh != 0)) Write(_rumbleSlot, 0, 0);
            _rumbleSlot = slot;
            _sentLow = _sentHigh = 0;
        }
        if (slot < 0 || !_connected[slot]) return true;
        if (low == _sentLow && high == _sentHigh) return true;
        if (nowMs - _lastRumbleMs < RumbleMinIntervalMs) return false;
        if (Write(slot, low, high))
        {
            _sentLow = low;
            _sentHigh = high;
        }
        _lastRumbleMs = nowMs;
        return true;
    }

    /// <summary>Stops rumble on every connected pad (dispose / capture off).</summary>
    public void StopAllRumble()
    {
        if (!_available) return;
        for (int i = 0; i < SlotCount; i++) if (_connected[i]) Write(i, 0, 0);
        _sentLow = _sentHigh = 0;
    }

    private bool Write(int slot, ushort low, ushort high)
    {
        try
        {
            var v = new XINPUT_VIBRATION { wLeftMotorSpeed = low, wRightMotorSpeed = high };
            return XInputNative.XInputSetState((uint)slot, &v) == XInputNative.ERROR_SUCCESS;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _available = false;
            return false;
        }
    }

    private void RefreshInfos()
    {
        var list = new List<GamepadInfo>(SlotCount);
        for (int i = 0; i < SlotCount; i++)
        {
            if (!_connected[i]) continue;
            string name = "Xbox controller";
            bool rumble = true;
            try
            {
                XINPUT_CAPABILITIES caps;
                if (XInputNative.XInputGetCapabilities((uint)i, 0, &caps) == XInputNative.ERROR_SUCCESS)
                {
                    name = DescribeSubType(caps.SubType);
                    rumble = caps.Vibration.wLeftMotorSpeed != 0 || caps.Vibration.wRightMotorSpeed != 0;
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                // keep defaults
            }
            list.Add(new GamepadInfo(i, $"{name} (player {i + 1})", rumble));
        }
        Volatile.Write(ref _infos, [.. list]);
        _log.LogInformation("Gamepads: {Pads}", list.Count == 0 ? "none" : string.Join(", ", list.Select(g => g.Name)));
    }

    private static string DescribeSubType(byte subType) => subType switch
    {
        0x01 => "Xbox controller",
        0x02 => "Racing wheel",
        0x03 => "Arcade stick",
        0x04 => "Flight stick",
        0x05 => "Dance pad",
        0x06 or 0x07 => "Guitar",
        0x08 => "Drum kit",
        0x13 => "Arcade pad",
        _ => "Game controller",
    };

    internal static GamepadState Convert(in XINPUT_GAMEPAD g)
    {
        uint b = 0;
        ushort w = g.wButtons;
        if ((w & XInputNative.A) != 0) b |= GamepadState.Bit(GamepadButton.A);
        if ((w & XInputNative.B) != 0) b |= GamepadState.Bit(GamepadButton.B);
        if ((w & XInputNative.X) != 0) b |= GamepadState.Bit(GamepadButton.X);
        if ((w & XInputNative.Y) != 0) b |= GamepadState.Bit(GamepadButton.Y);
        if ((w & XInputNative.LEFT_SHOULDER) != 0) b |= GamepadState.Bit(GamepadButton.LeftShoulder);
        if ((w & XInputNative.RIGHT_SHOULDER) != 0) b |= GamepadState.Bit(GamepadButton.RightShoulder);
        if ((w & XInputNative.BACK) != 0) b |= GamepadState.Bit(GamepadButton.Back);
        if ((w & XInputNative.START) != 0) b |= GamepadState.Bit(GamepadButton.Start);
        if ((w & XInputNative.GUIDE) != 0) b |= GamepadState.Bit(GamepadButton.Guide);
        if ((w & XInputNative.LEFT_THUMB) != 0) b |= GamepadState.Bit(GamepadButton.LeftThumb);
        if ((w & XInputNative.RIGHT_THUMB) != 0) b |= GamepadState.Bit(GamepadButton.RightThumb);
        if ((w & XInputNative.DPAD_UP) != 0) b |= GamepadState.Bit(GamepadButton.DPadUp);
        if ((w & XInputNative.DPAD_DOWN) != 0) b |= GamepadState.Bit(GamepadButton.DPadDown);
        if ((w & XInputNative.DPAD_LEFT) != 0) b |= GamepadState.Bit(GamepadButton.DPadLeft);
        if ((w & XInputNative.DPAD_RIGHT) != 0) b |= GamepadState.Bit(GamepadButton.DPadRight);

        return new GamepadState
        {
            Connected = true,
            Buttons = b,
            LeftX = Axis(g.sThumbLX),
            LeftY = Axis(g.sThumbLY),
            RightX = Axis(g.sThumbRX),
            RightY = Axis(g.sThumbRY),
            LeftTrigger = g.bLeftTrigger / 255f,
            RightTrigger = g.bRightTrigger / 255f,
        };
    }

    private static float Axis(short v) => Math.Max(-1f, v / 32767f);
}
