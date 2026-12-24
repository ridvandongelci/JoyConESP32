using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Device;

public enum ChipFamily
{
    Unknown,
    Esp32,
    Esp32S2,
    Esp32S3,
    Esp32C2,
    Esp32C3,
    Esp32C5,
    Esp32C6,
    Esp32C61,
    Esp32H2,
    Esp32P4,
    Esp8266,
}

/// <summary>What the ROM bootloader reports about the chip.</summary>
public sealed record ChipInfo
{
    public required ChipFamily Family { get; init; }

    /// <summary>"ESP32-D0WD-V3 (revision v3.1)".</summary>
    public required string Description { get; init; }

    /// <summary>Wi-Fi MAC "AA:BB:...", or null if it couldn't be read.</summary>
    public string? MacAddress { get; init; }

    /// <summary>Only the original ESP32 has Bluetooth Classic, which the Switch needs.</summary>
    public bool HasBluetoothClassic => Family == ChipFamily.Esp32;

    /// <summary>Detected flash size in bytes, or null if unknown.</summary>
    public long? FlashSize { get; init; }
}

/// <summary>Finds candidate serial ports and watches for plug/unplug.</summary>
public interface IDeviceDiscovery : IDisposable
{
    /// <summary>Current serial ports, known ESP32 bridges first.</summary>
    IReadOnlyList<SerialDeviceCandidate> GetDevices();

    /// <summary>Raised (on a thread-pool thread) when ports appear or disappear.</summary>
    event EventHandler? DevicesChanged;

    /// <summary>Starts watching for USB changes. Idempotent.</summary>
    void StartWatching();

    /// <summary>
    /// Identifies what is on the port: ESPCon firmware (HELLO), legacy firmware
    /// (console banner), or, if <paramref name="allowBootloader"/>, a chip that the
    /// ROM bootloader identifies. The bootloader check resets the board.
    /// </summary>
    Task<DeviceProbeResult> ProbeAsync(SerialDeviceCandidate device, bool allowBootloader, CancellationToken ct);
}

/// <summary>One open companion-protocol session on a port. Thread-safe.</summary>
public interface IDongleConnection : IAsyncDisposable
{
    string PortName { get; }
    DeviceInfo Info { get; }
    DeviceStatus? LastStatus { get; }
    bool IsOpen { get; }

    event EventHandler<DeviceStatus>? StatusChanged;

    /// <summary>Rumble amplitude 0..1.</summary>
    event EventHandler<float>? RumbleChanged;

    /// <summary>The console wrote the amiibo on the reader (game save data). The full 540-byte image.</summary>
    event EventHandler<byte[]>? AmiiboWritten;

    event EventHandler<DeviceLogEntry>? LogReceived;

    /// <summary>The port closed: unplugged, reset, or <see cref="IAsyncDisposable.DisposeAsync"/>.</summary>
    event EventHandler<DeviceError?>? Closed;

    /// <summary>
    /// Queues the latest input. Never blocks. The connection coalesces calls (at most
    /// about 125 SET_INPUT per second) and repeats the last state as a keepalive
    /// while anything is pressed.
    /// </summary>
    void SendInput(in ControllerInput input);

    Task ClearInputAsync(CancellationToken ct = default);
    Task<DeviceStatus> GetStatusAsync(CancellationToken ct = default);

    /// <summary>Validates and loads an amiibo image (stored on the board).</summary>
    Task LoadAmiiboAsync(byte[] data, bool placeOnReader, CancellationToken ct = default);

    Task SetAmiiboOnReaderAsync(bool onReader, CancellationToken ct = default);
    Task ClearAmiiboAsync(CancellationToken ct = default);

    /// <summary>Current amiibo image on the board, or null if none is loaded.</summary>
    Task<byte[]?> ReadAmiiboAsync(CancellationToken ct = default);

    Task StartPairingAsync(CancellationToken ct = default);

    /// <summary>
    /// False disconnects from the Switch and stays disconnected (no reconnecting) until called with
    /// true or the board restarts. Needs <see cref="DeviceCapabilities.LinkControl"/>.
    /// </summary>
    Task SetLinkEnabledAsync(bool enabled, CancellationToken ct = default);

    /// <summary>The board reboots, and the connection closes.</summary>
    Task SetControllerTypeAsync(ControllerType type, CancellationToken ct = default);

    Task RebootAsync(CancellationToken ct = default);
    Task FactoryResetAsync(CancellationToken ct = default);
    Task SetWifiEnabledAsync(bool enabled, CancellationToken ct = default);
    Task<ControllerColors> GetColorsAsync(CancellationToken ct = default);
    Task SetColorsAsync(ControllerColors colors, CancellationToken ct = default);

    /// <summary>The licence blob stored on the board (empty when none). Needs <see cref="DeviceCapabilities.Licence"/>.</summary>
    Task<byte[]> GetLicenceAsync(CancellationToken ct = default);

    /// <summary>Stores a licence blob on the board (at most 1024 bytes; empty erases it). Needs <see cref="DeviceCapabilities.Licence"/>.</summary>
    Task SetLicenceAsync(byte[] data, CancellationToken ct = default);
}

public enum DongleState
{
    /// <summary>No dongle chosen, or the chosen one isn't plugged in.</summary>
    NoDevice,

    Connecting,
    Connected,

    /// <summary>The device is present but has no (or outdated) ESPCon firmware.</summary>
    NeedsFirmware,

    /// <summary>The port is lent out for flashing (see <see cref="IDongleManager.RunWithPortAsync{T}"/>).</summary>
    Busy,

    Error,
}

/// <summary>
/// Owns the connection to the user's dongle: connects, reconnects after unplug or
/// reboot, and identifies the dongle by Bluetooth address rather than by COM port.
/// Singleton. Events are raised on thread-pool threads.
/// </summary>
public interface IDongleManager : IAsyncDisposable
{
    DongleState State { get; }

    /// <summary>A human-readable line for the current state ("Connected on COM4", "Board unplugged").</summary>
    string StateMessage { get; }

    DeviceError? LastError { get; }

    /// <summary>The open connection, or null unless <see cref="State"/> is Connected.</summary>
    IDongleConnection? Connection { get; }

    SerialDeviceCandidate? Device { get; }
    DeviceInfo? Info { get; }
    DeviceStatus? Status { get; }

    /// <summary>Bluetooth address of the dongle to use automatically (persisted by the app).</summary>
    string? PreferredDongleAddress { get; set; }

    /// <summary>Reconnect automatically when the dongle comes back. Default true.</summary>
    bool AutoReconnect { get; set; }

    event EventHandler? StateChanged;
    event EventHandler<DeviceStatus>? StatusChanged;
    event EventHandler<float>? RumbleChanged;
    event EventHandler<byte[]>? AmiiboWritten;
    event EventHandler<DeviceLogEntry>? LogReceived;

    /// <summary>Starts watching for devices and connects to the preferred dongle if present.</summary>
    void Start();

    Task<bool> ConnectAsync(SerialDeviceCandidate device, CancellationToken ct = default);
    Task DisconnectAsync();

    /// <summary>Forwards to the current connection; ignored when not connected.</summary>
    void SendInput(in ControllerInput input);

    /// <summary>
    /// Closes the connection, gives the raw port to <paramref name="action"/> (for
    /// flashing), then reconnects. State is <see cref="DongleState.Busy"/> meanwhile.
    /// </summary>
    Task<T> RunWithPortAsync<T>(SerialDeviceCandidate device, Func<string, CancellationToken, Task<T>> action, CancellationToken ct = default);
}
