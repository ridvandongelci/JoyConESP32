using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Input;

public enum CaptureState
{
    /// <summary>Capture is off; the keyboard and mouse behave normally.</summary>
    Off,

    /// <summary>Mapped input goes to the Switch.</summary>
    Active,

    /// <summary>
    /// Wanted on, but paused: the app isn't focused in WhenAppFocused mode, the
    /// session is locked, or the UI is waiting for "press a key to bind".
    /// </summary>
    Suspended,
}

public sealed record GamepadInfo(int Index, string Name, bool SupportsRumble);

/// <summary>
/// Turns keyboard, mouse and gamepad input into <see cref="ControllerInput"/> using
/// the active <see cref="MappingProfile"/>. Runs its own input thread (raw input,
/// low-level hooks, XInput polling). Events are raised on that thread.
/// </summary>
public interface IInputEngine : IDisposable
{
    /// <summary>Starts the input thread. Call once, from any thread.</summary>
    void Start();

    /// <summary>What the user asked for (toggle, hotkey, tray menu).</summary>
    bool CaptureEnabled { get; set; }

    CaptureState CaptureState { get; }
    event EventHandler? CaptureStateChanged;

    MappingProfile Profile { get; }

    /// <summary>Switches profile atomically; held inputs are released first.</summary>
    void SetProfile(MappingProfile profile);

    void ApplySettings(CaptureSettings settings);

    /// <summary>The app window's focus, used in <see cref="CaptureMode.WhenAppFocused"/>.</summary>
    void SetAppFocused(bool focused);

    /// <summary>Latest computed state.</summary>
    ControllerInput CurrentInput { get; }

    /// <summary>
    /// Raised when the computed state changes (at most every 4 ms), and every 50 ms
    /// while not neutral, so the consumer can keep the device alive. Gamepad input is
    /// included even when capture is off (it doesn't interfere with other apps).
    /// </summary>
    event EventHandler<ControllerInput>? InputChanged;

    /// <summary>App-level actions from bindings (next profile, amiibo toggle, ...).</summary>
    event EventHandler<EngineAction>? ActionTriggered;

    IReadOnlyList<GamepadInfo> GetGamepads();

    /// <summary>
    /// Gamepad buttons held right now: bit <c>(int)GamepadButton</c>, triggers past the profile's
    /// threshold. 0 when no pad is connected. For live views; not affected by the mapping.
    /// </summary>
    uint GamepadButtonsHeld { get; }
    event EventHandler? GamepadsChanged;

    /// <summary>Forwards Switch rumble (0..1) to the active gamepad, if enabled in the profile.</summary>
    void SetRumble(float amplitude);

    /// <summary>
    /// The raw axes of the HID gamepad used most recently (not XInput pads, whose sticks are fixed), or null if
    /// none is connected. For the stick set-up; any thread.
    /// </summary>
    PadAxesSnapshot? GetGamepadAxes();

    /// <summary>Which axes each HID gamepad model reports its sticks on, keyed by <see cref="PadAxesSnapshot.DeviceKey"/>.</summary>
    void SetPadAxisLayouts(IReadOnlyDictionary<string, PadAxisLayout> layouts);

    /// <summary>While true, gamepads send nothing to the Switch (the stick set-up moves the sticks on purpose).</summary>
    bool GamepadPaused { get; set; }

    /// <summary>
    /// Waits for the next key, mouse button, wheel notch or gamepad button, for "press
    /// the key to bind" dialogs. Capture output is suspended meanwhile, and the input
    /// isn't delivered to other apps. Esc cancels (returns null).
    /// </summary>
    Task<InputSource?> ListenForInputAsync(TimeSpan timeout, CancellationToken ct);

    /// <summary>Same as <see cref="ListenForInputAsync"/>, but records a modifier+key combination.</summary>
    Task<Hotkey?> ListenForHotkeyAsync(TimeSpan timeout, CancellationToken ct);

    /// <summary>Starts recording a macro from the live computed input; stop returns the steps.</summary>
    void StartMacroRecording();

    IReadOnlyList<MacroStep> StopMacroRecording();

    bool IsRecordingMacro { get; }

    /// <summary>Plays a macro of the active profile once (for the UI's test button).</summary>
    void PlayMacro(Guid macroId);

    void StopAllMacros();

    /// <summary>
    /// False: macros don't play (macro keys and <see cref="PlayMacro"/> do nothing, and running macros
    /// stop); <see cref="MacroBlocked"/> is raised instead. Used for the licence. Default true.
    /// </summary>
    bool MacrosAllowed { get; set; }

    /// <summary>Raised (on the input thread) when a macro key or <see cref="PlayMacro"/> was ignored because <see cref="MacrosAllowed"/> is false.</summary>
    event EventHandler? MacroBlocked;
}

/// <summary>Mapping profiles on disk (%AppData%\ESPCon\profiles). Thread-safe.</summary>
public interface IProfileStore
{
    /// <summary>User profiles followed by the built-in templates.</summary>
    IReadOnlyList<MappingProfile> Profiles { get; }

    event EventHandler? Changed;

    /// <summary>Loads profiles. On first run, creates editable copies of the templates.</summary>
    Task LoadAsync(CancellationToken ct = default);

    /// <summary>The profile with that id, or the default "Keyboard &amp; Mouse" profile.</summary>
    MappingProfile GetOrDefault(Guid? id);

    Task SaveAsync(MappingProfile profile, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);

    /// <summary>A deep copy with a new id and name (not saved yet).</summary>
    MappingProfile Duplicate(MappingProfile profile, string newName);

    /// <summary>Validates, gives the profile a new id if it clashes, and saves.</summary>
    Task<MappingProfile> ImportAsync(string path, CancellationToken ct = default);

    Task ExportAsync(Guid id, string path, CancellationToken ct = default);

    /// <summary>Problems a profile has (unknown macro ids, out-of-range values), for the editor.</summary>
    IReadOnlyList<string> Validate(MappingProfile profile);
}
