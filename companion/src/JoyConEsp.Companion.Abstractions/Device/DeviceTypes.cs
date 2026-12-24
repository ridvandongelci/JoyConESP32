using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Device;

/// <summary>A serial port, plus whatever Windows knows about the USB device behind it.</summary>
public sealed record SerialDeviceCandidate
{
    /// <summary>"COM4".</summary>
    public required string PortName { get; init; }

    /// <summary>Device Manager name, e.g. "USB-Enhanced-SERIAL CH9102 (COM4)".</summary>
    public required string FriendlyName { get; init; }

    /// <summary>USB vendor id, or null if the port isn't USB (e.g. a motherboard COM1).</summary>
    public ushort? VendorId { get; init; }

    public ushort? ProductId { get; init; }

    /// <summary>PnP instance id. Stable for the same physical port and adapter.</summary>
    public string? InstanceId { get; init; }

    /// <summary>USB serial number, if the bridge reports one (CP2102 and some CH9102 do).</summary>
    public string? SerialNumber { get; init; }

    /// <summary>Known ESP32 USB-serial bridge (CH9102, CH340, CP210x, FTDI), or Unknown.</summary>
    public UsbBridgeKind Bridge { get; init; }

    /// <summary>Windows reports a driver problem (Device Manager error code), so the port may not open.</summary>
    public int? DriverErrorCode { get; init; }

    public bool IsLikelyEsp32 => Bridge != UsbBridgeKind.Unknown;

    public override string ToString() => $"{FriendlyName} [{PortName}]";
}

public enum UsbBridgeKind
{
    Unknown,
    Ch9102,
    Ch340,
    Cp210x,
    Ftdi,
    EspressifUsbJtag,
}

/// <summary>What answered on a port.</summary>
public enum ProbeOutcome
{
    /// <summary>ESPCon firmware with the companion protocol. <see cref="DeviceProbeResult.Info"/> is set.</summary>
    JoyConEsp,

    /// <summary>ESPCon firmware from before the companion protocol (text console only). Needs an update.</summary>
    LegacyJoyConEsp,

    /// <summary>A compatible ESP32 (ROM bootloader answered) with other or no firmware.</summary>
    CompatibleEsp32,

    /// <summary>An Espressif chip without Bluetooth Classic (S2/S3/C3/C6/H2...).</summary>
    IncompatibleChip,

    /// <summary>The port opened, but nothing recognisable answered.</summary>
    NoResponse,

    /// <summary>The port couldn't be opened (busy, missing, access denied).</summary>
    PortError,
}

public sealed record DeviceProbeResult
{
    public required ProbeOutcome Outcome { get; init; }
    public required SerialDeviceCandidate Device { get; init; }
    public DeviceInfo? Info { get; init; }
    public ChipInfo? Chip { get; init; }

    /// <summary>A sentence for the UI explaining the outcome.</summary>
    public required string Message { get; init; }

    public DeviceError? Error { get; init; }
}

[Flags]
public enum DeviceCapabilities : uint
{
    None = 0,
    Amiibo = 1u << 0,
    MotionInput = 1u << 1,
    Wifi = 1u << 2,
    CustomColors = 1u << 3,
    AmiiboReadBack = 1u << 4,
    FactoryReset = 1u << 5,

    /// <summary>Can disconnect from the Switch and stay off until asked to connect (SET_LINK, firmware 1.0.2).</summary>
    LinkControl = 1u << 6,

    /// <summary>Stores a licence (SET_LICENCE / GET_LICENCE) and reports its chip id in HELLO_RESP (firmware 1.0.4).</summary>
    Licence = 1u << 7,
}

/// <summary>HELLO_RESP contents.</summary>
public sealed record DeviceInfo
{
    public required byte ProtocolVersion { get; init; }

    /// <summary>"1.0.0" as reported by the firmware.</summary>
    public required string FirmwareVersion { get; init; }

    public required string BuildId { get; init; }
    public required string IdfVersion { get; init; }

    /// <summary>The board's Bluetooth address, "AA:BB:CC:DD:EE:FF". Identifies a dongle across COM-port changes.</summary>
    public required string BluetoothAddress { get; init; }

    public required ControllerType ControllerType { get; init; }
    public required DeviceCapabilities Capabilities { get; init; }
    public required int MaxPayload { get; init; }
    public required int InputTimeoutMs { get; init; }

    /// <summary>
    /// The chip's factory MAC, "AA:BB:CC:DD:EE:FF": stable for the board, unlike
    /// <see cref="BluetoothAddress"/>, which changes with the controller type. Null before firmware 1.0.4.
    /// </summary>
    public string? ChipId { get; init; }
}

public enum BluetoothState : byte
{
    Starting = 0,

    /// <summary>Discoverable, waiting for Change Grip/Order on the Switch.</summary>
    Pairing = 1,

    /// <summary>Paired before; paging the Switch, which has to be awake.</summary>
    Reconnecting = 2,

    Connected = 3,

    /// <summary>Disconnected on request: not connecting until asked to (SET_LINK) or the board restarts.</summary>
    Off = 4,
}

[Flags]
public enum DeviceStatusFlags : ushort
{
    None = 0,
    RumbleEnabled = 1 << 0,
    AmiiboLoaded = 1 << 1,
    AmiiboOnReader = 1 << 2,
    GameScanningForAmiibo = 1 << 3,
    WifiOn = 1 << 4,
    Paired = 1 << 5,
    ReconnectPaused = 1 << 6,
    CustomColors = 1 << 7,
    HostInputActive = 1 << 8,
}

/// <summary>STATUS contents.</summary>
public sealed record DeviceStatus
{
    public required BluetoothState BluetoothState { get; init; }
    public required ControllerType ControllerType { get; init; }

    /// <summary>Low nibble: LEDs on (bit0 = player 1). High nibble: flashing.</summary>
    public required byte PlayerLights { get; init; }

    /// <summary>0x3F simple, 0x30 full, 0x31 NFC/IR, 0 = not chosen yet.</summary>
    public required byte InputMode { get; init; }

    public required DeviceStatusFlags Flags { get; init; }

    /// <summary>Paired console's address "AA:BB:...", or null.</summary>
    public string? HostAddress { get; init; }

    public required TimeSpan Uptime { get; init; }
    public required uint ReportsSent { get; init; }
    public required uint ReportsFailed { get; init; }
    public required uint FreeHeap { get; init; }

    /// <summary>0..1.</summary>
    public required float Rumble { get; init; }

    public bool Has(DeviceStatusFlags f) => (Flags & f) == f;

    /// <summary>
    /// The Switch has set the controller up: it sets the player lights (lit or flashing) once it has,
    /// so a Bluetooth link with no lights means the Switch connected but hasn't talked to the board yet.
    /// </summary>
    public bool IsSetUp => BluetoothState == BluetoothState.Connected && PlayerLights != 0;

    /// <summary>Player number 1-4 from the lit LEDs, or null while flashing or unassigned.</summary>
    public int? PlayerNumber => (PlayerLights & 0x0F) switch
    {
        0x1 => 1,
        0x3 => 2,
        0x7 => 3,
        0xF => 4,
        0x9 => 5,
        0x5 => 6,
        0xD => 7,
        0x6 => 8,
        _ => null,
    };
}

/// <summary>Custom controller colours (0x00RRGGBB). The Switch shows them in its Controllers menu.</summary>
public sealed record ControllerColors(bool Custom, uint Body, uint Buttons, uint LeftGrip, uint RightGrip)
{
    public static ControllerColors Default { get; } = new(false, 0x323232, 0xFFFFFF, 0x323232, 0x323232);
}

public enum DeviceLogLevel : byte
{
    Error = 1,
    Warning = 2,
    Info = 3,
    Debug = 4,
    Verbose = 5,

    /// <summary>Plain text that wasn't inside a frame (boot ROM output, raw prints).</summary>
    Raw = 0,
}

public sealed record DeviceLogEntry(DateTimeOffset Timestamp, DeviceLogLevel Level, string Text);

/// <summary>Why a device operation failed. The UI maps each reason to help text.</summary>
public enum DeviceErrorKind
{
    Unknown,
    PortNotFound,
    PortBusy,
    AccessDenied,
    DriverProblem,
    Timeout,
    Disconnected,

    /// <summary>The firmware speaks a protocol version this app doesn't support.</summary>
    ProtocolMismatch,

    /// <summary>The device answered with a non-OK ACK.</summary>
    Rejected,

    /// <summary>The ROM bootloader didn't answer (auto-reset didn't work: hold BOOT).</summary>
    BootloaderNoSync,

    WrongChip,
    FlashWriteFailed,
    VerifyFailed,
}

public sealed record DeviceError(DeviceErrorKind Kind, string Message);

/// <summary>Thrown by device and flasher operations.</summary>
public class DeviceException : Exception
{
    public DeviceException(DeviceErrorKind kind, string message, Exception? inner = null)
        : base(message, inner) => Kind = kind;

    public DeviceErrorKind Kind { get; }

    /// <summary>For ACK failures: the firmware's status code (docs/PROTOCOL.md).</summary>
    public byte? AckStatus { get; init; }

    public DeviceError ToError() => new(Kind, Message);
}
