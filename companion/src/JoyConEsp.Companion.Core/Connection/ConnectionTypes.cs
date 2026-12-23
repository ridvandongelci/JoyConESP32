using JoyConEsp.Companion.Core.Protocol;
using JoyConEsp.Companion.Device;

namespace JoyConEsp.Companion.Core.Connection;

/// <summary>Why a <see cref="DongleConnection"/> closed.</summary>
public enum ConnectionCloseReason
{
    /// <summary>The app closed it (<see cref="DongleConnection.DisposeAsync"/>).</summary>
    Disposed,

    /// <summary>A command that reboots the board succeeded (SET_TYPE, REBOOT, FACTORY_RESET). Reconnect after about 1.5 s.</summary>
    Rebooting,

    /// <summary>The board restarted on its own (boot messages arrived): a reset or a crash.</summary>
    BoardRestarted,

    /// <summary>The port closed or failed: usually the cable was unplugged.</summary>
    PortLost,

    /// <summary>No frame arrived for 3 seconds.</summary>
    Timeout,

    /// <summary>The HELLO handshake failed (only seen internally).</summary>
    HandshakeFailed,

    /// <summary>An unexpected internal error.</summary>
    Error,
}

/// <summary>Tuning knobs for <see cref="DongleConnection"/>. The defaults follow docs/PROTOCOL.md.</summary>
public sealed record DongleConnectionOptions
{
    /// <summary>Default options.</summary>
    public static DongleConnectionOptions Default { get; } = new();

    /// <summary>How long to keep sending HELLO before giving up. Default 3 s.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Per-attempt response timeout. Default 300 ms.</summary>
    public TimeSpan ResponseTimeout { get; init; } = ProtocolConstants.ResponseTimeout;

    /// <summary>Per-attempt response timeout for AMIIBO_LOAD. Default 1500 ms.</summary>
    public TimeSpan AmiiboLoadTimeout { get; init; } = ProtocolConstants.AmiiboLoadTimeout;

    /// <summary>Attempts per command. Default 3.</summary>
    public int Attempts { get; init; } = ProtocolConstants.Attempts;

    /// <summary>Send PING when nothing else was sent for this long. Default 500 ms (the board needs one every 1000 ms).</summary>
    public TimeSpan KeepaliveInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Close the connection when nothing arrived for this long. Default 3 s.</summary>
    public TimeSpan ReceiveTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Minimum gap between SET_INPUT frames. Default 8 ms (125 per second).</summary>
    public TimeSpan MinInputInterval { get; init; } = TimeSpan.FromMilliseconds(8);

    /// <summary>Repeat the held input this often. Default 100 ms.</summary>
    public TimeSpan InputRepeatInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Buffered bytes without a closing 0x00 become text after this quiet period. Default 100 ms.</summary>
    public TimeSpan TextFlushDelay { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Clock for timers (tests can substitute one).</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>
/// The firmware speaks a different protocol version. <see cref="Info"/> holds whatever
/// could be read from its HELLO_RESP (the firmware version, for an "update" message).
/// </summary>
public sealed class ProtocolMismatchException : DeviceException
{
    /// <summary>Creates the exception.</summary>
    public ProtocolMismatchException(byte deviceProtocolVersion, DeviceInfo? info, string message)
        : base(DeviceErrorKind.ProtocolMismatch, message)
    {
        DeviceProtocolVersion = deviceProtocolVersion;
        Info = info;
    }

    /// <summary>The firmware's protocol version.</summary>
    public byte DeviceProtocolVersion { get; }

    /// <summary>HELLO_RESP contents, or null if they couldn't be parsed.</summary>
    public DeviceInfo? Info { get; }

    /// <summary>True when the firmware is newer than the app (update the app), false when older (update the firmware).</summary>
    public bool FirmwareIsNewer => DeviceProtocolVersion > DongleConnection.SupportedProtocolVersion;
}
