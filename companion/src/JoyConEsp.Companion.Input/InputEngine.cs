using System.Collections.Concurrent;
using System.Diagnostics;
using JoyConEsp.Companion.Input.Mapping;
using JoyConEsp.Companion.Input.Platform;
using JoyConEsp.Companion.Input.Platform.Hid;
using JoyConEsp.Companion.Input.Platform.XInput;
using JoyConEsp.Companion.Input.Profiles;
using JoyConEsp.Companion.Switch;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoyConEsp.Companion.Input;

/// <summary>
/// The Windows input engine: keyboard/mouse capture (raw input + low-level hooks), gamepads (XInput,
/// plus Switch Pro, PlayStation and generic HID pads read on their own threads), the mapping evaluator and macros.
/// <para><b>Threads.</b> Two background threads are started by <see cref="Start"/>:</para>
/// <list type="bullet">
/// <item><b>Capture thread</b> (STA, message loop): raw input, hooks, cursor clip, session lock. Raises
/// <see cref="CaptureStateChanged"/>.</item>
/// <item><b>Tick thread</b> (highest priority, 250 Hz on a high-resolution waitable timer): polls pads,
/// runs the evaluator, applies rumble. Raises <see cref="InputChanged"/>, <see cref="ActionTriggered"/> and
/// <see cref="GamepadsChanged"/>.</item>
/// </list>
/// <para>Handlers run on those threads: keep them short and marshal to the UI thread yourself. A
/// handler that throws is logged and doesn't stop the engine. All public members are thread-safe.</para>
/// <para><b>Gamepads</b> are read and mapped even when keyboard/mouse capture is Off or Suspended: they
/// don't interfere with other apps, so a pad keeps working while the companion window isn't capturing.
/// Output is suspended only while listening for a binding.</para>
/// </summary>
public sealed class InputEngine : IInputEngine
{
    /// <summary>Tick period.</summary>
    public static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(4);

    /// <summary>While the output isn't neutral, <see cref="InputChanged"/> repeats at least this often.</summary>
    public static readonly TimeSpan KeepAliveInterval = TimeSpan.FromMilliseconds(50);

    private readonly ILogger<InputEngine> _log;
    private readonly IClock _clock;
    private readonly SharedInputState _shared = new();
    private readonly Win32CaptureHost _host;
    private readonly XInputPoller _pads;
    private readonly HidGamepadSource _hidPads;
    private uint _padHeld;
    private readonly InputSnapshot _snapshot = new();
    private readonly MappingEvaluator _evaluator;
    private readonly MacroRecorder _recorder = new();
    private readonly Lock _recorderLock = new();
    private readonly Lock _currentLock = new();
    private readonly Lock _configLock = new();
    private readonly ConcurrentQueue<Guid> _playRequests = new();

    private Thread? _tickThread;
    private volatile bool _stopping;
    private int _started, _disposed;

    // Configuration
    private volatile MappingProfile _profile;
    private CaptureSettings _settings = new();
    private bool _captureEnabled, _appFocused;
    private MappingProfile? _pendingProfile;
    private int _pendingRelease, _pendingStopMacros;
    private float _rumbleTarget;

    // Output
    private ControllerInput _current;
    private ControllerInput _lastRaised;
    private TimeSpan _lastRaisedAt;
    private uint _lastPadButtons;
    private bool _lastPadLT, _lastPadRT;

    /// <summary>Creates the engine (nothing runs until <see cref="Start"/>).</summary>
    public InputEngine(ILogger<InputEngine>? logger = null, IClock? clock = null)
    {
        _log = logger ?? NullLogger<InputEngine>.Instance;
        _clock = clock ?? SystemClock.Instance;
        _profile = BuiltInProfiles.KeyboardMouse();
        _evaluator = new MappingEvaluator(_profile);
        _host = new Win32CaptureHost(_shared, _log);
        _host.StateChanged += OnCaptureStateChanged;
        _host.HotkeyPressed += () => CaptureEnabled = !CaptureEnabled;
        _host.SetFilter(HookFilter.From(_profile));
        _pads = new XInputPoller(_log);
        _hidPads = new HidGamepadSource(_log);
    }

    /// <inheritdoc />
    public event EventHandler? CaptureStateChanged;

    /// <inheritdoc />
    public event EventHandler<ControllerInput>? InputChanged;

    /// <inheritdoc />
    public event EventHandler<EngineAction>? ActionTriggered;

    /// <inheritdoc />
    public event EventHandler? MacroBlocked;

    private volatile bool _macrosAllowed = true;

    /// <inheritdoc />
    public bool MacrosAllowed
    {
        get => _macrosAllowed;
        set
        {
            if (_macrosAllowed == value) return;
            _macrosAllowed = value;
            if (!value) StopAllMacros();
            _log.LogInformation("Macros {State}.", value ? "allowed" : "not allowed");
        }
    }

    /// <inheritdoc />
    public event EventHandler? GamepadsChanged;

    /// <inheritdoc />
    public bool CaptureEnabled
    {
        get { lock (_configLock) return _captureEnabled; }
        set
        {
            lock (_configLock)
            {
                if (_captureEnabled == value) return;
                _captureEnabled = value;
            }
            _log.LogInformation("Capture {State} by the user.", value ? "enabled" : "disabled");
            PushInputs();
        }
    }

    /// <inheritdoc />
    public CaptureState CaptureState => _host.State;

    /// <inheritdoc />
    public MappingProfile Profile => _profile;

    /// <inheritdoc />
    public ControllerInput CurrentInput
    {
        get { lock (_currentLock) return _current; }
    }

    /// <inheritdoc />
    public bool IsRecordingMacro
    {
        get { lock (_recorderLock) return _recorder.IsRecording; }
    }

    /// <summary>True when the tick loop uses the high-resolution waitable timer (diagnostics).</summary>
    public bool UsesHighResolutionTimer { get; private set; }

    /// <summary>Number of ticks run so far (diagnostics).</summary>
    public long TickCount => Interlocked.Read(ref _tickCount);
    private long _tickCount;

    internal Win32CaptureHost Host => _host;

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">Another engine is already capturing in this process, or the capture thread failed.</exception>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0) return;

        PushInputs();
        _host.SetConfig(HookConfig.From(Settings));
        _host.Start();
        _hidPads.Start();

        _tickThread = new Thread(TickLoop)
        {
            Name = "JoyConEsp input tick",
            IsBackground = true,
            Priority = ThreadPriority.Highest,
        };
        _tickThread.Start();
        _log.LogInformation("Input engine started.");
    }

    /// <inheritdoc />
    public void SetProfile(MappingProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var copy = ProfileCloner.DeepClone(profile);
        _profile = copy;
        Volatile.Write(ref _pendingProfile, copy);
        _host.SetFilter(HookFilter.From(copy));
        _log.LogInformation("Profile \"{Name}\" active.", copy.Name);
    }

    /// <inheritdoc />
    public void ApplySettings(CaptureSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var copy = new CaptureSettings
        {
            Mode = settings.Mode,
            BlockMappedKeys = settings.BlockMappedKeys,
            LockMouse = settings.LockMouse,
            ToggleHotkey = settings.ToggleHotkey ?? Hotkey.DefaultCaptureToggle,
            AutoReleaseOnSecureDesktop = settings.AutoReleaseOnSecureDesktop,
        };
        lock (_configLock) _settings = copy;
        _host.SetConfig(HookConfig.From(copy));
        PushInputs();
    }

    /// <inheritdoc />
    public void SetAppFocused(bool focused)
    {
        lock (_configLock)
        {
            if (_appFocused == focused) return;
            _appFocused = focused;
        }
        PushInputs();
    }

    /// <inheritdoc />
    public uint GamepadButtonsHeld => Volatile.Read(ref _padHeld);

    /// <inheritdoc />
    public IReadOnlyList<GamepadInfo> GetGamepads() => [.. _pads.Gamepads, .. _hidPads.Gamepads];

    /// <inheritdoc />
    public PadAxesSnapshot? GetGamepadAxes() => _hidPads.ActiveAxes();

    /// <inheritdoc />
    public void SetPadAxisLayouts(IReadOnlyDictionary<string, PadAxisLayout> layouts)
    {
        ArgumentNullException.ThrowIfNull(layouts);
        _hidPads.SetAxisLayouts(layouts);
    }

    private volatile bool _gamepadPaused;

    /// <inheritdoc />
    public bool GamepadPaused
    {
        get => _gamepadPaused;
        set => _gamepadPaused = value;
    }

    /// <inheritdoc />
    public void SetRumble(float amplitude)
    {
        if (!float.IsFinite(amplitude)) amplitude = 0;
        Volatile.Write(ref _rumbleTarget, Math.Clamp(amplitude, 0f, 1f));
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The engine isn't started.</exception>
    public async Task<InputSource?> ListenForInputAsync(TimeSpan timeout, CancellationToken ct)
    {
        var result = await ListenAsync(hotkey: false, timeout, ct).ConfigureAwait(false);
        return result as InputSource;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The engine isn't started.</exception>
    public async Task<Hotkey?> ListenForHotkeyAsync(TimeSpan timeout, CancellationToken ct)
    {
        var result = await ListenAsync(hotkey: true, timeout, ct).ConfigureAwait(false);
        return result as Hotkey;
    }

    private async Task<object?> ListenAsync(bool hotkey, TimeSpan timeout, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _started) == 0) throw new InvalidOperationException("Start the input engine first.");

        var request = new ListenRequest(hotkey);
        _host.Listen?.TryComplete(null); // a newer request replaces an older one
        _host.Listen = request;
        try
        {
            var result = await request.Completion.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
            _log.LogDebug("Listen result: {Result}.", result ?? "(cancelled)");
            return result;
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            request.TryComplete(null);
            if (ReferenceEquals(_host.Listen, request)) _host.Listen = null;
        }
    }

    /// <inheritdoc />
    public void StartMacroRecording()
    {
        lock (_recorderLock) _recorder.Start(_clock.Now);
        _log.LogInformation("Macro recording started.");
    }

    /// <inheritdoc />
    public IReadOnlyList<MacroStep> StopMacroRecording()
    {
        IReadOnlyList<MacroStep> steps;
        lock (_recorderLock) steps = _recorder.Stop(_clock.Now);
        _log.LogInformation("Macro recording stopped: {Count} steps.", steps.Count);
        return steps;
    }

    /// <inheritdoc />
    public void PlayMacro(Guid macroId) => _playRequests.Enqueue(macroId);

    /// <inheritdoc />
    public void StopAllMacros() => Interlocked.Exchange(ref _pendingStopMacros, 1);

    private CaptureSettings Settings
    {
        get { lock (_configLock) return _settings; }
    }

    private void PushInputs()
    {
        CaptureInputs inputs;
        lock (_configLock)
        {
            inputs = new CaptureInputs(_captureEnabled, _settings.Mode, _appFocused, _settings.AutoReleaseOnSecureDesktop);
        }
        _host.SetInputs(inputs);
    }

    private void OnCaptureStateChanged(CaptureState old, CaptureState next)
    {
        if (old == CaptureState.Active)
        {
            // Toggles and macros started from the keyboard shouldn't outlive capture.
            Interlocked.Exchange(ref _pendingRelease, 1);
        }
        if (next == CaptureState.Off) Volatile.Write(ref _rumbleTarget, 0f);
        try
        {
            CaptureStateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "A CaptureStateChanged handler threw.");
        }
    }

    // ---------------------------------------------------------------- tick loop

    private void TickLoop()
    {
        using var waiter = new PrecisionWaiter(_log);
        UsesHighResolutionTimer = waiter.IsHighResolution;
        long period = (long)(TickInterval.TotalSeconds * Stopwatch.Frequency);
        long next = Stopwatch.GetTimestamp();
        int errors = 0;

        while (!_stopping)
        {
            try
            {
                Tick();
                errors = 0;
            }
            catch (Exception ex)
            {
                if (errors++ < 5) _log.LogError(ex, "Input tick failed.");
                if (errors == 5) _log.LogError("Input tick keeps failing; further errors are suppressed.");
            }
            Interlocked.Increment(ref _tickCount);

            next += period;
            long now = Stopwatch.GetTimestamp();
            if (now - next > 2 * period) next = now + period; // fell behind (debugger, suspend): resync
            waiter.WaitUntil(next);
        }

        try
        {
            _pads.SetRumble(-1, 0, 0, Environment.TickCount64);
            _pads.StopAllRumble();
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Stopping rumble failed.");
        }
    }

    private void Tick()
    {
        var now = _clock.Now;
        long nowMs = Environment.TickCount64;

        // Requests from other threads.
        if (Interlocked.Exchange(ref _pendingProfile, null) is { } profile)
        {
            _evaluator.SetProfile(profile, latchHeldSources: true);
            _lastPadButtons = 0;
        }
        if (Interlocked.Exchange(ref _pendingRelease, 0) != 0) _evaluator.ReleaseAll();
        if (Interlocked.Exchange(ref _pendingStopMacros, 0) != 0) _evaluator.Macros.StopAll();
        _evaluator.MacrosAllowed = _macrosAllowed;
        bool macroBlocked = false;
        while (_playRequests.TryDequeue(out var macroId))
        {
            if (!_macrosAllowed)
            {
                macroBlocked = true;
                continue;
            }

            int index = _evaluator.Macros.IndexOf(macroId);
            if (index >= 0) _evaluator.Macros.PlayOnce(index, now);
            else _log.LogWarning("PlayMacro: the active profile has no macro {Id}.", macroId);
        }

        // Gamepads.
        var gp = _evaluator.Profile.Gamepad;
        bool padsChanged = _pads.Poll(gp.PlayerIndex, nowMs, out var pad, out int padSlot);
        // Other pads (Switch Pro Controller, PlayStation, generic HID) when no XInput pad is in use.
        if (_hidPads.Poll(out var hidPad)) padsChanged = true;
        if (!pad.Connected && hidPad.Connected) pad = hidPad; // padSlot stays -1: no rumble for these
        if (padsChanged) Raise(GamepadsChanged);

        // Keyboard and mouse.
        var listen = _host.Listen;
        bool listening = listen is not null && !listen.IsCompleted;
        if (_host.State == CaptureState.Active) _shared.TakeInto(_snapshot);
        else
        {
            _snapshot.ClearKeyboardMouse();
            _shared.DiscardMotion();
        }

        if (listening)
        {
            DetectPadPressForListen(listen!, in pad);
            _snapshot.ClearKeyboardMouse();
            pad = default;
        }
        else
        {
            RememberPad(in pad);
        }
        if (_gamepadPaused) pad = default;
        _snapshot.Gamepad = pad;
        _snapshot.Timestamp = now;
        uint held = pad.Connected ? pad.Buttons : 0;
        if (pad.LeftTrigger > gp.TriggerThreshold) held |= GamepadState.Bit(GamepadButton.LeftTrigger);
        if (pad.RightTrigger > gp.TriggerThreshold) held |= GamepadState.Bit(GamepadButton.RightTrigger);
        Volatile.Write(ref _padHeld, held);

        var output = _evaluator.Evaluate(_snapshot, now);
        if (macroBlocked || _evaluator.MacroBlocked)
        {
            try
            {
                MacroBlocked?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "A MacroBlocked handler threw.");
            }
        }

        // Actions.
        var actions = _evaluator.TriggeredActions;
        for (int i = 0; i < actions.Count; i++)
        {
            var action = actions[i];
            if (action == EngineAction.ToggleCapture) CaptureEnabled = !CaptureEnabled;
            _log.LogDebug("Action {Action}.", action);
            try
            {
                ActionTriggered?.Invoke(this, action);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "An ActionTriggered handler threw.");
            }
        }

        lock (_currentLock) _current = output;
        if (_recorder.IsRecording)
        {
            lock (_recorderLock) _recorder.Sample(in output, now);
        }

        if (output != _lastRaised || (!output.IsNeutral && now - _lastRaisedAt >= KeepAliveInterval))
        {
            _lastRaised = output;
            _lastRaisedAt = now;
            try
            {
                InputChanged?.Invoke(this, output);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "An InputChanged handler threw.");
            }
        }

        // Rumble.
        float amp = Volatile.Read(ref _rumbleTarget);
        if (!gp.Enabled || !gp.Rumble || padSlot < 0) amp = 0;
        amp *= Math.Clamp(float.IsFinite(gp.RumbleStrength) ? gp.RumbleStrength : 1f, 0f, 1f);
        ushort low = (ushort)(Math.Clamp(amp, 0f, 1f) * ushort.MaxValue);
        ushort high = (ushort)(Math.Clamp(amp * 0.8f, 0f, 1f) * ushort.MaxValue);
        _pads.SetRumble(padSlot, low, high, nowMs);
    }

    private void RememberPad(in GamepadState pad)
    {
        _lastPadButtons = pad.Buttons;
        _lastPadLT = pad.LeftTrigger > 0.5f;
        _lastPadRT = pad.RightTrigger > 0.5f;
    }

    private void DetectPadPressForListen(ListenRequest listen, in GamepadState pad)
    {
        if (listen.IsHotkey || !pad.Connected)
        {
            RememberPad(in pad);
            return;
        }
        uint pressed = pad.Buttons & ~_lastPadButtons;
        bool lt = pad.LeftTrigger > 0.5f, rt = pad.RightTrigger > 0.5f;
        GamepadButton? hit = null;
        if (pressed != 0)
        {
            for (int i = 0; i <= (int)GamepadButton.Button24; i++)
            {
                if (i is (int)GamepadButton.LeftTrigger or (int)GamepadButton.RightTrigger) continue; // analog, below
                if ((pressed & (1u << i)) != 0) { hit = (GamepadButton)i; break; }
            }
        }
        else if (lt && !_lastPadLT) hit = GamepadButton.LeftTrigger;
        else if (rt && !_lastPadRT) hit = GamepadButton.RightTrigger;
        RememberPad(in pad);
        if (hit is { } b) listen.TryComplete(InputSource.Pad(b));
    }

    private void Raise(EventHandler? handler)
    {
        try
        {
            handler?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "An input engine event handler threw.");
        }
    }

    /// <summary>Stops the tick loop, removes the hooks, releases the cursor, stops rumble and joins the threads.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stopping = true;
        _host.Listen?.TryComplete(null);
        var t = _tickThread;
        if (t is not null && t != Thread.CurrentThread && !t.Join(TimeSpan.FromSeconds(2)))
            _log.LogWarning("The input tick thread didn't stop within 2 s.");
        _host.Dispose();
        _hidPads.Dispose();
        lock (_currentLock) _current = ControllerInput.Neutral;
        if (Volatile.Read(ref _started) != 0) _log.LogInformation("Input engine stopped.");
    }
}
