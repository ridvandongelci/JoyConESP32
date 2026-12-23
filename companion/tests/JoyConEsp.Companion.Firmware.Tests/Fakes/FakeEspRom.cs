using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Firmware.Flashing;

namespace JoyConEsp.Companion.Firmware.Tests.Fakes;

/// <summary>
/// A simulated ESP32 behind a USB-serial bridge with the usual DTR/RTS auto-reset circuit.
/// Implements the device side of the ROM serial protocol: SLIP, SYNC, READ_REG/WRITE_REG
/// (eFuses, SPI flash id), SPI_ATTACH, SPI_SET_PARAMS, CHANGE_BAUDRATE, FLASH_DEFL_* with real
/// zlib decompression into a simulated 4 MB flash, and SPI_FLASH_MD5. Protocol violations by the
/// host are recorded in <see cref="Errors"/>. Failures can be injected.
/// </summary>
internal sealed class FakeEspRom : IRomTransport, IRomTransportFactory
{
    public const uint SpiBase = 0x3FF42000;

    private readonly object _lock = new();
    private readonly Queue<byte> _output = new();
    private readonly SlipDecoder _decoder = new(1 << 20);
    private bool _dtr;
    private bool _rts;
    private int _chipBaud = 115200;
    private bool _attached;
    private bool _paramsSet;
    private int _commandsHandled;
    private int _errorInjections;
    private int _syncsIgnored;

    // FLASH_DEFL state
    private bool _deflActive;
    private uint _deflOffset;
    private uint _deflEraseSize;
    private uint _deflBlocks;
    private uint _deflNextSeq;
    private MemoryStream _deflData = new();
    private byte[]? _lastDeflPlain;

    // FLASH_BEGIN/FLASH_DATA state
    private bool _flashActive;
    private uint _flashOffset;
    private uint _flashEraseEnd;
    private uint _flashBlocks;
    private uint _flashBlockSize;
    private uint _flashNextSeq;

    public FakeEspRom(int flashSize = 4 << 20)
    {
        Flash = new byte[flashSize];
        Array.Fill(Flash, (byte)0xFF);
    }

    // ----- configuration -----
    public uint Magic { get; set; } = 0x00F01D83;

    /// <summary>GET_SECURITY_INFO chip id; null = command unsupported (original ESP32 ROM).</summary>
    public uint? SecurityInfoChipId { get; set; }

    public Dictionary<uint, uint> Registers { get; } = new();

    public uint FlashJedecId { get; set; } = 0x1640EF; // Winbond 4 MB

    /// <summary>False: DTR/RTS aren't wired to EN/IO0 (resets do nothing).</summary>
    public bool AutoResetWired { get; set; } = true;

    /// <summary>The chip is already in the bootloader (user held BOOT).</summary>
    public bool InBootloader { get; set; }

    /// <summary>Number of SYNCs to ignore after each reset (ROM autobaud).</summary>
    public int IgnoreSyncsAfterReset { get; set; }

    /// <summary>Accept CHANGE_BAUDRATE but garble everything at the new rate (flaky bridge).</summary>
    public bool FailAtHighBaud { get; set; }

    /// <summary>Reject CHANGE_BAUDRATE with a status error.</summary>
    public bool RejectBaudChange { get; set; }

    /// <summary>Respond with <see cref="InjectedErrorCode"/> to FLASH_DATA / FLASH_DEFL_DATA with this seq.</summary>
    public int? ErrorOnDataSeq { get; set; }

    /// <summary>
    /// Reproduce the real ESP32 ROM bug seen on hardware: a FLASH_DEFL_BEGIN that follows a finished compressed
    /// image writes that image's data again at the new offset (beyond the new image's own bytes).
    /// </summary>
    public bool EmulateDeflStaleBufferBug { get; set; } = true;

    public byte InjectedErrorCode { get; set; } = 0x07;

    /// <summary>How many times to inject that error (then behave).</summary>
    public int InjectedErrorTimes { get; set; } = 1;

    /// <summary>Only inject errors while running above 115200 baud.</summary>
    public bool InjectOnlyAtHighBaud { get; set; }

    public bool CorruptMd5 { get; set; }

    /// <summary>Stop answering after this many handled commands.</summary>
    public int? StopRespondingAfter { get; set; }

    public bool OpenThrows { get; set; }

    // ----- observable state -----
    public byte[] Flash { get; }

    public List<string> Errors { get; } = [];

    public List<RomCommand> Commands { get; } = [];

    public List<int> ChipBaudHistory { get; } = [115200];

    public int AppBoots { get; private set; }

    public int BootloaderEntries { get; private set; }

    public int OpenCount { get; private set; }

    public int HostBaud { get; private set; }

    public uint? SetParamsTotalSize { get; private set; }

    /// <summary>FLASH_END or FLASH_DEFL_END was received.</summary>
    public bool FlashEndReceived { get; private set; }

    public bool IsOpen { get; private set; }

    public int BaudRate => HostBaud;

    public IRomTransport Create() => this;

    public void Open(string portName, int baudRate)
    {
        if (OpenThrows)
        {
            throw new DeviceException(DeviceErrorKind.PortBusy, $"{portName} is busy");
        }

        lock (_lock)
        {
            if (IsOpen)
            {
                Errors.Add("Open while already open");
            }

            IsOpen = true;
            OpenCount++;
            HostBaud = baudRate;
            _dtr = false;
            _rts = false;
            _output.Clear();
            _decoder.Reset();
        }
    }

    public void Close()
    {
        lock (_lock)
        {
            IsOpen = false;
            _dtr = false;
            _rts = false;
        }
    }

    public void Dispose() => Close();

    public void SetBaudRate(int baudRate)
    {
        lock (_lock)
        {
            EnsureOpen();
            HostBaud = baudRate;
        }
    }

    public void SetDtr(bool asserted)
    {
        lock (_lock)
        {
            EnsureOpen();
            _dtr = asserted;
        }
    }

    public void SetRts(bool asserted)
    {
        lock (_lock)
        {
            EnsureOpen();
            var wasReset = _rts;
            _rts = asserted;
            if (wasReset && !asserted && AutoResetWired)
            {
                // EN rises: the chip boots and samples IO0 (low while DTR is asserted).
                InBootloader = _dtr;
                _chipBaud = 115200;
                ChipBaudHistory.Add(115200);
                _syncsIgnored = 0;
                _attached = false;
                _paramsSet = false;
                _deflActive = false;
                _lastDeflPlain = null;
                _flashActive = false;
                _output.Clear();
                _decoder.Reset();
                if (InBootloader)
                {
                    BootloaderEntries++;
                    Emit(Encoding.ASCII.GetBytes("ets Jun  8 2016 00:22:57\r\nrst:0x1 (POWERON_RESET),boot:0x3 (DOWNLOAD_BOOT(UART0/UART1/SDIO_REI_REO_V2))\r\nwaiting for download\r\n"));
                }
                else
                {
                    AppBoots++;
                    Emit(Encoding.ASCII.GetBytes("ets Jun  8 2016 00:22:57\r\nrst:0x1 (POWERON_RESET),boot:0x13 (SPI_FAST_FLASH_BOOT)\r\n"));
                }
            }
        }
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        var copy = data.ToArray();
        lock (_lock)
        {
            EnsureOpen();
            if (!InBootloader || HostBaud != _chipBaud || (FailAtHighBaud && _chipBaud != 115200))
            {
                return; // app firmware ignores it, or the bytes arrive garbled
            }

            foreach (var b in copy)
            {
                var packet = _decoder.Push(b);
                if (packet is not null)
                {
                    Handle(packet);
                }
            }

            Monitor.PulseAll(_lock);
        }
    }

    public int Read(Span<byte> buffer, TimeSpan timeout)
    {
        lock (_lock)
        {
            EnsureOpen();
            var deadline = DateTime.UtcNow + timeout;
            while (_output.Count == 0)
            {
                var left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero)
                {
                    return 0;
                }

                Monitor.Wait(_lock, left);
            }

            var n = 0;
            while (n < buffer.Length && _output.Count > 0)
            {
                buffer[n++] = _output.Dequeue();
            }

            return n;
        }
    }

    public void DiscardInput()
    {
        lock (_lock)
        {
            _output.Clear();
        }
    }

    public void DiscardOutput()
    {
    }

    public static uint Le(byte[] d, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(offset));

    private void EnsureOpen()
    {
        if (!IsOpen)
        {
            throw new DeviceException(DeviceErrorKind.Disconnected, "port closed");
        }
    }

    private void Emit(byte[] bytes)
    {
        foreach (var b in bytes)
        {
            _output.Enqueue(b);
        }

        Monitor.PulseAll(_lock);
    }

    private void Respond(RomCommand cmd, uint value = 0, byte[]? payload = null, byte status = 0, byte error = 0)
    {
        payload ??= [];
        var data = new byte[payload.Length + 4];
        payload.CopyTo(data, 0);
        data[payload.Length] = status;
        data[payload.Length + 1] = error;
        var packet = new byte[8 + data.Length];
        packet[0] = 0x01;
        packet[1] = (byte)cmd;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), (ushort)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), value);
        data.CopyTo(packet, 8);
        Emit(Slip.Encode(packet));
    }

    private void Fail(RomCommand cmd, byte error) => Respond(cmd, 0, null, 1, error);

    private void Handle(byte[] packet)
    {
        if (packet.Length < 8 || packet[0] != 0x00)
        {
            Errors.Add($"Malformed request {Convert.ToHexString(packet)}");
            return;
        }

        var cmd = (RomCommand)packet[1];
        var size = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(2));
        var checksum = Le(packet, 4);
        var data = packet[8..];
        if (data.Length != size)
        {
            Errors.Add($"{cmd}: size field {size} but {data.Length} data bytes");
            Fail(cmd, 0x05);
            return;
        }

        if (StopRespondingAfter is { } stop && _commandsHandled >= stop)
        {
            return;
        }

        _commandsHandled++;
        Commands.Add(cmd);

        switch (cmd)
        {
            case RomCommand.Sync:
                if (!data.AsSpan().SequenceEqual(RomProtocol.SyncPayload))
                {
                    Errors.Add("Bad SYNC payload");
                    return;
                }

                if (_syncsIgnored < IgnoreSyncsAfterReset)
                {
                    _syncsIgnored++;
                    return;
                }

                for (var i = 0; i < 8; i++)
                {
                    Respond(cmd, 0x20120707);
                }

                break;

            case RomCommand.ReadReg:
                if (data.Length != 4)
                {
                    Errors.Add("READ_REG payload must be 4 bytes");
                    Fail(cmd, 0x05);
                    return;
                }

                var addr = Le(data, 0);
                Respond(cmd, addr == EspChips.ChipDetectMagicRegister ? Magic : Registers.GetValueOrDefault(addr));
                break;

            case RomCommand.WriteReg:
                if (data.Length != 16)
                {
                    Errors.Add("WRITE_REG payload must be 16 bytes");
                    Fail(cmd, 0x05);
                    return;
                }

                WriteRegister(Le(data, 0), Le(data, 4), Le(data, 8));
                Respond(cmd);
                break;

            case RomCommand.GetSecurityInfo:
                if (SecurityInfoChipId is not { } chipId)
                {
                    Fail(cmd, 0x05);
                    return;
                }

                var info = new byte[20];
                BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(12), chipId);
                Respond(cmd, 0, info);
                break;

            case RomCommand.SpiAttach:
                if (data.Length != 8 || data.Any(b => b != 0))
                {
                    Errors.Add($"SPI_ATTACH payload must be 8 zero bytes for the ESP32 ROM, got {Convert.ToHexString(data)}");
                }

                _attached = true;
                Respond(cmd);
                break;

            case RomCommand.SpiSetParams:
                if (data.Length != 24)
                {
                    Errors.Add("SPI_SET_PARAMS payload must be 24 bytes");
                    Fail(cmd, 0x05);
                    return;
                }

                if (Le(data, 0) != 0 || Le(data, 8) != 0x10000 || Le(data, 12) != 0x1000 || Le(data, 16) != 0x100 || Le(data, 20) != 0xFFFF)
                {
                    Errors.Add($"Unexpected SPI_SET_PARAMS {Convert.ToHexString(data)}");
                }

                SetParamsTotalSize = Le(data, 4);
                _paramsSet = true;
                Respond(cmd);
                break;

            case RomCommand.ChangeBaudRate:
                if (data.Length != 8 || Le(data, 4) != 0)
                {
                    Errors.Add("CHANGE_BAUDRATE for the ROM must be <new baud, 0>");
                }

                if (RejectBaudChange)
                {
                    Fail(cmd, 0x06);
                    return;
                }

                Respond(cmd); // at the old rate
                _chipBaud = (int)Le(data, 0);
                ChipBaudHistory.Add(_chipBaud);
                break;

            case RomCommand.FlashBegin:
                HandleFlashBegin(data);
                break;

            case RomCommand.FlashData:
                HandleFlashData(data, checksum);
                break;

            case RomCommand.FlashEnd:
                if (data.Length != 4)
                {
                    Errors.Add("FLASH_END payload must be 4 bytes");
                }

                FlashEndReceived = true;
                _flashActive = false;
                Respond(cmd);
                if (Le(data, 0) == 0)
                {
                    InBootloader = false;
                    AppBoots++;
                }

                break;

            case RomCommand.FlashDeflBegin:
                HandleDeflBegin(data);
                break;

            case RomCommand.FlashDeflData:
                HandleDeflData(data, checksum);
                break;

            case RomCommand.FlashDeflEnd:
                if (data.Length != 4)
                {
                    Errors.Add("FLASH_DEFL_END payload must be 4 bytes");
                }

                FlashEndReceived = true;
                Respond(cmd);
                if (Le(data, 0) == 0)
                {
                    InBootloader = false;
                    AppBoots++;
                }

                break;

            case RomCommand.SpiFlashMd5:
                if (data.Length != 16)
                {
                    Errors.Add("SPI_FLASH_MD5 payload must be 16 bytes");
                    Fail(cmd, 0x05);
                    return;
                }

                var a = (int)Le(data, 0);
                var n = (int)Le(data, 4);
                var md5 = Convert.ToHexStringLower(MD5.HashData(Flash.AsSpan(a, n)));
                if (CorruptMd5)
                {
                    md5 = new string('0', 32);
                }

                Respond(cmd, 0, Encoding.ASCII.GetBytes(md5));
                break;

            default:
                Fail(cmd, 0x05);
                break;
        }
    }

    private void WriteRegister(uint addr, uint value, uint mask)
    {
        var old = Registers.GetValueOrDefault(addr);
        value = (old & ~mask) | (value & mask);
        if (addr == SpiBase && (value & (1u << 18)) != 0)
        {
            // SPI user command: emulate RDID.
            var usr2 = Registers.GetValueOrDefault(SpiBase + 0x24);
            if ((usr2 & 0xFF) == 0x9F)
            {
                Registers[SpiBase + 0x80] = FlashJedecId;
            }

            value &= ~(1u << 18); // done
        }

        Registers[addr] = value;
    }

    private void HandleDeflBegin(byte[] data)
    {
        if (data.Length != 16)
        {
            Errors.Add($"FLASH_DEFL_BEGIN for the ESP32 ROM takes exactly 16 bytes, got {data.Length}");
            Fail(RomCommand.FlashDeflBegin, 0x05);
            return;
        }

        if (!_attached || !_paramsSet)
        {
            Errors.Add("FLASH_DEFL_BEGIN before SPI_ATTACH/SPI_SET_PARAMS");
        }

        _deflEraseSize = Le(data, 0);
        _deflBlocks = Le(data, 4);
        var blockSize = Le(data, 8);
        _deflOffset = Le(data, 12);
        if (blockSize != 0x400)
        {
            Errors.Add($"ROM block size must be 0x400, got 0x{blockSize:X}");
        }

        if (_deflEraseSize % 0x400 != 0)
        {
            Errors.Add("ROM erase size must be a multiple of 0x400");
        }

        // Erase whole 4 KiB sectors covering the region.
        var start = _deflOffset & ~0xFFFu;
        var end = Math.Min((long)Flash.Length, (_deflOffset + _deflEraseSize + 0xFFFL) & ~0xFFFL);
        Array.Fill(Flash, (byte)0xFF, (int)start, (int)(end - start));
        if (EmulateDeflStaleBufferBug && _lastDeflPlain is { } stale)
        {
            ProgramFlash(_deflOffset, stale);
        }

        _deflActive = true;
        _deflNextSeq = 0;
        _deflData = new MemoryStream();
        Respond(RomCommand.FlashDeflBegin);
    }

    private void HandleDeflData(byte[] data, uint checksum)
    {
        if (!_deflActive)
        {
            Errors.Add("FLASH_DEFL_DATA without FLASH_DEFL_BEGIN");
            Fail(RomCommand.FlashDeflData, 0x06);
            return;
        }

        var len = Le(data, 0);
        var seq = Le(data, 4);
        if (Le(data, 8) != 0 || Le(data, 12) != 0)
        {
            Errors.Add("FLASH_DEFL_DATA header words 3 and 4 must be 0");
        }

        var block = data[16..];
        if (block.Length != len)
        {
            Errors.Add($"FLASH_DEFL_DATA length {len} but {block.Length} bytes");
            Fail(RomCommand.FlashDeflData, 0xC0);
            return;
        }

        if (RomProtocol.Checksum(block) != checksum)
        {
            Errors.Add($"Bad checksum on block {seq}");
            Fail(RomCommand.FlashDeflData, 0x07);
            return;
        }

        if (ErrorOnDataSeq == (int)seq && _errorInjections < InjectedErrorTimes && (!InjectOnlyAtHighBaud || _chipBaud != 115200))
        {
            _errorInjections++;
            Fail(RomCommand.FlashDeflData, InjectedErrorCode);
            return;
        }

        if (seq != _deflNextSeq)
        {
            Errors.Add($"Expected block {_deflNextSeq}, got {seq}");
        }

        _deflNextSeq = seq + 1;
        _deflData.Write(block);
        if (seq + 1 == _deflBlocks)
        {
            byte[] plain;
            try
            {
                using var z = new ZLibStream(new MemoryStream(_deflData.ToArray()), CompressionMode.Decompress);
                using var ms = new MemoryStream();
                z.CopyTo(ms);
                plain = ms.ToArray();
            }
            catch (InvalidDataException)
            {
                Errors.Add("Invalid zlib stream");
                Fail(RomCommand.FlashDeflData, 0x0B);
                return;
            }

            var expectedErase = (plain.Length + 0x3FF) / 0x400 * 0x400;
            if (expectedErase != _deflEraseSize)
            {
                Errors.Add($"Erase size {_deflEraseSize} but image rounds to {expectedErase}");
            }

            plain.CopyTo(Flash, (int)_deflOffset);
            _lastDeflPlain = plain;
            _deflActive = false;
        }

        Respond(RomCommand.FlashDeflData);
    }

    /// <summary>NOR flash programming: bits can only go from 1 to 0 until the sector is erased.</summary>
    private void ProgramFlash(uint offset, ReadOnlySpan<byte> data)
    {
        var n = (int)Math.Min(data.Length, Flash.Length - (long)offset);
        for (var i = 0; i < n; i++)
        {
            Flash[offset + i] &= data[i];
        }
    }

    private void HandleFlashBegin(byte[] data)
    {
        if (data.Length != 16)
        {
            Errors.Add($"FLASH_BEGIN for the ESP32 ROM takes exactly 16 bytes, got {data.Length}");
            Fail(RomCommand.FlashBegin, 0x05);
            return;
        }

        if (!_attached || !_paramsSet)
        {
            Errors.Add("FLASH_BEGIN before SPI_ATTACH/SPI_SET_PARAMS");
        }

        var eraseSize = Le(data, 0);
        _flashBlocks = Le(data, 4);
        _flashBlockSize = Le(data, 8);
        _flashOffset = Le(data, 12);
        if (_flashBlockSize != 0x400)
        {
            Errors.Add($"ROM block size must be 0x400, got 0x{_flashBlockSize:X}");
        }

        if (eraseSize == 0 || _flashBlocks != (eraseSize + _flashBlockSize - 1) / _flashBlockSize)
        {
            Errors.Add($"FLASH_BEGIN: {_flashBlocks} blocks don't cover {eraseSize} bytes");
        }

        // The ROM erases whole 4 KiB sectors covering the region.
        var start = _flashOffset & ~0xFFFu;
        var end = (uint)Math.Min((long)Flash.Length, (_flashOffset + eraseSize + 0xFFFL) & ~0xFFFL);
        Array.Fill(Flash, (byte)0xFF, (int)start, (int)(end - start));
        _flashEraseEnd = end;
        _flashActive = true;
        _flashNextSeq = 0;
        Respond(RomCommand.FlashBegin);
    }

    private void HandleFlashData(byte[] data, uint checksum)
    {
        if (!_flashActive)
        {
            Errors.Add("FLASH_DATA without FLASH_BEGIN");
            Fail(RomCommand.FlashData, 0x06);
            return;
        }

        var len = Le(data, 0);
        var seq = Le(data, 4);
        if (Le(data, 8) != 0 || Le(data, 12) != 0)
        {
            Errors.Add("FLASH_DATA header words 3 and 4 must be 0");
        }

        var block = data[16..];
        if (block.Length != len || len != _flashBlockSize)
        {
            Errors.Add($"FLASH_DATA length {len} with {block.Length} bytes (block size {_flashBlockSize})");
            Fail(RomCommand.FlashData, 0xC0);
            return;
        }

        if (RomProtocol.Checksum(block) != checksum)
        {
            Errors.Add($"Bad checksum on block {seq}");
            Fail(RomCommand.FlashData, 0x07);
            return;
        }

        if (ErrorOnDataSeq == (int)seq && _errorInjections < InjectedErrorTimes && (!InjectOnlyAtHighBaud || _chipBaud != 115200))
        {
            _errorInjections++;
            Fail(RomCommand.FlashData, InjectedErrorCode);
            return;
        }

        if (seq != _flashNextSeq || seq >= _flashBlocks)
        {
            Errors.Add($"Expected block {_flashNextSeq} of {_flashBlocks}, got {seq}");
        }

        var address = _flashOffset + (seq * _flashBlockSize);
        if (address + len > _flashEraseEnd)
        {
            Errors.Add($"Block {seq} at 0x{address:X} runs past the erased region (ends 0x{_flashEraseEnd:X})");
        }

        _flashNextSeq = seq + 1;
        ProgramFlash(address, block);
        Respond(RomCommand.FlashData);
    }
}
