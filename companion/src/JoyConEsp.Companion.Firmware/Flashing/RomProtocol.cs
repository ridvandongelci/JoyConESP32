using System.Buffers.Binary;

namespace JoyConEsp.Companion.Firmware.Flashing;

/// <summary>Command opcodes of the Espressif serial bootloader protocol.</summary>
public enum RomCommand : byte
{
    /// <summary>FLASH_BEGIN (uncompressed).</summary>
    FlashBegin = 0x02,

    /// <summary>FLASH_DATA (uncompressed).</summary>
    FlashData = 0x03,

    /// <summary>FLASH_END (uncompressed).</summary>
    FlashEnd = 0x04,

    /// <summary>MEM_BEGIN (RAM download).</summary>
    MemBegin = 0x05,

    /// <summary>MEM_END (RAM download).</summary>
    MemEnd = 0x06,

    /// <summary>MEM_DATA (RAM download).</summary>
    MemData = 0x07,

    /// <summary>SYNC: <c>07 07 12 20</c> followed by 32 × <c>0x55</c>.</summary>
    Sync = 0x08,

    /// <summary>WRITE_REG: address, value, mask, delay (µs).</summary>
    WriteReg = 0x09,

    /// <summary>READ_REG: address; the value comes back in the header's value field.</summary>
    ReadReg = 0x0A,

    /// <summary>SPI_SET_PARAMS: id, total size, block, sector, page size, status mask.</summary>
    SpiSetParams = 0x0B,

    /// <summary>SPI_ATTACH: pin configuration (0 = default SPI flash pins).</summary>
    SpiAttach = 0x0D,

    /// <summary>CHANGE_BAUDRATE: new baud, old baud (0 for the ROM loader).</summary>
    ChangeBaudRate = 0x0F,

    /// <summary>FLASH_DEFL_BEGIN: uncompressed (erase) size, packet count, packet size, offset.</summary>
    FlashDeflBegin = 0x10,

    /// <summary>FLASH_DEFL_DATA: one packet of the zlib stream.</summary>
    FlashDeflData = 0x11,

    /// <summary>FLASH_DEFL_END: 0 = reboot, 1 = stay in the loader.</summary>
    FlashDeflEnd = 0x12,

    /// <summary>SPI_FLASH_MD5: address, size, 0, 0. The ROM replies with 32 hex characters.</summary>
    SpiFlashMd5 = 0x13,

    /// <summary>GET_SECURITY_INFO (ESP32-S2 and newer; the original ESP32 rejects it).</summary>
    GetSecurityInfo = 0x14,
}

/// <summary>A decoded response packet: <c>01 cmd size:u16 value:u32 data</c>.</summary>
/// <param name="Command">The command this response answers.</param>
/// <param name="Value">The 32-bit value field (READ_REG result).</param>
/// <param name="Data">Payload including the trailing status bytes.</param>
public sealed record RomResponse(RomCommand Command, uint Value, byte[] Data);

/// <summary>Packet encoding and decoding for the ROM loader.</summary>
public static class RomProtocol
{
    /// <summary>Seed of the data checksum.</summary>
    public const byte ChecksumSeed = 0xEF;

    /// <summary>Block size the ROM loader uses for FLASH_DATA / FLASH_DEFL_DATA.</summary>
    public const int FlashWriteSize = 0x400;

    /// <summary>Error code the ROM uses for an unknown or malformed command.</summary>
    public const byte InvalidMessageError = 0x05;

    /// <summary>The SYNC payload.</summary>
    public static ReadOnlySpan<byte> SyncPayload =>
    [
        0x07, 0x07, 0x12, 0x20,
        0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55,
        0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55,
    ];

    /// <summary>0xEF XOR every byte of <paramref name="data"/> (FLASH_DATA / DEFL_DATA / MEM_DATA payloads).</summary>
    public static uint Checksum(ReadOnlySpan<byte> data)
    {
        byte state = ChecksumSeed;
        foreach (var b in data)
        {
            state ^= b;
        }

        return state;
    }

    /// <summary>Builds an (unframed) request: <c>00 cmd size:u16 checksum:u32 data</c>.</summary>
    public static byte[] BuildRequest(RomCommand command, ReadOnlySpan<byte> data, uint checksum = 0)
    {
        if (data.Length > ushort.MaxValue)
        {
            throw new ArgumentException("Payload too large for one packet.", nameof(data));
        }

        var packet = new byte[8 + data.Length];
        packet[0] = 0x00;
        packet[1] = (byte)command;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), (ushort)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), checksum);
        data.CopyTo(packet.AsSpan(8));
        return packet;
    }

    /// <summary>
    /// Parses a response packet. Returns null for anything that isn't a response
    /// (direction byte not 1, too short, or a size field that doesn't match).
    /// </summary>
    public static RomResponse? ParseResponse(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 8 || packet[0] != 0x01)
        {
            return null;
        }

        var size = BinaryPrimitives.ReadUInt16LittleEndian(packet[2..]);
        var data = packet[8..];
        if (data.Length < size)
        {
            return null;
        }

        return new RomResponse((RomCommand)packet[1], BinaryPrimitives.ReadUInt32LittleEndian(packet[4..]), data[..size].ToArray());
    }

    /// <summary>
    /// Splits a response's payload into the command result and the status bytes
    /// (<paramref name="statusLength"/> long; the ESP32 ROM uses 4, ESP8266 and stub loaders 2).
    /// Returns false when there are fewer bytes than a status.
    /// </summary>
    public static bool TrySplitStatus(byte[] data, int statusLength, out byte status, out byte error, out byte[] payload)
    {
        status = 0;
        error = 0;
        payload = [];
        if (data.Length < 2)
        {
            return false;
        }

        // Tolerate 2-byte status (ESP8266 ROM / stubs) before the chip is known.
        var len = data.Length >= statusLength ? statusLength : 2;
        status = data[^len];
        error = data[data.Length - len + 1];
        payload = data[..^len];
        return true;
    }

    /// <summary>A user-facing explanation of a ROM/stub error code.</summary>
    public static string DescribeError(byte code) => code switch
    {
        0x05 => "the bootloader didn't understand the request (invalid message)",
        0x06 => "the bootloader failed to act on the request",
        0x07 => "a packet was corrupted on the way (checksum error)",
        0x08 => "writing to the flash chip failed",
        0x09 => "reading from the flash chip failed",
        0x0A => "a flash read had the wrong length",
        0x0B => "the compressed data was corrupted (inflate error)",
        0xC0 => "bad data length",
        0xC1 => "a packet was corrupted on the way (checksum error)",
        0xC2 => "bad block size",
        0xC3 => "invalid command",
        0xC4 => "an SPI flash operation failed",
        0xC5 => "unlocking the SPI flash failed",
        0xC6 => "the loader isn't in flash mode",
        0xC7 => "the compressed data was corrupted (inflate error)",
        0xC8 => "not enough data was received",
        0xC9 => "too much data was received",
        0xFF => "the command isn't supported",
        _ => $"error code 0x{code:X2}",
    };

    /// <summary>Packs little-endian 32-bit words into a payload.</summary>
    public static byte[] Words(params uint[] words)
    {
        var b = new byte[words.Length * 4];
        for (var i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(i * 4), words[i]);
        }

        return b;
    }
}
