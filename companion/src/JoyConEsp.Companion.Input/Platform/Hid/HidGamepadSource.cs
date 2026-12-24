using System.Runtime.InteropServices;
using JoyConEsp.Companion.Input.Mapping;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.Input.Platform.Hid;

/// <summary>
/// Game controllers that aren't XInput pads: Switch Pro Controller, PlayStation pads and generic
/// USB/Bluetooth gamepads, read straight from their HID device (so they work whatever window has
/// focus). A watcher thread looks for pads every <see cref="ScanIntervalMs"/> ms; each pad has its own
/// reader thread. XInput pads (path contains "IG_") are skipped: <see cref="XInput.XInputPoller"/> reads them.
/// </summary>
internal sealed class HidGamepadSource : IDisposable
{
    public const int ScanIntervalMs = 2000;
    /// <summary><see cref="GamepadInfo.Index"/> of the first HID pad (XInput uses 0..3).</summary>
    public const int IndexBase = 100;

    private readonly ILogger _log;
    private readonly Lock _lock = new();
    private readonly List<HidGamepadDevice> _devices = [];
    private readonly HashSet<string> _ignored = new(StringComparer.OrdinalIgnoreCase); // not game controllers
    private readonly ManualResetEventSlim _stop = new(false);
    private Thread? _watcher;
    private GamepadInfo[] _infos = [];
    private IReadOnlyDictionary<string, PadAxisLayout> _axisLayouts = new Dictionary<string, PadAxisLayout>();
    private int _changed, _nextIndex = IndexBase, _disposed;

    public HidGamepadSource(ILogger log) => _log = log;

    /// <summary>Connected HID pads (immutable snapshot, any thread).</summary>
    public IReadOnlyList<GamepadInfo> Gamepads => Volatile.Read(ref _infos);

    public void Start()
    {
        if (_watcher is not null || Volatile.Read(ref _disposed) != 0) return;
        _watcher = new Thread(WatchLoop) { Name = "JoyConEsp HID pads", IsBackground = true };
        _watcher.Start();
    }

    /// <summary>
    /// The pad to use: the one used most recently, else a known controller (Nintendo, Sony) before an
    /// unknown one. Returns true if the set of pads changed since the last call.
    /// </summary>
    public bool Poll(out GamepadState state)
    {
        state = default;
        HidGamepadDevice? best = null;
        lock (_lock)
        {
            foreach (var d in _devices)
            {
                if (!d.Alive) continue;
                if (best is null || Better(d, best)) best = d;
            }
        }
        if (best is not null) state = best.State;
        return Interlocked.Exchange(ref _changed, 0) != 0;
    }

    /// <summary>The raw axes of the pad <see cref="Poll"/> would use; null if none is connected.</summary>
    public PadAxesSnapshot? ActiveAxes()
    {
        HidGamepadDevice? best = null;
        lock (_lock)
        {
            foreach (var d in _devices)
            {
                if (!d.Alive) continue;
                if (best is null || Better(d, best)) best = d;
            }
        }
        return best?.Axes;
    }

    /// <summary>Stick set-ups by model ("VID:PID"); applies to connected pads at once and to pads plugged in later.</summary>
    public void SetAxisLayouts(IReadOnlyDictionary<string, PadAxisLayout> layouts)
    {
        var copy = new Dictionary<string, PadAxisLayout>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, layout) in layouts)
        {
            if (layout is not null && !layout.IsEmpty) copy[key] = layout.Clone();
        }
        lock (_lock)
        {
            _axisLayouts = copy;
            foreach (var d in _devices) d.AxisLayout = copy.GetValueOrDefault(d.DeviceKey);
        }
    }

    private static bool Better(HidGamepadDevice a, HidGamepadDevice b)
    {
        if (a.LastActiveMs != b.LastActiveMs) return a.LastActiveMs > b.LastActiveMs;
        bool ak = a.Layout != HidPadLayout.Generic, bk = b.Layout != HidPadLayout.Generic;
        return ak && !bk;
    }

    private void WatchLoop()
    {
        while (!_stop.IsSet)
        {
            try
            {
                Scan();
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "HID pad scan failed.");
            }
            _stop.Wait(ScanIntervalMs);
        }
    }

    private void Scan()
    {
        var paths = HidNative.ListHidPaths();
        var present = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        bool changed = false;

        // Drop pads that stopped (unplugged, Bluetooth off) or vanished.
        List<HidGamepadDevice> gone = [];
        lock (_lock)
        {
            for (int i = _devices.Count - 1; i >= 0; i--)
            {
                var d = _devices[i];
                if (d.Alive && present.Contains(d.Path)) continue;
                _devices.RemoveAt(i);
                gone.Add(d);
            }
        }
        foreach (var d in gone)
        {
            d.Dispose();
            _log.LogInformation("Gamepad disconnected: {Name}.", d.Name);
            changed = true;
        }
        _ignored.IntersectWith(present);

        foreach (var path in paths)
        {
            if (_stop.IsSet) return;
            if (_ignored.Contains(path) || path.Contains("IG_", StringComparison.OrdinalIgnoreCase)) continue;
            bool known;
            lock (_lock) known = _devices.Exists(d => string.Equals(d.Path, path, StringComparison.OrdinalIgnoreCase));
            if (known) continue;

            var device = HidGamepadDevice.TryOpen(path, _nextIndex, _log);
            if (device is null)
            {
                _ignored.Add(path);
                continue;
            }
            _nextIndex++;
            lock (_lock)
            {
                device.AxisLayout = _axisLayouts.GetValueOrDefault(device.DeviceKey);
                _devices.Add(device);
            }
            device.Start();
            _log.LogInformation("Gamepad connected: {Name} ({Vid:X4}:{Pid:X4}, {Layout} layout{Custom}).", device.Name, device.VendorId, device.ProductId, device.Layout,
                device.AxisLayout is null ? "" : ", sticks set up by the user");
            changed = true;
        }

        if (changed)
        {
            lock (_lock) Volatile.Write(ref _infos, [.. _devices.Select(d => new GamepadInfo(d.Index, d.Name, false))]);
            Interlocked.Exchange(ref _changed, 1);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Set();
        _watcher?.Join(TimeSpan.FromSeconds(2));
        lock (_lock)
        {
            foreach (var d in _devices) d.Dispose();
            _devices.Clear();
        }
    }
}

/// <summary>One open HID game controller and its reader thread.</summary>
internal sealed unsafe class HidGamepadDevice : IDisposable
{
    private const float ActiveThreshold = 0.5f;

    private readonly ILogger _log;
    private readonly nint _handle;
    private readonly nint _preparsed;
    private readonly int _reportLength;
    private readonly ushort[] _usages;
    private readonly (ushort Page, ushort Usage, HidAxis Axis, int Bits, bool Signed)[] _values;
    private readonly int _hatPositions = 8;
    private readonly HidAxis[] _fullAxes = HidPadMapper.NewFullReportAxes();
    private readonly Lock _stateLock = new();
    private readonly float[] _parseRaw = PadAxesSnapshot.EmptyValues(); // reader thread only
    private readonly float[] _raw = PadAxesSnapshot.EmptyValues();      // under _stateLock
    private GamepadState _state;
    private volatile PadAxisLayout? _axisLayout;
    private readonly HatCopyFilter _hatCopies = new();   // reader thread only
    private readonly bool _hasHat;
    private ulong _parseButtons;                          // reader thread only: HID buttons of the last report
    private ulong _rawButtons;                            // under _stateLock
    private Thread? _thread;
    private volatile bool _stopping, _alive = true;
    private int _disposed;

    private HidGamepadDevice(string path, int index, nint handle, nint preparsed, int reportLength, ushort vid, ushort pid, string name,
        (ushort, ushort, HidAxis, int, bool)[] values, int hatPositions, uint maxUsages, ILogger log)
    {
        Path = path;
        Index = index;
        _handle = handle;
        _preparsed = preparsed;
        _reportLength = reportLength;
        VendorId = vid;
        ProductId = pid;
        Name = name;
        Layout = HidPadMapper.LayoutFor(vid);
        _values = values;
        _hatPositions = hatPositions;
        _hasHat = Array.Exists(values, v => v.Item1 == HidNative.UsagePageGenericDesktop && v.Item2 == HidNative.UsageHat);
        _usages = new ushort[Math.Max(1, maxUsages)];
        _log = log;
        _state = new GamepadState { Connected = true, NintendoLayout = Layout == HidPadLayout.Nintendo };
    }

    public string Path { get; }
    public int Index { get; }
    public string Name { get; }
    public ushort VendorId { get; }
    public ushort ProductId { get; }
    public HidPadLayout Layout { get; }
    public bool Alive => _alive;

    /// <summary>The model, "VID:PID": stick set-ups are saved per model.</summary>
    public string DeviceKey => PadAxesSnapshot.KeyFor(VendorId, ProductId);

    /// <summary>The axes the user set up for this model; null = automatic.</summary>
    public PadAxisLayout? AxisLayout
    {
        get => _axisLayout;
        set => _axisLayout = value is null || value.IsEmpty ? null : value;
    }

    /// <summary>The latest raw axis readings (see <see cref="PadAxesSnapshot"/>).</summary>
    public PadAxesSnapshot Axes
    {
        get
        {
            lock (_stateLock)
            {
                return new PadAxesSnapshot(DeviceKey, Name, (float[])_raw.Clone())
                {
                    RawButtons = _rawButtons,
                    HasHat = _hasHat,
                    KnownButtons = Layout == HidPadLayout.Nintendo,
                };
            }
        }
    }

    /// <summary>Environment.TickCount64 of the last real use (a button, a trigger or a stick pushed past halfway); 0 = never.</summary>
    public long LastActiveMs { get; private set; }

    public GamepadState State
    {
        get { lock (_stateLock) return _state; }
    }

    /// <summary>Opens <paramref name="path"/> if it's a joystick or gamepad; null otherwise.</summary>
    public static HidGamepadDevice? TryOpen(string path, int index, ILogger log)
    {
        // Ask what it is without read access first (keyboards and mice refuse to open for reading).
        nint probe = HidNative.CreateFile(path, 0, HidNative.FILE_SHARE_READ | HidNative.FILE_SHARE_WRITE, 0, HidNative.OPEN_EXISTING, 0, 0);
        if (probe == HidNative.InvalidHandle || probe == 0) return null;
        nint preparsed = 0;
        try
        {
            if (HidNative.HidD_GetPreparsedData(probe, out preparsed) == 0) return null;
            if (HidNative.HidP_GetCaps(preparsed, out var caps) != HidNative.HIDP_STATUS_SUCCESS) return null;
            if (caps.UsagePage != HidNative.UsagePageGenericDesktop || caps.Usage is not (HidNative.UsageJoystick or HidNative.UsageGamepad))
                return null;
            if (caps.InputReportByteLength == 0) return null;

            var attrs = new HIDD_ATTRIBUTES { Size = (uint)sizeof(HIDD_ATTRIBUTES) };
            HidNative.HidD_GetAttributes(probe, ref attrs);
            string name = HidPadMapper.KnownName(attrs.VendorID, attrs.ProductID) ?? ProductString(probe) ?? "Game controller";

            var values = ReadValueCaps(preparsed, caps.NumberInputValueCaps, out int hatPositions);
            uint maxUsages = HidNative.HidP_MaxUsageListLength(HidNative.HidP_Input, HidNative.UsagePageButton, preparsed);

            nint handle = HidNative.CreateFile(path, HidNative.GENERIC_READ, HidNative.FILE_SHARE_READ | HidNative.FILE_SHARE_WRITE, 0,
                HidNative.OPEN_EXISTING, HidNative.FILE_FLAG_OVERLAPPED, 0);
            if (handle == HidNative.InvalidHandle || handle == 0)
            {
                log.LogInformation("Found {Name} but couldn't open it for reading (error {Error}); another program may have it exclusively.",
                    name, Marshal.GetLastPInvokeError());
                return null;
            }
            var device = new HidGamepadDevice(path, index, handle, preparsed, caps.InputReportByteLength, attrs.VendorID, attrs.ProductID, name,
                values, hatPositions, maxUsages, log);
            preparsed = 0; // owned by the device now
            return device;
        }
        finally
        {
            if (preparsed != 0) HidNative.HidD_FreePreparsedData(preparsed);
            HidNative.CloseHandle(probe);
        }
    }

    private static string? ProductString(nint handle)
    {
        const int chars = 127;
        char* buf = stackalloc char[chars + 1];
        new Span<char>(buf, chars + 1).Clear();
        if (HidNative.HidD_GetProductString(handle, buf, chars * sizeof(char)) == 0) return null;
        var s = new string(buf).Trim();
        return s.Length == 0 ? null : s;
    }

    private static (ushort, ushort, HidAxis, int, bool)[] ReadValueCaps(nint preparsed, ushort count, out int hatPositions)
    {
        hatPositions = 8;
        if (count == 0) return [];
        var caps = new HIDP_VALUE_CAPS[count];
        ushort len = count;
        fixed (HIDP_VALUE_CAPS* p = caps)
        {
            if (HidNative.HidP_GetValueCaps(HidNative.HidP_Input, p, ref len, preparsed) != HidNative.HIDP_STATUS_SUCCESS) return [];
        }
        var list = new List<(ushort, ushort, HidAxis, int, bool)>();
        for (int i = 0; i < len; i++)
        {
            var c = caps[i];
            if (c.UsagePage is not (HidNative.UsagePageGenericDesktop or HidNative.UsagePageSimulation)) continue;
            int bits = c.BitSize;
            int min = c.LogicalMin, max = c.LogicalMax;
            bool signed = min < 0;
            if (!signed && max < min && bits is > 0 and < 32) max = (int)((1u << bits) - 1); // unsigned max written as a negative number
            ushort first = c.UsageMin, last = c.IsRange != 0 ? c.UsageMax : c.UsageMin;
            for (int u = first; u <= last; u++)
            {
                ushort page = c.UsagePage;
                bool hat = page == HidNative.UsagePageGenericDesktop && u == HidNative.UsageHat;
                if (!hat && HidPadMapper.AxisFor(page, (ushort)u) == PadAxis.None) continue; // wheels, other controls
                if (list.Exists(v => v.Item1 == page && v.Item2 == u)) continue;
                if (hat) hatPositions = max - min + 1 == 4 ? 4 : 8;
                list.Add((page, (ushort)u, new HidAxis(min, max), bits, signed));
            }
        }
        return [.. list];
    }

    public void Start()
    {
        _thread = new Thread(ReadLoop) { Name = $"JoyConEsp pad {Index}", IsBackground = true };
        _thread.Start();
    }

    private void ReadLoop()
    {
        int len = Math.Max(_reportLength, 64);
        byte* buffer = (byte*)NativeMemory.AllocZeroed((nuint)len);
        var ov = (OVERLAPPED*)NativeMemory.AllocZeroed((nuint)sizeof(OVERLAPPED));
        nint evt = HidNative.CreateEvent(0, 1, 0, 0);
        ov->hEvent = evt;
        try
        {
            while (!_stopping)
            {
                ov->Internal = 0; ov->InternalHigh = 0; ov->Offset = 0; ov->OffsetHigh = 0;
                uint read = 0;
                if (HidNative.ReadFile(_handle, buffer, (uint)_reportLength, null, ov) == 0)
                {
                    int err = Marshal.GetLastPInvokeError();
                    if (err != HidNative.ERROR_IO_PENDING) { Stop(err); return; }
                    while (HidNative.WaitForSingleObject(evt, 250) == HidNative.WAIT_TIMEOUT)
                    {
                        if (!_stopping) continue;
                        HidNative.CancelIoEx(_handle, ov);
                        HidNative.GetOverlappedResult(_handle, ov, out _, 1);
                        return;
                    }
                }
                if (HidNative.GetOverlappedResult(_handle, ov, out read, 0) == 0)
                {
                    int err = Marshal.GetLastPInvokeError();
                    if (_stopping || err == HidNative.ERROR_OPERATION_ABORTED) return;
                    Stop(err);
                    return;
                }
                if (read > 0) OnReport(new ReadOnlySpan<byte>(buffer, (int)read), buffer);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Reading {Name} failed.", Name);
            _alive = false;
        }
        finally
        {
            if (evt != 0) HidNative.CloseHandle(evt);
            NativeMemory.Free(ov);
            NativeMemory.Free(buffer);
        }
    }

    private void Stop(int error)
    {
        if (!_stopping) _log.LogDebug("{Name}: read failed (error {Error}); treating it as disconnected.", Name, error);
        _alive = false;
    }

    private void OnReport(ReadOnlySpan<byte> report, byte* raw)
    {
        GamepadState pad;
        lock (_stateLock) pad = _state;

        var layout = _axisLayout;
        var axes = _parseRaw;
        bool parsed = false;
        _parseButtons = 0;
        if (Layout == HidPadLayout.Nintendo && report.Length >= 12 && report[0] is 0x30 or 0x31 or 0x32 or 0x33)
        {
            parsed = HidPadMapper.TryParseNintendoFull(report, _fullAxes, ref pad);
            if (parsed)
            {
                // The full report has no HID axes: offer its sticks as X/Y and Rx/Ry, read the HID way (down = +1).
                Array.Fill(axes, float.NaN);
                axes[(int)PadAxis.X] = pad.LeftX;
                axes[(int)PadAxis.Y] = -pad.LeftY;
                axes[(int)PadAxis.Rx] = pad.RightX;
                axes[(int)PadAxis.Ry] = -pad.RightY;
            }
        }
        else
        {
            parsed = ParseWithDescriptor(raw, (uint)report.Length, layout, axes, ref pad);
        }
        if (!parsed) return;
        if (layout is not null) HidPadMapper.ApplyAxisLayout(layout, axes, ref pad);

        pad.Connected = true;
        pad.NintendoLayout = Layout == HidPadLayout.Nintendo;
        if (pad.Buttons != 0 || _parseButtons != 0 || pad.LeftTrigger > ActiveThreshold || pad.RightTrigger > ActiveThreshold ||
            Math.Abs(pad.LeftX) > ActiveThreshold || Math.Abs(pad.LeftY) > ActiveThreshold ||
            Math.Abs(pad.RightX) > ActiveThreshold || Math.Abs(pad.RightY) > ActiveThreshold)
        {
            LastActiveMs = Environment.TickCount64;
        }
        lock (_stateLock)
        {
            _state = pad;
            axes.CopyTo(_raw, 0);
            _rawButtons = _parseButtons;
        }
    }

    /// <summary>Reads the buttons, axes and hat the report descriptor declares. False if the report has none of them.</summary>
    private bool ParseWithDescriptor(byte* report, uint length, PadAxisLayout? layout, float[] axes, ref GamepadState pad)
    {
        Array.Fill(axes, float.NaN);
        bool any = false;
        uint count = (uint)_usages.Length;
        int st;
        fixed (ushort* u = _usages)
        {
            st = HidNative.HidP_GetUsages(HidNative.HidP_Input, HidNative.UsagePageButton, 0, u, ref count, _preparsed, report, length);
        }
        bool haveButtons = st == HidNative.HIDP_STATUS_SUCCESS;
        if (haveButtons) any = true;
        int hat = -1;

        HidAxis? z = null, rz = null, rx = null, ry = null;
        int rxv = 0, ryv = 0;
        foreach (var (page, usage, axis, bits, signed) in _values)
        {
            if (HidNative.HidP_GetUsageValue(HidNative.HidP_Input, page, 0, usage, out uint raw, _preparsed, report, length)
                != HidNative.HIDP_STATUS_SUCCESS) continue;
            any = true;
            int v = HidPadMapper.SignExtend(raw, bits, signed);
            if (page == HidNative.UsagePageGenericDesktop && usage == HidNative.UsageHat)
            {
                hat = v - axis.Min;
                HidPadMapper.ApplyHat(hat, _hatPositions, ref pad);
                if (_hatPositions == 4) hat = (uint)hat < 4 ? hat * 2 : -1;
                continue;
            }
            float n = axis.Normalize(v);
            axes[(int)HidPadMapper.AxisFor(page, usage)] = n;
            if (page != HidNative.UsagePageGenericDesktop) continue; // only used when the user sets a stick up on it
            switch (usage)
            {
                case HidNative.UsageX: pad.LeftX = n; break;
                case HidNative.UsageY: pad.LeftY = -n; break; // HID Y grows downwards
                case HidNative.UsageZ: z = axis; break;
                case HidNative.UsageRz: rz = axis; break;
                case HidNative.UsageRx: rx = axis; rxv = v; break;
                case HidNative.UsageRy: ry = axis; ryv = v; break;
            }
        }

        // Buttons, after the hat so copies of the D-pad can be told apart.
        if (haveButtons)
        {
            ulong buttons = HidPadMapper.RawMask(_usages.AsSpan(0, (int)count));
            _parseButtons = buttons;
            ulong kept = _hasHat ? _hatCopies.Filter(buttons, hat) : buttons;
            if (layout?.Buttons is { } map)
            {
                HidPadMapper.ApplyButtonLayout(map, buttons, _hasHat, ref pad, kept);
            }
            else
            {
                Span<ushort> usages = stackalloc ushort[64];
                int n = 0;
                foreach (var u in HidPadMapper.Usages(kept)) usages[n++] = u;
                HidPadMapper.ApplyButtons(Layout, usages[..n], ref pad);
            }
        }

        // Right stick: PlayStation pads (and most generic ones that have both) use Z/Rz, with Rx/Ry as analog
        // triggers; Nintendo and Xbox-style DirectInput pads use Rx/Ry.
        bool zRight = Layout == HidPadLayout.Sony || (Layout == HidPadLayout.Generic && z is not null && rz is not null);
        if (zRight)
        {
            if (z is not null) pad.RightX = axes[(int)PadAxis.Z];
            if (rz is not null) pad.RightY = -axes[(int)PadAxis.Rz];
            if (Layout == HidPadLayout.Sony)
            {
                // Rx/Ry are the analog triggers, unless the user put a stick on them.
                if (rx is not null && layout?.Uses(PadAxis.Rx) != true) pad.LeftTrigger = Math.Max(pad.LeftTrigger, rx.Normalize01(rxv));
                if (ry is not null && layout?.Uses(PadAxis.Ry) != true) pad.RightTrigger = Math.Max(pad.RightTrigger, ry.Normalize01(ryv));
            }
        }
        else
        {
            if (rx is not null) pad.RightX = axes[(int)PadAxis.Rx];
            if (ry is not null) pad.RightY = -axes[(int)PadAxis.Ry];
        }
        return any;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stopping = true;
        _alive = false;
        if (_thread is not null && _thread != Thread.CurrentThread) _thread.Join(TimeSpan.FromSeconds(1));
        HidNative.CloseHandle(_handle);
        HidNative.HidD_FreePreparsedData(_preparsed);
    }
}
