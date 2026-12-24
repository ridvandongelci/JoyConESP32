using System.Globalization;
using System.Text;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Core.Protocol;

/// <summary>An ACK payload.</summary>
/// <param name="Command">The message type being answered.</param>
/// <param name="Status">The result.</param>
public readonly record struct AckMessage(MessageType Command, AckStatus Status);

/// <summary>The HELLO payload.</summary>
/// <param name="ProtocolVersion">Protocol version the host speaks.</param>
/// <param name="HostCapabilities">Reserved, 0.</param>
public readonly record struct HelloMessage(byte ProtocolVersion, uint HostCapabilities);

/// <summary>A LOG payload.</summary>
/// <param name="Level">Log level.</param>
/// <param name="Text">The whole formatted line, e.g. "I (1234) bt_hid: connected".</param>
public readonly record struct LogMessage(DeviceLogLevel Level, string Text);

/// <summary>
/// Encoders and decoders for every payload in docs/PROTOCOL.md. Decoders throw
/// <see cref="ProtocolException"/> when a payload is too short and ignore extra trailing bytes
/// where the spec allows later versions to add fields.
/// </summary>
public static class Payloads
{
    /// <summary>Size of the STATUS fields this version understands.</summary>
    public const int StatusFieldsLength = 29;

    /// <summary>Size of STATUS as sent by protocol version 1 (fields plus 5 reserved bytes).</summary>
    public const int StatusLength = 34;

    /// <summary>Size of the SET_COLORS / COLORS payload.</summary>
    public const int ColorsLength = 17;

    /// <summary>Longest LOG text in bytes.</summary>
    public const int MaxLogTextBytes = 256;

    // ---- HELLO / HELLO_RESP --------------------------------------------------------------

    /// <summary>HELLO: proto:u8, host_caps:u32.</summary>
    public static byte[] EncodeHello(byte protocolVersion = ProtocolConstants.ProtocolVersion, uint hostCapabilities = 0) =>
        new WireWriter(5).U8(protocolVersion).U32(hostCapabilities).ToArray();

    /// <summary>Decodes HELLO.</summary>
    public static HelloMessage DecodeHello(ReadOnlySpan<byte> payload)
    {
        var r = new WireReader(payload, "HELLO");
        return new HelloMessage(r.U8(), r.U32());
    }

    /// <summary>Encodes HELLO_RESP from <paramref name="info"/>.</summary>
    public static byte[] EncodeHelloResponse(DeviceInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        var w = new WireWriter(54)
            .U8(info.ProtocolVersion)
            .Str8(info.FirmwareVersion)
            .Str8(info.BuildId)
            .Str8(info.IdfVersion)
            .Bytes(ParseAddress(info.BluetoothAddress))
            .U8((byte)info.ControllerType)
            .U32((uint)info.Capabilities)
            .U16((ushort)Math.Clamp(info.MaxPayload, 0, ushort.MaxValue))
            .U16((ushort)Math.Clamp(info.InputTimeoutMs, 0, ushort.MaxValue));
        if (info.ChipId is { Length: > 0 } chip)
        {
            w.Bytes(ParseAddress(chip));
        }

        return w.ToArray();
    }

    /// <summary>Reads only the first byte of HELLO_RESP (proto), which every version keeps.</summary>
    public static byte PeekProtocolVersion(ReadOnlySpan<byte> payload) =>
        payload.Length > 0 ? payload[0] : throw new ProtocolException("HELLO_RESP payload is empty.");

    /// <summary>Decodes HELLO_RESP. Extra trailing bytes are ignored.</summary>
    public static DeviceInfo DecodeHelloResponse(ReadOnlySpan<byte> payload)
    {
        var r = new WireReader(payload, "HELLO_RESP");
        byte proto = r.U8();
        string fw = r.Str8();
        string build = r.Str8();
        string idf = r.Str8();
        string addr = FormatAddress(r.Bytes(6));
        byte type = r.U8();
        uint caps = r.U32();
        ushort maxPayload = r.U16();
        ushort inputTimeout = r.U16();
        string? chipId = null;
        if (r.Remaining >= 6)
        {
            // Firmware 1.0.4+: the factory MAC. All zeros means the firmware couldn't read it.
            ReadOnlySpan<byte> chip = r.Bytes(6);
            if (chip.IndexOfAnyExcept((byte)0) >= 0)
            {
                chipId = FormatAddress(chip);
            }
        }

        return new DeviceInfo
        {
            ProtocolVersion = proto,
            FirmwareVersion = fw,
            BuildId = build,
            IdfVersion = idf,
            BluetoothAddress = addr,
            ControllerType = (ControllerType)type,
            Capabilities = (DeviceCapabilities)caps,
            MaxPayload = maxPayload,
            InputTimeoutMs = inputTimeout,
            ChipId = chipId,
        };
    }

    // ---- STATUS -------------------------------------------------------------------------

    /// <summary>Encodes STATUS in the 34-byte version 1 layout (5 reserved zero bytes at the end).</summary>
    public static byte[] EncodeStatus(DeviceStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        byte[] host = status.HostAddress is { Length: > 0 } h ? ParseAddress(h) : new byte[6];
        return new WireWriter(StatusLength)
            .U8((byte)status.BluetoothState)
            .U8((byte)status.ControllerType)
            .U8(status.PlayerLights)
            .U8(status.InputMode)
            .U16((ushort)status.Flags)
            .Bytes(host)
            .U32((uint)Math.Clamp(status.Uptime.TotalMilliseconds, 0, uint.MaxValue))
            .U32(status.ReportsSent)
            .U32(status.ReportsFailed)
            .U32(status.FreeHeap)
            .U8(RumbleToWire(status.Rumble))
            .Bytes(stackalloc byte[StatusLength - StatusFieldsLength])
            .ToArray();
    }

    /// <summary>Decodes STATUS. Needs at least 29 bytes; anything after them is ignored.</summary>
    public static DeviceStatus DecodeStatus(ReadOnlySpan<byte> payload)
    {
        var r = new WireReader(payload, "STATUS");
        var bt = (BluetoothState)r.U8();
        var type = (ControllerType)r.U8();
        byte lights = r.U8();
        byte mode = r.U8();
        var flags = (DeviceStatusFlags)r.U16();
        ReadOnlySpan<byte> host = r.Bytes(6);
        uint uptime = r.U32();
        uint sent = r.U32();
        uint failed = r.U32();
        uint heap = r.U32();
        byte rumble = r.U8();
        return new DeviceStatus
        {
            BluetoothState = bt,
            ControllerType = type,
            PlayerLights = lights,
            InputMode = mode,
            Flags = flags,
            HostAddress = host.ContainsAnyExcept((byte)0) ? FormatAddress(host) : null,
            Uptime = TimeSpan.FromMilliseconds(uptime),
            ReportsSent = sent,
            ReportsFailed = failed,
            FreeHeap = heap,
            Rumble = rumble / 255f,
        };
    }

    // ---- SET_INPUT ----------------------------------------------------------------------

    /// <summary>Offset of the flags byte in SET_INPUT.</summary>
    /// <remarks>
    /// The field list in docs/PROTOCOL.md adds up to 13 bytes, but the stated length (17) and
    /// the firmware (main/companion.c: flags at p[16]) have 4 reserved bytes after the sticks.
    /// They are sent as zero.
    /// </remarks>
    public const int InputFlagsOffset = 16;

    /// <summary>Encodes SET_INPUT (17, 23 or 29 bytes; gyro before accel).</summary>
    public static byte[] EncodeInput(in InputReport report)
    {
        byte flags = (byte)((report.Gyro is null ? 0 : 1) | (report.Accel is null ? 0 : 2));
        var w = new WireWriter(29)
            .U32(report.Buttons & ProtocolConstants.ValidButtonMask)
            .S16(report.LeftX).S16(report.LeftY)
            .S16(report.RightX).S16(report.RightY)
            .U32(0) // reserved, see InputFlagsOffset
            .U8(flags);
        if (report.Gyro is { } g)
        {
            w.S16(g.X).S16(g.Y).S16(g.Z);
        }

        if (report.Accel is { } a)
        {
            w.S16(a.X).S16(a.Y).S16(a.Z);
        }

        return w.ToArray();
    }

    /// <summary>
    /// Decodes SET_INPUT. Like the firmware, the length must be exactly 17 + 6 per flag bit;
    /// returns false otherwise.
    /// </summary>
    public static bool TryDecodeInput(ReadOnlySpan<byte> payload, out InputReport report)
    {
        report = default;
        if (payload.Length < InputReport.BaseLength)
        {
            return false;
        }

        byte flags = payload[InputFlagsOffset];
        int expected = InputReport.BaseLength + ((flags & 1) != 0 ? 6 : 0) + ((flags & 2) != 0 ? 6 : 0);
        if (payload.Length != expected)
        {
            return false;
        }

        var r = new WireReader(payload, "SET_INPUT");
        uint buttons = r.U32();
        short lx = r.S16(), ly = r.S16(), rx = r.S16(), ry = r.S16();
        r.U32(); // reserved
        r.U8(); // flags
        RawMotion? gyro = (flags & 1) != 0 ? new RawMotion(r.S16(), r.S16(), r.S16()) : null;
        RawMotion? accel = (flags & 2) != 0 ? new RawMotion(r.S16(), r.S16(), r.S16()) : null;
        report = new InputReport(buttons, lx, ly, rx, ry, gyro, accel);
        return true;
    }

    // ---- Amiibo -------------------------------------------------------------------------

    /// <summary>AMIIBO_LOAD: flags:u8 (bit0 = place on the reader), data.</summary>
    public static byte[] EncodeAmiiboLoad(ReadOnlySpan<byte> data, bool placeOnReader) =>
        new WireWriter(data.Length + 1).U8(placeOnReader ? (byte)1 : (byte)0).Bytes(data).ToArray();

    /// <summary>Decodes AMIIBO_LOAD.</summary>
    public static (bool PlaceOnReader, byte[] Data) DecodeAmiiboLoad(ReadOnlySpan<byte> payload)
    {
        var r = new WireReader(payload, "AMIIBO_LOAD");
        bool place = (r.U8() & 1) != 0;
        return (place, r.Rest().ToArray());
    }

    /// <summary>AMIIBO_DATA / AMIIBO_WRITTEN: the image as is. Needs at least 532 bytes.</summary>
    public static byte[] DecodeAmiiboImage(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < ProtocolConstants.AmiiboMinSize)
        {
            throw new ProtocolException($"Amiibo image is too short ({payload.Length} bytes).");
        }

        return payload.ToArray();
    }

    // ---- Small commands -----------------------------------------------------------------

    /// <summary>A one-byte boolean payload (AMIIBO_PRESENT, SET_WIFI).</summary>
    public static byte[] EncodeBool(bool value) => [value ? (byte)1 : (byte)0];

    /// <summary>Decodes a one-byte boolean payload.</summary>
    public static bool DecodeBool(ReadOnlySpan<byte> payload, string what = "payload") => new WireReader(payload, what).U8() != 0;

    /// <summary>SET_TYPE: type:u8.</summary>
    public static byte[] EncodeSetType(ControllerType type) => [(byte)type];

    /// <summary>Decodes SET_TYPE.</summary>
    public static ControllerType DecodeSetType(ReadOnlySpan<byte> payload) => (ControllerType)new WireReader(payload, "SET_TYPE").U8();

    /// <summary>SET_COLORS / COLORS: flags:u8, body, buttons, left_grip, right_grip (u32 0x00RRGGBB).</summary>
    public static byte[] EncodeColors(ControllerColors colors)
    {
        ArgumentNullException.ThrowIfNull(colors);
        return new WireWriter(ColorsLength)
            .U8(colors.Custom ? (byte)1 : (byte)0)
            .U32(colors.Body & 0xFFFFFF)
            .U32(colors.Buttons & 0xFFFFFF)
            .U32(colors.LeftGrip & 0xFFFFFF)
            .U32(colors.RightGrip & 0xFFFFFF)
            .ToArray();
    }

    /// <summary>Decodes SET_COLORS / COLORS.</summary>
    public static ControllerColors DecodeColors(ReadOnlySpan<byte> payload)
    {
        var r = new WireReader(payload, "COLORS");
        bool custom = (r.U8() & 1) != 0;
        return new ControllerColors(custom, r.U32() & 0xFFFFFF, r.U32() & 0xFFFFFF, r.U32() & 0xFFFFFF, r.U32() & 0xFFFFFF);
    }

    /// <summary>ACK: cmd:u8, status:u8.</summary>
    public static byte[] EncodeAck(MessageType command, AckStatus status) => [(byte)command, (byte)status];

    /// <summary>Decodes ACK.</summary>
    public static AckMessage DecodeAck(ReadOnlySpan<byte> payload)
    {
        var r = new WireReader(payload, "ACK");
        return new AckMessage((MessageType)r.U8(), (AckStatus)r.U8());
    }

    /// <summary>LOG: level:u8, text (UTF-8, at most 256 bytes).</summary>
    public static byte[] EncodeLog(DeviceLogLevel level, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text ?? "");
        int n = Math.Min(bytes.Length, MaxLogTextBytes);
        return new WireWriter(n + 1).U8((byte)level).Bytes(bytes.AsSpan(0, n)).ToArray();
    }

    /// <summary>Decodes LOG. Unknown levels map to <see cref="DeviceLogLevel.Info"/>.</summary>
    public static LogMessage DecodeLog(ReadOnlySpan<byte> payload)
    {
        var r = new WireReader(payload, "LOG");
        byte level = r.U8();
        string text = TextSanitizer.Clean(r.Rest()) ?? "";
        var l = level is >= 1 and <= 5 ? (DeviceLogLevel)level : DeviceLogLevel.Info;
        return new LogMessage(l, text);
    }

    /// <summary>RUMBLE: amplitude:u8.</summary>
    public static byte[] EncodeRumble(byte amplitude) => [amplitude];

    /// <summary>Decodes RUMBLE to 0..1.</summary>
    public static float DecodeRumble(ReadOnlySpan<byte> payload) => new WireReader(payload, "RUMBLE").U8() / 255f;

    /// <summary>PONG: uptime_ms:u32.</summary>
    public static byte[] EncodePong(uint uptimeMs) => new WireWriter(4).U32(uptimeMs).ToArray();

    /// <summary>Decodes PONG.</summary>
    public static uint DecodePong(ReadOnlySpan<byte> payload) => new WireReader(payload, "PONG").U32();

    // ---- Helpers ------------------------------------------------------------------------

    /// <summary>Rumble 0..1 → 0..255.</summary>
    public static byte RumbleToWire(float amplitude) =>
        float.IsNaN(amplitude) ? (byte)0 : (byte)Math.Clamp(MathF.Round(amplitude * 255f), 0f, 255f);

    /// <summary>6 bytes, most significant first → "AA:BB:CC:DD:EE:FF".</summary>
    public static string FormatAddress(ReadOnlySpan<byte> address)
    {
        if (address.Length != 6)
        {
            throw new ArgumentException("A Bluetooth address has 6 bytes.", nameof(address));
        }

        return string.Create(17, address.ToArray(), static (span, a) =>
        {
            for (int i = 0; i < 6; i++)
            {
                a[i].TryFormat(span[(i * 3)..], out _, "X2", CultureInfo.InvariantCulture);
                if (i < 5)
                {
                    span[(i * 3) + 2] = ':';
                }
            }
        });
    }

    /// <summary>"AA:BB:CC:DD:EE:FF" (or with '-' or no separators) → 6 bytes.</summary>
    public static byte[] ParseAddress(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        string hex = address.Replace(":", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        if (hex.Length != 12)
        {
            throw new FormatException($"'{address}' isn't a Bluetooth address.");
        }

        return Convert.FromHexString(hex);
    }

    /// <summary>Compares two Bluetooth addresses ignoring case and separators.</summary>
    public static bool AddressEquals(string? a, string? b)
    {
        if (a is null || b is null)
        {
            return false;
        }

        static string Norm(string s) => s.Replace(":", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();
        return Norm(a) == Norm(b);
    }
}
