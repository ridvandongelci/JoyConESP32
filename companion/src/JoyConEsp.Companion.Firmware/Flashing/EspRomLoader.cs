using System.Buffers.Binary;
using System.Diagnostics;
using JoyConEsp.Companion.Device;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.Firmware.Flashing;

/// <summary>The ROM answered with a non-zero status.</summary>
internal sealed class RomStatusException : DeviceException
{
    public RomStatusException(RomCommand command, byte errorCode, DeviceErrorKind kind, string message)
        : base(kind, message)
    {
        Command = command;
        ErrorCode = errorCode;
    }

    public RomCommand Command { get; }

    public byte ErrorCode { get; }
}

/// <summary>The loader doesn't implement a command.</summary>
internal sealed class RomUnsupportedCommandException : DeviceException
{
    public RomUnsupportedCommandException(RomCommand command)
        : base(DeviceErrorKind.Rejected, $"The bootloader doesn't support command 0x{(byte)command:X2}.") => Command = command;

    public RomCommand Command { get; }
}

/// <summary>No (matching) response before the timeout.</summary>
internal sealed class RomTimeoutException : DeviceException
{
    public RomTimeoutException(string what)
        : base(DeviceErrorKind.Timeout, $"The board stopped responding while trying to {what}. Unplug it, plug it back in, and try again.")
    {
    }
}

/// <summary>
/// One conversation with the ROM serial bootloader over an open <see cref="IRomTransport"/>:
/// packet I/O and the individual commands. Not thread-safe.
/// </summary>
internal sealed class EspRomLoader
{
    private static readonly TimeSpan ReadSlice = TimeSpan.FromMilliseconds(50);

    private readonly IRomTransport _transport;
    private readonly ILogger _logger;
    private readonly double _timeScale;
    private readonly SlipDecoder _decoder = new();
    private readonly Queue<byte[]> _packets = new();
    private readonly byte[] _readBuffer = new byte[4096];

    public EspRomLoader(IRomTransport transport, ILogger logger, double timeScale = 1.0)
    {
        _transport = transport;
        _logger = logger;
        _timeScale = timeScale;
    }

    /// <summary>Status bytes at the end of each response: 4 for the ESP32 ROM.</summary>
    public int StatusLength { get; set; } = 4;

    public IRomTransport Transport => _transport;

    public TimeSpan Scale(TimeSpan t) => TimeSpan.FromTicks((long)(t.Ticks * _timeScale));

    public void FlushInput()
    {
        _transport.DiscardInput();
        _decoder.Reset();
        _packets.Clear();
    }

    public void SendPacket(RomCommand command, ReadOnlySpan<byte> data, uint checksum)
    {
        var frame = Slip.Encode(RomProtocol.BuildRequest(command, data, checksum));
        if (command is RomCommand.FlashDeflData or RomCommand.FlashData)
        {
            _logger.LogTrace("ROM <- {Command} ({Length} bytes)", command, data.Length);
        }
        else
        {
            _logger.LogDebug("ROM <- {Command} {Data}", command, Convert.ToHexString(data.Length > 32 ? data[..32] : data));
        }

        _transport.Write(frame);
    }

    /// <summary>Next SLIP packet, or null after <paramref name="timeout"/>.</summary>
    public byte[]? ReadPacket(TimeSpan timeout, CancellationToken ct)
    {
        if (_packets.Count > 0)
        {
            return _packets.Dequeue();
        }

        var sw = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = timeout - sw.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                return null;
            }

            var n = _transport.Read(_readBuffer, remaining < ReadSlice ? remaining : ReadSlice);
            for (var i = 0; i < n; i++)
            {
                var p = _decoder.Push(_readBuffer[i]);
                if (p is not null)
                {
                    _packets.Enqueue(p);
                }
            }

            if (_packets.Count > 0)
            {
                return _packets.Dequeue();
            }
        }
    }

    /// <summary>
    /// Sends a command (unless <paramref name="data"/> is null) and returns the first response
    /// for it, skipping stale responses to other commands. Throws <see cref="RomTimeoutException"/>.
    /// </summary>
    public RomResponse Command(RomCommand? command, byte[]? data, uint checksum, TimeSpan timeout, string what, CancellationToken ct)
    {
        if (command is { } c && data is not null)
        {
            SendPacket(c, data, checksum);
        }

        for (var i = 0; i < 100; i++)
        {
            var packet = ReadPacket(Scale(timeout), ct) ?? throw new RomTimeoutException(what);
            var response = RomProtocol.ParseResponse(packet);
            if (response is null)
            {
                _logger.LogDebug("ROM -> ignored non-response packet {Data}", Convert.ToHexString(packet.AsSpan(0, Math.Min(packet.Length, 16))));
                continue;
            }

            if (command is null || response.Command == command)
            {
                if (response.Command is not (RomCommand.FlashData or RomCommand.FlashDeflData))
                {
                    _logger.LogDebug("ROM -> {Command} value=0x{Value:X8} {Data}", response.Command, response.Value, Convert.ToHexString(response.Data));
                }

                return response;
            }

            // An unsupported command can produce error replies tagged with another opcode.
            if (response.Data.Length >= 2 && response.Data[0] != 0 && response.Data[1] == RomProtocol.InvalidMessageError && command is { } cmd)
            {
                FlushInput();
                throw new RomUnsupportedCommandException(cmd);
            }

            _logger.LogDebug("ROM -> skipped stale response to {Command}", response.Command);
        }

        throw new DeviceException(DeviceErrorKind.Unknown, $"The bootloader sent unexpected replies while trying to {what}.");
    }

    /// <summary>
    /// Sends a command and checks its status. Returns the header value and the payload before the status bytes.
    /// </summary>
    public (uint Value, byte[] Payload) CheckCommand(RomCommand command, byte[] data, uint checksum, TimeSpan timeout, string what, CancellationToken ct, DeviceErrorKind failureKind = DeviceErrorKind.Unknown)
    {
        var r = Command(command, data, checksum, timeout, what, ct);
        if (!RomProtocol.TrySplitStatus(r.Data, StatusLength, out var status, out var error, out var payload))
        {
            throw new DeviceException(DeviceErrorKind.Unknown, $"The bootloader sent a malformed reply while trying to {what}.");
        }

        if (status != 0)
        {
            if (error == RomProtocol.InvalidMessageError && command is RomCommand.GetSecurityInfo)
            {
                throw new RomUnsupportedCommandException(command);
            }

            throw new RomStatusException(command, error, failureKind, $"Couldn't {what}: {RomProtocol.DescribeError(error)}.");
        }

        return (r.Value, payload);
    }

    /// <summary>One SYNC attempt. True if the ROM answered.</summary>
    public bool TrySync(CancellationToken ct)
    {
        FlushInput();
        _transport.DiscardOutput();
        try
        {
            Command(RomCommand.Sync, RomProtocol.SyncPayload.ToArray(), 0, TimeSpan.FromMilliseconds(100), "sync", ct);
        }
        catch (RomTimeoutException)
        {
            return false;
        }
        catch (RomUnsupportedCommandException)
        {
            return false;
        }

        // The ROM answers each SYNC several times; drain the extras.
        for (var i = 0; i < 7; i++)
        {
            if (ReadPacket(Scale(TimeSpan.FromMilliseconds(100)), ct) is null)
            {
                break;
            }
        }

        FlushInput();
        return true;
    }

    public uint ReadReg(uint address, CancellationToken ct, TimeSpan? timeout = null) =>
        CheckCommand(RomCommand.ReadReg, RomProtocol.Words(address), 0, timeout ?? TimeSpan.FromSeconds(3), $"read register 0x{address:X8}", ct).Value;

    public void WriteReg(uint address, uint value, CancellationToken ct, uint mask = 0xFFFFFFFF, uint delayUs = 0) =>
        CheckCommand(RomCommand.WriteReg, RomProtocol.Words(address, value, mask, delayUs), 0, TimeSpan.FromSeconds(3), $"write register 0x{address:X8}", ct);

    /// <summary>GET_SECURITY_INFO chip id (newer chips only). Throws <see cref="RomUnsupportedCommandException"/> on the ESP32.</summary>
    public uint? GetSecurityInfoChipId(CancellationToken ct)
    {
        var (_, payload) = CheckCommand(RomCommand.GetSecurityInfo, [], 0, TimeSpan.FromSeconds(3), "read security info", ct);

        // flags:u32, flash_crypt_cnt:u8, key_purposes:u8[7], chip_id:u32, eco_version:u32
        return payload.Length >= 16 ? BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(12)) : null;
    }

    public void SpiAttach(CancellationToken ct) =>
        CheckCommand(RomCommand.SpiAttach, new byte[8], 0, TimeSpan.FromSeconds(3), "connect to the flash chip", ct, DeviceErrorKind.FlashWriteFailed);

    public void SpiSetParams(uint totalSize, CancellationToken ct) =>
        CheckCommand(RomCommand.SpiSetParams, RomProtocol.Words(0, totalSize, 64 * 1024, 4 * 1024, 256, 0xFFFF), 0, TimeSpan.FromSeconds(3), "configure the flash chip", ct, DeviceErrorKind.FlashWriteFailed);

    /// <summary>Asks the ROM to switch baud rate; the reply arrives at the old rate.</summary>
    public void ChangeBaudRate(int newBaud, CancellationToken ct) =>
        CheckCommand(RomCommand.ChangeBaudRate, RomProtocol.Words((uint)newBaud, 0), 0, TimeSpan.FromSeconds(3), "change the baud rate", ct);

    /// <summary>
    /// FLASH_BEGIN: erases <paramref name="eraseSize"/> bytes at <paramref name="offset"/> (whole sectors) and
    /// prepares for <paramref name="blocks"/> uncompressed FLASH_DATA packets.
    /// </summary>
    /// <remarks>
    /// We deliberately don't use the compressed FLASH_DEFL_* commands with the ESP32 ROM loader. When a
    /// compressed image follows another in the same session, the ROM writes stale data from its inflate
    /// buffer at the new offset: on real hardware a copy of the bootloader landed over NVS after the
    /// partition table was written. Each image still verified, because the damage was outside it.
    /// esptool avoids this the same way: without its stub it writes uncompressed by default. The ROM's
    /// erase/write speed is the bottleneck, so this costs almost nothing.
    /// </remarks>
    public void FlashBegin(uint eraseSize, uint blocks, uint blockSize, uint offset, TimeSpan timeout, CancellationToken ct) =>
        CheckCommand(RomCommand.FlashBegin, RomProtocol.Words(eraseSize, blocks, blockSize, offset), 0, timeout, $"erase the flash at 0x{offset:X}", ct, DeviceErrorKind.FlashWriteFailed);

    /// <summary>FLASH_DATA: writes one uncompressed block (padded to the block size by the caller).</summary>
    public void FlashData(ReadOnlySpan<byte> block, uint seq, TimeSpan timeout, CancellationToken ct)
    {
        var payload = new byte[16 + block.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, (uint)block.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), seq);
        block.CopyTo(payload.AsSpan(16));
        CheckCommand(RomCommand.FlashData, payload, RomProtocol.Checksum(block), timeout, $"write block {seq}", ct, DeviceErrorKind.FlashWriteFailed);
    }

    /// <summary>FLASH_END: leaves flash mode; with <paramref name="stayInLoader"/> the chip doesn't reboot.</summary>
    public void FlashEnd(bool stayInLoader, TimeSpan timeout, CancellationToken ct) =>
        CheckCommand(RomCommand.FlashEnd, RomProtocol.Words(stayInLoader ? 1u : 0u), 0, timeout, "finish writing", ct, DeviceErrorKind.FlashWriteFailed);

    /// <summary>MD5 of a flash region as computed by the chip (lowercase hex).</summary>
    public string FlashMd5(uint address, uint size, TimeSpan timeout, CancellationToken ct)
    {
        var (_, payload) = CheckCommand(RomCommand.SpiFlashMd5, RomProtocol.Words(address, size, 0, 0), 0, timeout, "verify the written data", ct, DeviceErrorKind.VerifyFailed);
        return payload.Length switch
        {
            32 => System.Text.Encoding.ASCII.GetString(payload).ToLowerInvariant(),
            16 => Convert.ToHexStringLower(payload),
            _ => throw new DeviceException(DeviceErrorKind.VerifyFailed, $"The bootloader returned an unexpected checksum ({payload.Length} bytes)."),
        };
    }

    /// <summary>Reads the SPI flash JEDEC id (0x9F) through the SPI controller registers (ESP32 layout).</summary>
    public uint ReadFlashId(CancellationToken ct)
    {
        const uint Base = 0x3FF42000;
        const uint CmdReg = Base + 0x00;
        const uint UsrReg = Base + 0x1C;
        const uint Usr2Reg = Base + 0x24;
        const uint MisoDlenReg = Base + 0x2C;
        const uint W0Reg = Base + 0x80;
        const uint SpiUsrCommand = 1u << 31;
        const uint SpiUsrMiso = 1u << 28;
        const uint SpiCmdUsr = 1u << 18;

        var oldUsr = ReadReg(UsrReg, ct);
        var oldUsr2 = ReadReg(Usr2Reg, ct);
        try
        {
            WriteReg(MisoDlenReg, 24 - 1, ct);
            WriteReg(UsrReg, SpiUsrCommand | SpiUsrMiso, ct);
            WriteReg(Usr2Reg, (7u << 28) | 0x9F, ct);
            WriteReg(W0Reg, 0, ct);
            WriteReg(CmdReg, SpiCmdUsr, ct);
            var done = false;
            for (var i = 0; i < 10 && !done; i++)
            {
                done = (ReadReg(CmdReg, ct) & SpiCmdUsr) == 0;
            }

            if (!done)
            {
                throw new DeviceException(DeviceErrorKind.Timeout, "The flash chip didn't answer the ID command.");
            }

            return ReadReg(W0Reg, ct) & 0xFFFFFF;
        }
        finally
        {
            WriteReg(UsrReg, oldUsr, ct);
            WriteReg(Usr2Reg, oldUsr2, ct);
        }
    }
}
