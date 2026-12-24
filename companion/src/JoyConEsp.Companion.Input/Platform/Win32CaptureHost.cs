using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.Input.Platform;

/// <summary>What the engine wants from capture. Immutable.</summary>
internal sealed record CaptureInputs(bool Enabled, CaptureMode Mode, bool AppFocused, bool AutoReleaseOnSecureDesktop);

/// <summary>A pending "press a key" request. Completed (once) on the capture or tick thread.</summary>
internal sealed class ListenRequest(bool hotkey)
{
    /// <summary>True: record a modifier+key hotkey; false: any key, mouse button, wheel or pad button.</summary>
    public bool IsHotkey { get; } = hotkey;

    /// <summary>Result: <see cref="InputSource"/>, <see cref="Hotkey"/>, or null (Esc).</summary>
    public TaskCompletionSource<object?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsCompleted => Completion.Task.IsCompleted;

    public bool TryComplete(object? result) => Completion.TrySetResult(result);
}

/// <summary>
/// Owns the capture thread: an STA thread with a message loop, a message-only window registered for
/// raw input, the low-level keyboard/mouse hooks, the cursor clip, and session/desktop notifications.
/// <para>Sources of truth:</para>
/// <list type="bullet">
/// <item>Keys and mouse buttons/wheel: the low-level hooks (they also see the events they swallow,
/// which raw input then never receives). Raw keyboard input is kept registered as a fallback and as
/// the hook watchdog's reference; raw mouse buttons/wheel are used only if the mouse hook couldn't be installed.</item>
/// <item>Mouse motion: raw input (true relative counts, unaffected by pointer acceleration or the cursor clip).</item>
/// </list>
/// <para>Swallowing rules: nothing is swallowed unless capture is Active, except the toggle hotkey's
/// final key and the press captured by a listen request. A key-up is swallowed only if its key-down
/// was, so other apps never see unbalanced keys. Mouse movement is never swallowed (see <see cref="CursorLock"/>).</para>
/// <para>Only one host can run per process (low-level hooks are global).</para>
/// </summary>
internal sealed unsafe class Win32CaptureHost : IDisposable
{
    private const uint WM_APP_UPDATE = Native.WM_APP + 1;
    private const uint WM_APP_QUIT = Native.WM_APP + 2;
    private const uint WM_APP_HOTKEY = Native.WM_APP + 3;
    private const uint WM_APP_NEAR_MISS = Native.WM_APP + 4; // wParam = VK pressed with the hotkey's modifiers
    private const nuint TimerId = 1;
    private const uint TimerIntervalMs = 250;
    private const long WatchdogLagMs = 1500;

    private static Win32CaptureHost? s_active;
    private static int s_classCounter;

    private readonly SharedInputState _shared;
    private readonly ILogger _log;
    private readonly ManualResetEventSlim _started = new(false);
    private Thread? _thread;
    private Exception? _startError;
    private int _disposed;

    // Configuration (written by any thread, read on the capture thread).
    private CaptureInputs _inputs = new(false, CaptureMode.Global, false, true);
    private HookConfig _config = HookConfig.From(new CaptureSettings());
    private HookFilter _filter = HookFilter.Empty;
    private ListenRequest? _listen;

    // Capture-thread state.
    private nint _hwnd;
    private nint _hInstance;
    private string _className = "";
    private nint _kbHook, _mouseHook, _winEventHook;
    private bool _rawMouseRegistered;
    private bool _sessionNotifications;
    private int _state; // CaptureState
    private bool _feeding;      // state == Active
    private bool _mouseLocked;  // swallow all clicks/wheel, cursor clipped
    private bool _sessionLocked, _secureDesktop;
    private readonly bool[] _physKey = new bool[256];
    private readonly bool[] _swallowedKey = new bool[256];
    private readonly bool[] _physMouse = new bool[5];
    private readonly bool[] _swallowedMouse = new bool[5];
    private int _hookWheelV, _hookWheelH, _rawWheelV, _rawWheelH;
    private bool _haveAbs;
    private int _lastAbsX, _lastAbsY;
    private long _hookKbTick, _rawKbTick, _hookMouseBtnTick, _rawMouseBtnTick;
    private ushort _lastRawVk; // the key that last moved _rawKbTick (for the watchdog's log)
    private long _hookKbCalls, _hookKbCallsAtLastRaw; // to spot a raw key event the hook wasn't called for
    private long _lastKbReinstallTick = long.MinValue / 2;
    // Best knowledge of which keys are down, written by whichever of the hook and raw input saw the
    // event (raw input never sees what the hook swallows). Used for the hotkey's modifiers, and by
    // raw input to find the hotkey itself while the hook is dead.
    private readonly bool[] _rawKey = new bool[256];
    private long _lastHotkeyTick = long.MinValue / 2;
    private const long HotkeyDebounceMs = 500; // one press seen by both the hook and raw input
    private long _lastNearMissTick = long.MinValue / 2;
    private const long NearMissLogIntervalMs = 2000;
    private int _timerCount;
    private long _lastHookWarningTick = long.MinValue / 2;

    public Win32CaptureHost(SharedInputState shared, ILogger log)
    {
        _shared = shared;
        _log = log;
    }

    /// <summary>Raised on the capture thread when the state changes (old, new).</summary>
    public event Action<CaptureState, CaptureState>? StateChanged;

    /// <summary>Raised on the capture thread when the toggle hotkey is pressed.</summary>
    public event Action? HotkeyPressed;

    public CaptureState State => (CaptureState)Volatile.Read(ref _state);

    public bool IsRunning => _thread is { IsAlive: true } && _hwnd != 0;

    public bool KeyboardHookInstalled => Volatile.Read(ref _kbHook) != 0;

    public bool MouseHookInstalled => Volatile.Read(ref _mouseHook) != 0;

    public bool IsCursorLocked => CursorLock.IsLocked;

    public ListenRequest? Listen
    {
        get => Volatile.Read(ref _listen);
        set
        {
            Volatile.Write(ref _listen, value);
            RequestUpdate();
        }
    }

    public void SetInputs(CaptureInputs inputs)
    {
        Volatile.Write(ref _inputs, inputs);
        RequestUpdate();
    }

    public void SetConfig(HookConfig config)
    {
        Volatile.Write(ref _config, config);
        RequestUpdate();
    }

    public void SetFilter(HookFilter filter)
    {
        Volatile.Write(ref _filter, filter);
        RequestUpdate();
    }

    /// <summary>Starts the capture thread and waits until its window and keyboard hook exist.</summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_thread is not null) return;
        if (Interlocked.CompareExchange(ref s_active, this, null) is not null)
            throw new InvalidOperationException("Another input engine is already capturing in this process.");

        var t = new Thread(Run)
        {
            Name = "JoyConEsp input capture",
            IsBackground = true,
            Priority = ThreadPriority.Highest,
        };
        t.SetApartmentState(ApartmentState.STA);
        _thread = t;
        t.Start();
        if (!_started.Wait(TimeSpan.FromSeconds(10)))
            throw new TimeoutException("The input capture thread didn't start.");
        if (_startError is not null)
        {
            Interlocked.CompareExchange(ref s_active, null, this);
            throw new InvalidOperationException("The input capture thread failed to start: " + _startError.Message, _startError);
        }
    }

    public void RequestUpdate()
    {
        var hwnd = Volatile.Read(ref _hwnd);
        if (hwnd != 0) Native.PostMessageW(hwnd, WM_APP_UPDATE, 0, 0);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var hwnd = Volatile.Read(ref _hwnd);
        if (hwnd != 0) Native.PostMessageW(hwnd, WM_APP_QUIT, 0, 0);
        var t = _thread;
        if (t is not null && t != Thread.CurrentThread && !t.Join(TimeSpan.FromSeconds(3)))
            _log.LogWarning("The input capture thread didn't stop within 3 s.");
        CursorLock.Unlock();
        Interlocked.CompareExchange(ref s_active, null, this);
        _started.Dispose();
    }

    // ---------------------------------------------------------------- thread

    private void Run()
    {
        try
        {
            _hInstance = Native.GetModuleHandleW(null);
            OptOutOfPowerThrottling();
            _className = $"JoyConEsp.Input.{Environment.ProcessId}.{Interlocked.Increment(ref s_classCounter)}";
            fixed (char* cls = _className)
            {
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    lpfnWndProc = (nint)(delegate* unmanaged<nint, uint, nint, nint, nint>)&WndProc,
                    hInstance = _hInstance,
                    lpszClassName = (nint)cls,
                };
                if (Native.RegisterClassExW(&wc) == 0) throw new Win32Exception("RegisterClassEx");
                nint hwnd = Native.CreateWindowExW(0, cls, null, 0, 0, 0, 0, 0, Native.HWND_MESSAGE, 0, _hInstance, 0);
                if (hwnd == 0) throw new Win32Exception("CreateWindowEx");
                Volatile.Write(ref _hwnd, hwnd);
            }

            RegisterRawKeyboard();
            _sessionNotifications = Native.WTSRegisterSessionNotification(_hwnd, Native.NOTIFY_FOR_THIS_SESSION) != 0;
            if (!_sessionNotifications) _log.LogWarning("Session lock notifications unavailable (error {Error}).", Marshal.GetLastPInvokeError());
            _winEventHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_DESKTOPSWITCH, Native.EVENT_SYSTEM_DESKTOPSWITCH, 0,
                &WinEventProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
            InstallKeyboardHook();
            Native.SetTimer(_hwnd, TimerId, TimerIntervalMs, 0);
            _secureDesktop = IsSecureDesktop();
            Recompute();
        }
        catch (Exception ex)
        {
            _startError = ex;
            _log.LogError(ex, "Input capture thread failed to start.");
            Cleanup();
            _started.Set();
            return;
        }

        _started.Set();
        _log.LogDebug("Input capture thread running.");

        MSG msg;
        int r;
        while ((r = Native.GetMessageW(&msg, 0, 0, 0)) > 0)
        {
            Native.DispatchMessageW(&msg);
        }
        if (r < 0) _log.LogError("GetMessage failed (error {Error}); input capture stopped.", Marshal.GetLastPInvokeError());
        Cleanup();
        _log.LogDebug("Input capture thread stopped.");
    }

    private void Cleanup()
    {
        try
        {
            SetState(CaptureState.Off);
            CursorLock.Unlock();
            _mouseLocked = false;
            if (_mouseHook != 0) { Native.UnhookWindowsHookEx(_mouseHook); Volatile.Write(ref _mouseHook, 0); }
            if (_kbHook != 0) { Native.UnhookWindowsHookEx(_kbHook); Volatile.Write(ref _kbHook, 0); }
            if (_winEventHook != 0) { Native.UnhookWinEvent(_winEventHook); _winEventHook = 0; }
            if (_hwnd != 0)
            {
                Native.KillTimer(_hwnd, TimerId);
                if (_sessionNotifications) Native.WTSUnRegisterSessionNotification(_hwnd);
                UnregisterRaw(Native.HID_USAGE_GENERIC_MOUSE);
                UnregisterRaw(Native.HID_USAGE_GENERIC_KEYBOARD);
                Native.DestroyWindow(_hwnd);
                Volatile.Write(ref _hwnd, 0);
            }
            if (_className.Length > 0)
            {
                fixed (char* cls = _className) Native.UnregisterClassW(cls, _hInstance);
                _className = "";
            }
            _shared.Clear();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Error while stopping input capture.");
        }
    }

    // ---------------------------------------------------------------- window messages

    [UnmanagedCallersOnly]
    private static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        var host = Volatile.Read(ref s_active);
        if (host is not null)
        {
            try
            {
                if (host.HandleMessage(msg, wParam, lParam)) return 0;
            }
            catch (Exception ex)
            {
                host._log.LogError(ex, "Error in input capture message {Message:X}.", msg);
            }
        }
        return Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private bool HandleMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case Native.WM_INPUT:
                OnRawInput(lParam);
                return false; // DefWindowProc cleans up the raw input buffer
            case WM_APP_UPDATE:
                Recompute();
                return true;
            case WM_APP_HOTKEY:
                RaiseHotkey();
                return true;
            case WM_APP_NEAR_MISS:
                LogNearMiss((int)wParam);
                return true;
            case WM_APP_QUIT:
                Cleanup();
                Native.PostQuitMessage(0);
                return true;
            case Native.WM_TIMER when wParam == (nint)TimerId:
                OnTimer();
                return true;
            case Native.WM_WTSSESSION_CHANGE:
                OnSessionChange((int)wParam);
                return true;
            default:
                return false;
        }
    }

    private void RaiseHotkey()
    {
        _log.LogInformation("Capture toggle hotkey pressed.");
        try { HotkeyPressed?.Invoke(); }
        catch (Exception ex) { _log.LogError(ex, "A hotkey handler threw."); }
    }

    private void OnSessionChange(int code)
    {
        bool locked = code switch
        {
            Native.WTS_SESSION_LOCK or Native.WTS_CONSOLE_DISCONNECT or Native.WTS_REMOTE_DISCONNECT => true,
            Native.WTS_SESSION_UNLOCK or Native.WTS_CONSOLE_CONNECT or Native.WTS_REMOTE_CONNECT => false,
            _ => _sessionLocked,
        };
        if (locked == _sessionLocked) return;
        _sessionLocked = locked;
        _log.LogInformation("Session {State}.", locked ? "locked" : "unlocked");
        ResetPhysicalState();
        Array.Clear(_rawKey); // keys released while locked were never seen
        Recompute();
    }

    [UnmanagedCallersOnly]
    private static void WinEventProc(nint hook, uint evt, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        var host = Volatile.Read(ref s_active);
        if (host is null) return;
        try { host.CheckDesktop(); }
        catch (Exception ex) { host._log.LogError(ex, "Desktop switch handling failed."); }
    }

    private void CheckDesktop()
    {
        bool secure = IsSecureDesktop();
        if (secure == _secureDesktop) return;
        _secureDesktop = secure;
        _log.LogInformation("Input desktop is now {Desktop}.", secure ? "a secure desktop (UAC / Ctrl+Alt+Del / lock screen)" : "the user's desktop");
        ResetPhysicalState();
        Array.Clear(_rawKey); // e.g. Ctrl+Alt released on the Ctrl+Alt+Del screen
        Recompute();
    }

    private static bool IsSecureDesktop()
    {
        nint desk = Native.OpenInputDesktop(0, 0, Native.DESKTOP_READOBJECTS);
        if (desk == 0) return true; // access denied: Winlogon / secure desktop
        try
        {
            char* name = stackalloc char[64];
            uint needed;
            if (Native.GetUserObjectInformationW(desk, Native.UOI_NAME, name, 64 * sizeof(char), &needed) == 0) return false;
            var s = new ReadOnlySpan<char>(name, 64);
            int end = s.IndexOf('\0');
            if (end >= 0) s = s[..end];
            return !s.Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Native.CloseDesktop(desk);
        }
    }

    private void OnTimer()
    {
        if (CursorLock.Refresh()) _log.LogDebug("Cursor clip was reset by Windows; re-applied.");
        if (++_timerCount % 4 != 0) return;

        CheckDesktop();

        if (_kbHook != 0 && _rawKbTick - _hookKbTick > WatchdogLagMs)
        {
            _log.LogDebug("Keyboard hook watchdog: raw input saw VKey 0x{Vk:X2} but the hook has been silent for {Ms} ms.",
                _lastRawVk, _rawKbTick - _hookKbTick);
            ReinstallKeyboardHook();
        }
        if (_mouseHook != 0 && _rawMouseBtnTick - _hookMouseBtnTick > WatchdogLagMs)
        {
            LogHookReinstall("mouse");
            Native.UnhookWindowsHookEx(_mouseHook);
            Volatile.Write(ref _mouseHook, 0);
            ResyncMouseButtons();
            InstallMouseHook();
        }
    }

    /// <summary>
    /// Puts a new keyboard hook in place of one Windows stopped calling. Held keys stay held: raw input
    /// kept track of them while the hook was gone, so a key held through the reinstall still counts.
    /// </summary>
    private void ReinstallKeyboardHook()
    {
        _lastKbReinstallTick = Environment.TickCount64;
        LogHookReinstall("keyboard");
        Native.UnhookWindowsHookEx(_kbHook);
        Volatile.Write(ref _kbHook, 0);
        for (int vk = 0; vk < _physKey.Length; vk++)
        {
            _physKey[vk] = _rawKey[vk];
            if (_feeding) _shared.SetKey(vk, _rawKey[vk]);
        }
        InstallKeyboardHook();
        _hookKbCallsAtLastRaw = _hookKbCalls;
    }

    /// <summary>Mouse buttons as Windows sees them now (after the mouse hook was reinstalled).</summary>
    private void ResyncMouseButtons()
    {
        ReadOnlySpan<int> mouseVks = [VirtualKey.LeftButton, VirtualKey.RightButton, VirtualKey.MiddleButton, VirtualKey.XButton1, VirtualKey.XButton2];
        for (int i = 0; i < mouseVks.Length; i++)
        {
            bool down = (Native.GetAsyncKeyState(mouseVks[i]) & 0x8000) != 0;
            _physMouse[i] = down;
            if (_feeding) _shared.SetMouseButton(i, down);
        }
    }

    private void OptOutOfPowerThrottling()
    {
        var state = new Native.POWER_THROTTLING_STATE
        {
            Version = Native.POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = Native.POWER_THROTTLING_EXECUTION_SPEED,
            StateMask = 0, // controlled, and off
        };
        uint size = (uint)sizeof(Native.POWER_THROTTLING_STATE);
        if (Native.SetProcessInformation(Native.GetCurrentProcess(), Native.ProcessPowerThrottling, &state, size) == 0)
            _log.LogDebug("Couldn't turn off power throttling for the process (error {Error}).", Marshal.GetLastPInvokeError());
        if (Native.SetThreadInformation(Native.GetCurrentThread(), Native.ThreadPowerThrottling, &state, size) == 0)
            _log.LogDebug("Couldn't turn off power throttling for the input thread (error {Error}).", Marshal.GetLastPInvokeError());
    }

    /// <summary>
    /// Warns at most once a minute: the watchdog can also fire repeatedly while an elevated window has
    /// focus (UIPI may hide its input from our hooks but not from raw input), and reinstalling is harmless.
    /// </summary>
    private void LogHookReinstall(string which)
    {
        long now = Environment.TickCount64;
        if (now - _lastHookWarningTick >= 60_000)
        {
            _lastHookWarningTick = now;
            _log.LogWarning("The {Hook} hook stopped receiving input (Windows silently removes hooks that respond too slowly); reinstalling it.", which);
        }
        else
        {
            _log.LogDebug("Reinstalling the {Hook} hook again.", which);
        }
    }

    // ---------------------------------------------------------------- state

    private void Recompute()
    {
        var inputs = Volatile.Read(ref _inputs);
        var config = Volatile.Read(ref _config);
        var filter = Volatile.Read(ref _filter);
        var listen = Volatile.Read(ref _listen);
        bool listening = listen is not null && !listen.IsCompleted;

        var next = CaptureStateLogic.Compute(inputs.Enabled, inputs.Mode, inputs.AppFocused,
            _sessionLocked || _secureDesktop, inputs.AutoReleaseOnSecureDesktop, listening);
        SetState(next);

        bool active = next == CaptureState.Active;
        bool wantMouseHook = active || listening;
        if (wantMouseHook && _mouseHook == 0) InstallMouseHook();
        else if (!wantMouseHook && _mouseHook != 0)
        {
            Native.UnhookWindowsHookEx(_mouseHook);
            Volatile.Write(ref _mouseHook, 0);
        }

        if (active != _rawMouseRegistered)
        {
            if (active) RegisterRawMouse();
            else UnregisterRaw(Native.HID_USAGE_GENERIC_MOUSE);
        }

        bool lockMouse = active && config.LockMouse && filter.MouseMotionMapped;
        if (lockMouse != _mouseLocked)
        {
            _mouseLocked = lockMouse;
            if (lockMouse)
            {
                if (!CursorLock.Lock()) _log.LogWarning("Couldn't lock the cursor (error {Error}).", Marshal.GetLastPInvokeError());
            }
            else
            {
                CursorLock.Unlock();
            }
        }
    }

    private void SetState(CaptureState next)
    {
        var old = (CaptureState)_state;
        if (old == next) return;

        if (old == CaptureState.Active)
        {
            _feeding = false;
            _shared.Clear();
        }
        if (next == CaptureState.Active)
        {
            _shared.Clear();
            _haveAbs = false;
            _rawWheelV = _rawWheelH = _hookWheelV = _hookWheelH = 0;
            SeedFromAsyncKeyState();
            _feeding = true;
        }
        Volatile.Write(ref _state, (int)next);
        _log.LogInformation("Input capture: {Old} → {New}.", old, next);
        try { StateChanged?.Invoke(old, next); }
        catch (Exception ex) { _log.LogError(ex, "A capture state handler threw."); }
    }

    /// <summary>Starts from the keys that are physically down, except the hotkey's (which were just pressed to turn capture on).</summary>
    private void SeedFromAsyncKeyState()
    {
        var cfg = Volatile.Read(ref _config);
        for (int vk = 0x07; vk < 0xFF; vk++)
        {
            if (vk is VirtualKey.Shift or VirtualKey.Control or VirtualKey.Alt) continue;
            if (vk == cfg.HotkeyVk || IsHotkeyModifier(vk, cfg.HotkeyModifiers)) continue;
            if ((Native.GetAsyncKeyState(vk) & 0x8000) != 0) _shared.SetKey(vk, true);
        }
        ReadOnlySpan<int> mouseVks = [VirtualKey.LeftButton, VirtualKey.RightButton, VirtualKey.MiddleButton, VirtualKey.XButton1, VirtualKey.XButton2];
        for (int i = 0; i < mouseVks.Length; i++)
        {
            if ((Native.GetAsyncKeyState(mouseVks[i]) & 0x8000) != 0) _shared.SetMouseButton(i, true);
        }
    }

    private static bool IsHotkeyModifier(int vk, ModifierKeys mods) =>
        (mods.HasFlag(ModifierKeys.Control) && vk is VirtualKey.LeftControl or VirtualKey.RightControl) ||
        (mods.HasFlag(ModifierKeys.Alt) && vk is VirtualKey.LeftAlt or VirtualKey.RightAlt) ||
        (mods.HasFlag(ModifierKeys.Shift) && vk is VirtualKey.LeftShift or VirtualKey.RightShift) ||
        (mods.HasFlag(ModifierKeys.Windows) && vk is VirtualKey.LeftWin or VirtualKey.RightWin);

    private void ResetPhysicalState()
    {
        Array.Clear(_physKey);
        Array.Clear(_physMouse);
        // Swallowed flags are kept: if the matching key-up still comes, it is swallowed too.
        _shared.Clear();
    }

    // ---------------------------------------------------------------- hooks

    private void InstallKeyboardHook()
    {
        nint h = Native.SetWindowsHookExW(Native.WH_KEYBOARD_LL, &KeyboardHookProc, _hInstance, 0);
        if (h == 0) _log.LogError("Couldn't install the keyboard hook (error {Error}); the capture hotkey and key blocking won't work.", Marshal.GetLastPInvokeError());
        _hookKbTick = _rawKbTick = Environment.TickCount64;
        Volatile.Write(ref _kbHook, h);
    }

    private void InstallMouseHook()
    {
        nint h = Native.SetWindowsHookExW(Native.WH_MOUSE_LL, &MouseHookProc, _hInstance, 0);
        if (h == 0) _log.LogError("Couldn't install the mouse hook (error {Error}); clicks won't be blocked.", Marshal.GetLastPInvokeError());
        _hookMouseBtnTick = _rawMouseBtnTick = Environment.TickCount64;
        Volatile.Write(ref _mouseHook, h);
    }

    [UnmanagedCallersOnly]
    private static nint KeyboardHookProc(int nCode, nint wParam, nint lParam)
    {
        if (nCode == Native.HC_ACTION)
        {
            var host = Volatile.Read(ref s_active);
            if (host is not null)
            {
                try
                {
                    if (host.OnKeyboardHook((KBDLLHOOKSTRUCT*)lParam)) return 1;
                }
                catch
                {
                    // Never let an exception cross into the system; pass the key on.
                }
            }
        }
        return Native.CallNextHookEx(0, nCode, wParam, lParam);
    }

    [UnmanagedCallersOnly]
    private static nint MouseHookProc(int nCode, nint wParam, nint lParam)
    {
        if (nCode == Native.HC_ACTION)
        {
            var host = Volatile.Read(ref s_active);
            if (host is not null)
            {
                try
                {
                    if (host.OnMouseHook((uint)wParam, (MSLLHOOKSTRUCT*)lParam)) return 1;
                }
                catch
                {
                    // pass it on
                }
            }
        }
        return Native.CallNextHookEx(0, nCode, wParam, lParam);
    }

    /// <summary>Returns true to swallow. Runs inside the system's input path: no allocation, no locks, no logging.</summary>
    private bool OnKeyboardHook(KBDLLHOOKSTRUCT* k)
    {
        _hookKbTick = Environment.TickCount64;
        _hookKbCalls++;
        int vk = NormalizeVk((int)k->vkCode, (int)k->scanCode, (k->flags & Native.LLKHF_EXTENDED) != 0);
        if ((uint)vk >= 255 || vk == 0) return false;
        bool down = (k->flags & Native.LLKHF_UP) == 0;
        bool wasDown = _physKey[vk];
        // Raw input won't see this event if it's swallowed below, so keep its view of the key in step.
        _rawKey[vk] = down;
        _physKey[vk] = down;
        if (_feeding) _shared.SetKey(vk, down);

        if (!down)
        {
            if (_swallowedKey[vk])
            {
                _swallowedKey[vk] = false;
                return true;
            }
            return false;
        }

        if (wasDown && _swallowedKey[vk]) return true; // auto-repeat of a swallowed key

        var listen = Volatile.Read(ref _listen);
        if (listen is not null && !listen.IsCompleted)
        {
            if (wasDown || !CompleteListen(listen, vk)) return false;
            _swallowedKey[vk] = true;
            return true;
        }

        var cfg = Volatile.Read(ref _config);
        if (!wasDown && vk == cfg.HotkeyVk && ModifiersMatch(CurrentModifiers(), cfg.HotkeyModifiers))
        {
            _swallowedKey[vk] = true;
            TriggerHotkey();
            return true;
        }
        if (!wasDown) NoteNearMiss(vk, cfg);

        if (_feeding && cfg.BlockMappedKeys && Volatile.Read(ref _filter).Keys[vk] && !wasDown)
        {
            _swallowedKey[vk] = true;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Answers a listen request with a key press: Esc cancels, a hotkey request waits for a non-modifier
    /// key and takes the modifiers held with it. Returns false if the key doesn't answer it.
    /// </summary>
    private bool CompleteListen(ListenRequest listen, int vk)
    {
        if (listen.IsHotkey)
        {
            if (VirtualKey.IsModifier(vk)) return false;
            var mods = CurrentModifiers();
            listen.TryComplete(vk == VirtualKey.Escape && mods == ModifierKeys.None ? null : new Hotkey(mods, vk));
        }
        else
        {
            listen.TryComplete(vk == VirtualKey.Escape ? null : InputSource.Key(vk));
        }
        return true;
    }

    /// <summary>Returns true to swallow. Same constraints as <see cref="OnKeyboardHook"/>.</summary>
    private bool OnMouseHook(uint msg, MSLLHOOKSTRUCT* m)
    {
        int button = -1;
        bool down = false;
        switch (msg)
        {
            case Native.WM_MOUSEMOVE:
                return false; // never swallowed: the cursor clip keeps it still, raw input reads the motion
            case Native.WM_LBUTTONDOWN: button = 0; down = true; break;
            case Native.WM_LBUTTONUP: button = 0; break;
            case Native.WM_RBUTTONDOWN: button = 1; down = true; break;
            case Native.WM_RBUTTONUP: button = 1; break;
            case Native.WM_MBUTTONDOWN: button = 2; down = true; break;
            case Native.WM_MBUTTONUP: button = 2; break;
            case Native.WM_XBUTTONDOWN: button = (m->mouseData >> 16) == 2 ? 4 : 3; down = true; break;
            case Native.WM_XBUTTONUP: button = (m->mouseData >> 16) == 2 ? 4 : 3; break;
            case Native.WM_MOUSEWHEEL:
            case Native.WM_MOUSEHWHEEL:
                return OnHookWheel(msg == Native.WM_MOUSEHWHEEL, (short)(m->mouseData >> 16));
            default:
                return false;
        }

        _hookMouseBtnTick = Environment.TickCount64;
        bool wasDown = _physMouse[button];
        _physMouse[button] = down;
        if (_feeding) _shared.SetMouseButton(button, down);

        if (!down)
        {
            if (_swallowedMouse[button])
            {
                _swallowedMouse[button] = false;
                return true;
            }
            return false;
        }

        var listen = Volatile.Read(ref _listen);
        if (listen is not null && !listen.IsCompleted && !listen.IsHotkey)
        {
            if (!wasDown) listen.TryComplete(InputSource.Mouse((MouseButton)button));
            _swallowedMouse[button] = true;
            return true;
        }

        if (_feeding && (_mouseLocked || (Volatile.Read(ref _config).BlockMappedKeys && Volatile.Read(ref _filter).MouseButtons[button])))
        {
            _swallowedMouse[button] = true;
            return true;
        }
        return false;
    }

    private bool OnHookWheel(bool horizontal, short delta)
    {
        _hookMouseBtnTick = Environment.TickCount64;
        if (delta == 0) return false;
        // Up/away and right are positive.
        int dir = horizontal ? (delta > 0 ? (int)WheelDirection.Right : (int)WheelDirection.Left)
                             : (delta > 0 ? (int)WheelDirection.Up : (int)WheelDirection.Down);
        if (_feeding)
        {
            int notches = horizontal ? Accumulate(ref _hookWheelH, delta) : Accumulate(ref _hookWheelV, delta);
            if (notches != 0) _shared.AddWheel(dir, Math.Abs(notches));
        }

        var listen = Volatile.Read(ref _listen);
        if (listen is not null && !listen.IsCompleted && !listen.IsHotkey)
        {
            listen.TryComplete(InputSource.Wheel((WheelDirection)dir));
            return true;
        }
        return _feeding && (_mouseLocked || (Volatile.Read(ref _config).BlockMappedKeys && Volatile.Read(ref _filter).Wheel[dir]));
    }

    /// <summary>Accumulates wheel delta (high-resolution wheels send fractions of 120) and returns whole notches.</summary>
    private static int Accumulate(ref int accumulator, int delta)
    {
        if ((accumulator > 0 && delta < 0) || (accumulator < 0 && delta > 0)) accumulator = 0; // direction change
        accumulator += delta;
        int notches = accumulator / 120;
        accumulator -= notches * 120;
        return notches;
    }

    /// <summary>
    /// From <see cref="_rawKey"/>, which both the hook and raw input keep up to date: it survives a hook
    /// reinstall (modifiers held at that moment still count) and keeps working while the hook is dead.
    /// </summary>
    private ModifierKeys CurrentModifiers() => ModifiersOf(_rawKey);

    private static ModifierKeys ModifiersOf(bool[] keys)
    {
        var m = ModifierKeys.None;
        if (keys[VirtualKey.LeftControl] || keys[VirtualKey.RightControl]) m |= ModifierKeys.Control;
        if (keys[VirtualKey.LeftAlt] || keys[VirtualKey.RightAlt]) m |= ModifierKeys.Alt;
        if (keys[VirtualKey.LeftShift] || keys[VirtualKey.RightShift]) m |= ModifierKeys.Shift;
        if (keys[VirtualKey.LeftWin] || keys[VirtualKey.RightWin]) m |= ModifierKeys.Windows;
        return m;
    }

    /// <summary>
    /// The hotkey's modifiers are all held. Extra ones are allowed, so a held Shift (mapped to a
    /// button while playing) doesn't stop the hotkey; a hotkey without modifiers needs none held.
    /// </summary>
    internal static bool ModifiersMatch(ModifierKeys held, ModifierKeys wanted) =>
        wanted == ModifierKeys.None ? held == ModifierKeys.None : (held & wanted) == wanted;

    /// <summary>
    /// Capture thread, inside the hook: a key other than the hotkey's arrived while the hotkey's
    /// modifiers were held (e.g. a laptop whose F12 sends a media key unless Fn is held). Logged
    /// later from the message loop, so the hook stays fast; at most once every 2 s.
    /// </summary>
    private void NoteNearMiss(int vk, HookConfig cfg)
    {
        if (vk == cfg.HotkeyVk || cfg.HotkeyModifiers == ModifierKeys.None || VirtualKey.IsModifier(vk)) return;
        if (!ModifiersMatch(CurrentModifiers(), cfg.HotkeyModifiers)) return;
        long now = Environment.TickCount64;
        if (now - _lastNearMissTick < NearMissLogIntervalMs) return;
        _lastNearMissTick = now;
        Native.PostMessageW(_hwnd, WM_APP_NEAR_MISS, vk, 0);
    }

    private void LogNearMiss(int vk)
    {
        var cfg = Volatile.Read(ref _config);
        _log.LogInformation("{Pressed} was pressed, which isn't the capture toggle hotkey ({Hotkey}). VKey 0x{Vk:X2}.",
            InputNames.Describe(new Hotkey(CurrentModifiers(), vk)), InputNames.Describe(new Hotkey(cfg.HotkeyModifiers, cfg.HotkeyVk)), vk);
    }

    /// <summary>Capture thread: the hook or raw input saw the hotkey. One press can reach both; it counts once.</summary>
    private void TriggerHotkey()
    {
        long now = Environment.TickCount64;
        if (now - _lastHotkeyTick < HotkeyDebounceMs) return;
        _lastHotkeyTick = now;
        Native.PostMessageW(_hwnd, WM_APP_HOTKEY, 0, 0);
    }

    /// <summary>Resolves generic Shift/Ctrl/Alt to the sided codes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int NormalizeVk(int vk, int scanCode, bool extended) => vk switch
    {
        VirtualKey.Shift => scanCode == 0x36 ? VirtualKey.RightShift : VirtualKey.LeftShift,
        VirtualKey.Control => extended ? VirtualKey.RightControl : VirtualKey.LeftControl,
        VirtualKey.Alt => extended ? VirtualKey.RightAlt : VirtualKey.LeftAlt,
        _ => vk,
    };

    // ---------------------------------------------------------------- raw input

    private void RegisterRawKeyboard()
    {
        var dev = new RAWINPUTDEVICE
        {
            usUsagePage = Native.HID_USAGE_PAGE_GENERIC,
            usUsage = Native.HID_USAGE_GENERIC_KEYBOARD,
            dwFlags = Native.RIDEV_INPUTSINK,
            hwndTarget = _hwnd,
        };
        if (Native.RegisterRawInputDevices(&dev, 1, (uint)sizeof(RAWINPUTDEVICE)) == 0)
            _log.LogWarning("Couldn't register for raw keyboard input (error {Error}).", Marshal.GetLastPInvokeError());
    }

    private void RegisterRawMouse()
    {
        var dev = new RAWINPUTDEVICE
        {
            usUsagePage = Native.HID_USAGE_PAGE_GENERIC,
            usUsage = Native.HID_USAGE_GENERIC_MOUSE,
            dwFlags = Native.RIDEV_INPUTSINK,
            hwndTarget = _hwnd,
        };
        if (Native.RegisterRawInputDevices(&dev, 1, (uint)sizeof(RAWINPUTDEVICE)) == 0)
        {
            _log.LogWarning("Couldn't register for raw mouse input (error {Error}); mouse motion won't be captured.", Marshal.GetLastPInvokeError());
            return;
        }
        _rawMouseRegistered = true;
    }

    private void UnregisterRaw(ushort usage)
    {
        var dev = new RAWINPUTDEVICE
        {
            usUsagePage = Native.HID_USAGE_PAGE_GENERIC,
            usUsage = usage,
            dwFlags = Native.RIDEV_REMOVE,
            hwndTarget = 0,
        };
        Native.RegisterRawInputDevices(&dev, 1, (uint)sizeof(RAWINPUTDEVICE));
        if (usage == Native.HID_USAGE_GENERIC_MOUSE) _rawMouseRegistered = false;
    }

    private void OnRawInput(nint hRawInput)
    {
        const int BufferSize = 128;
        byte* buffer = stackalloc byte[BufferSize];
        uint size = BufferSize;
        uint headerSize = (uint)sizeof(RAWINPUTHEADER);
        uint got = Native.GetRawInputData(hRawInput, Native.RID_INPUT, buffer, &size, headerSize);
        if (got == uint.MaxValue || got < headerSize) return;

        var header = (RAWINPUTHEADER*)buffer;
        byte* data = buffer + headerSize;
        if (header->dwType == Native.RIM_TYPEKEYBOARD && got >= headerSize + sizeof(RAWKEYBOARD))
        {
            OnRawKeyboard((RAWKEYBOARD*)data);
        }
        else if (header->dwType == Native.RIM_TYPEMOUSE && got >= headerSize + sizeof(RAWMOUSE))
        {
            OnRawMouse((RAWMOUSE*)data);
        }
    }

    private void OnRawKeyboard(RAWKEYBOARD* k)
    {
        int vk = k->VKey;
        // Filler events from escape sequences (some laptop keyboards send them for Fn and hotkeys too).
        // The hook never sees these, so they mustn't count as raw activity for the watchdog.
        if (vk is 0 or 0xFF) return;
        _rawKbTick = Environment.TickCount64;
        _lastRawVk = (ushort)vk;

        // Windows calls the hook before it makes the raw input event (a key the hook swallows never gets
        // here), so a raw event with no hook call since the last one is a key the hook missed. Put a new
        // hook in place right away instead of waiting for the watchdog: until then no key is blocked, so
        // Space or Enter would also press whatever button has focus in the app.
        bool missed = _kbHook != 0 && _hookKbCalls == _hookKbCallsAtLastRaw;
        _hookKbCallsAtLastRaw = _hookKbCalls;
        if (missed && Environment.TickCount64 - _lastKbReinstallTick >= 500)
        {
            _log.LogDebug("The keyboard hook missed VKey 0x{Vk:X2}; reinstalling it now.", vk);
            ReinstallKeyboardHook();
        }
        bool e0 = (k->Flags & Native.RI_KEY_E0) != 0;
        vk = NormalizeVk(vk, k->MakeCode, e0);
        if ((uint)vk >= 255) return;
        bool up = (k->Flags & Native.RI_KEY_BREAK) != 0;
        bool wasDown = _rawKey[vk];
        _rawKey[vk] = !up;

        // A live hook swallows the key that answers a listen request (binding a key, recording a
        // shortcut), so raw input only sees it when Windows didn't call the hook. Windows sometimes skips
        // the hook for seconds at a time (most often just after start-up), so answer from here too.
        var listen = Volatile.Read(ref _listen);
        if (listen is not null && !listen.IsCompleted)
        {
            if (!up && !wasDown && CompleteListen(listen, vk))
                _log.LogDebug("Listen answered by raw input (the keyboard hook missed VKey 0x{Vk:X2}).", vk);
            return;
        }

        // Same for the capture hotkey: toggle from here when the hook missed it.
        var cfg = Volatile.Read(ref _config);
        if (!up && !wasDown && vk == cfg.HotkeyVk && ModifiersMatch(CurrentModifiers(), cfg.HotkeyModifiers))
        {
            _log.LogDebug("Capture toggle hotkey seen by raw input (the keyboard hook missed it).");
            TriggerHotkey();
        }
        else if (!up && !wasDown)
        {
            NoteNearMiss(vk, cfg);
        }

        if (!_feeding) return;
        // The hook (if alive) has already set this; this only matters when the hook is gone.
        _shared.SetKey(vk, !up);
    }

    private void OnRawMouse(RAWMOUSE* m)
    {
        ushort flags = m->usButtonFlags;
        if (flags != 0) _rawMouseBtnTick = Environment.TickCount64;
        if (!_feeding) return;

        if ((m->usFlags & Native.MOUSE_MOVE_ABSOLUTE) != 0)
        {
            // Tablets, remote desktop, some VMs: absolute 0..65535 coordinates. Convert to pixels and diff.
            bool virtualDesktop = (m->usFlags & Native.MOUSE_VIRTUAL_DESKTOP) != 0;
            int w = Native.GetSystemMetrics(virtualDesktop ? Native.SM_CXVIRTUALSCREEN : 0);
            int h = Native.GetSystemMetrics(virtualDesktop ? Native.SM_CYVIRTUALSCREEN : 1);
            int x = (int)(m->lLastX / 65535.0 * w);
            int y = (int)(m->lLastY / 65535.0 * h);
            if (_haveAbs) _shared.AddMotion(x - _lastAbsX, y - _lastAbsY);
            _lastAbsX = x;
            _lastAbsY = y;
            _haveAbs = true;
        }
        else if (m->lLastX != 0 || m->lLastY != 0)
        {
            _shared.AddMotion(m->lLastX, m->lLastY);
        }

        if (flags == 0 || _mouseHook != 0) return; // the hook is the source for buttons and wheel

        ApplyRawButton(flags, Native.RI_MOUSE_LEFT_BUTTON_DOWN, Native.RI_MOUSE_LEFT_BUTTON_UP, 0);
        ApplyRawButton(flags, Native.RI_MOUSE_RIGHT_BUTTON_DOWN, Native.RI_MOUSE_RIGHT_BUTTON_UP, 1);
        ApplyRawButton(flags, Native.RI_MOUSE_MIDDLE_BUTTON_DOWN, Native.RI_MOUSE_MIDDLE_BUTTON_UP, 2);
        ApplyRawButton(flags, Native.RI_MOUSE_BUTTON_4_DOWN, Native.RI_MOUSE_BUTTON_4_UP, 3);
        ApplyRawButton(flags, Native.RI_MOUSE_BUTTON_5_DOWN, Native.RI_MOUSE_BUTTON_5_UP, 4);
        if ((flags & Native.RI_MOUSE_WHEEL) != 0)
        {
            int n = Accumulate(ref _rawWheelV, (short)m->usButtonData);
            if (n != 0) _shared.AddWheel(n > 0 ? (int)WheelDirection.Up : (int)WheelDirection.Down, Math.Abs(n));
        }
        if ((flags & Native.RI_MOUSE_HWHEEL) != 0)
        {
            int n = Accumulate(ref _rawWheelH, (short)m->usButtonData);
            if (n != 0) _shared.AddWheel(n > 0 ? (int)WheelDirection.Right : (int)WheelDirection.Left, Math.Abs(n));
        }
    }

    private void ApplyRawButton(ushort flags, ushort downFlag, ushort upFlag, int button)
    {
        if ((flags & downFlag) != 0) _shared.SetMouseButton(button, true);
        if ((flags & upFlag) != 0) _shared.SetMouseButton(button, false);
    }

    private sealed class Win32Exception(string function)
        : Exception($"{function} failed (error {Marshal.GetLastPInvokeError()}).");
}
