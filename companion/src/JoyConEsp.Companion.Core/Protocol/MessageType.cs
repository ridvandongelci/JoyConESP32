namespace JoyConEsp.Companion.Core.Protocol;

/// <summary>Frame types (docs/PROTOCOL.md). 0x01..0x7F go host → device, 0x80..0xFF device → host.</summary>
public enum MessageType : byte
{
    /// <summary>Starts companion mode. Payload: proto:u8, host_caps:u32. Answer: HELLO_RESP.</summary>
    Hello = 0x01,

    /// <summary>Keepalive. Answer: PONG.</summary>
    Ping = 0x02,

    /// <summary>Asks for a STATUS right away.</summary>
    GetStatus = 0x03,

    /// <summary>Leaves companion mode after an ACK.</summary>
    Bye = 0x04,

    /// <summary>Host controller input. No answer.</summary>
    SetInput = 0x10,

    /// <summary>Releases host input. Answer: ACK.</summary>
    ClearInput = 0x11,

    /// <summary>Loads (and stores) an amiibo image. Answer: ACK.</summary>
    AmiiboLoad = 0x20,

    /// <summary>Places the loaded amiibo on the reader or lifts it off. Answer: ACK.</summary>
    AmiiboPresent = 0x21,

    /// <summary>Removes the amiibo and erases it from flash. Answer: ACK.</summary>
    AmiiboClear = 0x22,

    /// <summary>Reads back the current image. Answer: AMIIBO_DATA or ACK NOT_FOUND.</summary>
    AmiiboRead = 0x23,

    /// <summary>Forgets the console and enters pairing mode. Answer: ACK.</summary>
    Pair = 0x30,

    /// <summary>Changes the controller type and reboots. Answer: ACK.</summary>
    SetType = 0x31,

    /// <summary>Reboots. Answer: ACK.</summary>
    Reboot = 0x32,

    /// <summary>Erases all settings and reboots. Answer: ACK.</summary>
    FactoryReset = 0x33,

    /// <summary>Turns the Wi-Fi setup page on or off. Answer: ACK.</summary>
    SetWifi = 0x34,

    /// <summary>Sets custom controller colours. Answer: ACK.</summary>
    SetColors = 0x35,

    /// <summary>Reads the colours. Answer: COLORS.</summary>
    GetColors = 0x36,

    /// <summary>Drops the Switch link and stays off (0), or connects again (1). Answer: ACK.</summary>
    SetLink = 0x37,

    /// <summary>Stores the app's licence blob on the board (0..1024 bytes; empty erases it). Answer: ACK. Firmware 1.0.4.</summary>
    SetLicence = 0x38,

    /// <summary>Reads the stored licence blob. Answer: LICENCE. Firmware 1.0.4.</summary>
    GetLicence = 0x39,

    /// <summary>Generic answer: cmd:u8, status:u8.</summary>
    Ack = 0x80,

    /// <summary>Answer to HELLO with the firmware details.</summary>
    HelloResp = 0x81,

    /// <summary>Answer to PING: uptime_ms:u32.</summary>
    Pong = 0x82,

    /// <summary>Periodic device status.</summary>
    Status = 0x90,

    /// <summary>Rumble amplitude changed: amplitude:u8.</summary>
    Rumble = 0x91,

    /// <summary>The console wrote to the amiibo on the reader: data:u8[540].</summary>
    AmiiboWritten = 0x92,

    /// <summary>A firmware log line: level:u8, text.</summary>
    Log = 0x9F,

    /// <summary>Answer to AMIIBO_READ: data:u8[540].</summary>
    AmiiboData = 0xA3,

    /// <summary>Answer to GET_COLORS.</summary>
    Colors = 0xB6,

    /// <summary>Answer to GET_LICENCE: the stored blob (empty when none).</summary>
    Licence = 0xB9,
}

/// <summary>ACK status codes (docs/PROTOCOL.md, "ACK status codes").</summary>
public enum AckStatus : byte
{
    /// <summary>Done.</summary>
    Ok = 0,

    /// <summary>The payload size is wrong for this command.</summary>
    BadLength = 1,

    /// <summary>A value is out of range or invalid.</summary>
    BadArgument = 2,

    /// <summary>Try again later.</summary>
    Busy = 3,

    /// <summary>Nothing to act on.</summary>
    NotFound = 4,

    /// <summary>Unknown command, or a feature that isn't built in.</summary>
    Unsupported = 5,

    /// <summary>Flash or NVS error.</summary>
    Internal = 6,

    /// <summary>Not possible right now.</summary>
    BadState = 7,
}

/// <summary>Protocol-wide constants.</summary>
public static class ProtocolConstants
{
    /// <summary>The companion protocol version this app speaks.</summary>
    public const byte ProtocolVersion = 1;

    /// <summary>Largest payload in a frame.</summary>
    public const int MaxPayload = 1200;

    /// <summary>type + seq + crc.</summary>
    public const int FrameOverhead = 4;

    /// <summary>Largest decoded frame body (payload plus 4).</summary>
    public const int MaxBody = MaxPayload + FrameOverhead;

    /// <summary>Largest COBS-encoded body (without delimiters).</summary>
    public static readonly int MaxEncodedBody = Cobs.MaxEncodedLength(MaxBody);

    /// <summary>The frame delimiter.</summary>
    public const byte Delimiter = 0x00;

    /// <summary>Size of an amiibo image in AMIIBO_DATA / AMIIBO_WRITTEN.</summary>
    public const int AmiiboImageSize = 540;

    /// <summary>Smallest amiibo image AMIIBO_LOAD accepts.</summary>
    public const int AmiiboMinSize = 532;

    /// <summary>Largest amiibo image AMIIBO_LOAD accepts.</summary>
    public const int AmiiboMaxSize = 572;

    /// <summary>Largest licence blob SET_LICENCE accepts (firmware 1.0.4).</summary>
    public const int LicenceMaxSize = 1024;

    /// <summary>Button bits that are defined; the others are reserved and sent as 0.</summary>
    public const uint ValidButtonMask = 0x00FF3FFF;

    /// <summary>Default response timeout per attempt.</summary>
    public static readonly TimeSpan ResponseTimeout = TimeSpan.FromMilliseconds(300);

    /// <summary>Response timeout for AMIIBO_LOAD, which writes flash.</summary>
    public static readonly TimeSpan AmiiboLoadTimeout = TimeSpan.FromMilliseconds(1500);

    /// <summary>Attempts per command.</summary>
    public const int Attempts = 3;

    /// <summary>The HELLO resend interval.</summary>
    public static readonly TimeSpan HelloInterval = TimeSpan.FromMilliseconds(500);
}
