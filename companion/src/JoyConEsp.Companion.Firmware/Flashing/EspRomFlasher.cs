using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Firmware.Packaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoyConEsp.Companion.Firmware.Flashing;

/// <summary>
/// Flashes an original ESP32 through its ROM serial bootloader, implementing the Espressif
/// serial protocol natively (the same steps as <c>esptool.py --no-stub write_flash</c>):
/// auto-reset into the bootloader over DTR/RTS, SYNC, chip detection, optional baud-rate change,
/// uncompressed writes (see <see cref="EspRomLoader.FlashBegin"/> for why not compressed), MD5 verification of every image, and a hard reset into the new firmware.
/// The ROM bootloader is in mask ROM, so a failed or cancelled flash can always be retried.
/// </summary>
public sealed class EspRomFlasher : IFirmwareFlasher
{
    /// <summary>Text shown when the board won't enter the bootloader.</summary>
    public const string NoSyncHelp =
        "Couldn't put the board into flashing mode. Hold down the BOOT button (sometimes labelled IO0), " +
        "press and release EN/RESET (or unplug the board and plug it back in while holding BOOT), " +
        "then click Retry while still holding BOOT. You can let go once writing starts. " +
        "If it still fails, try another USB cable or port, and check that the USB driver (CH9102/CH340/CP2102) is installed.";

    private const int BlockSize = RomProtocol.FlashWriteSize;
    private const double EraseSecondsPerMb = 30;
    private const double WriteSecondsPerMb = 40;
    private const double Md5SecondsPerMb = 8;
    private static readonly TimeSpan MinCommandTimeout = TimeSpan.FromSeconds(3);

    private readonly IRomTransportFactory _transportFactory;
    private readonly ILogger<EspRomFlasher> _logger;

    /// <summary>Creates a flasher.</summary>
    public EspRomFlasher(IRomTransportFactory transportFactory, ILogger<EspRomFlasher>? logger = null, EspRomFlasherOptions? options = null)
    {
        _transportFactory = transportFactory ?? throw new ArgumentNullException(nameof(transportFactory));
        _logger = logger ?? NullLogger<EspRomFlasher>.Instance;
        Options = options ?? new EspRomFlasherOptions();
    }

    /// <summary>The flasher's settings.</summary>
    public EspRomFlasherOptions Options { get; }

    private enum ResetKind
    {
        Classic,
        ClassicLong,
        UsbJtagSerial,
    }

    /// <inheritdoc />
    public Task<ChipInfo> DetectChipAsync(string portName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        return Task.Run(
            async () =>
            {
                var transport = _transportFactory.Create();
                try
                {
                    transport.Open(portName, EspRomFlasherOptions.RomBaudRate);
                    var loader = new EspRomLoader(transport, _logger, Options.TimeScale);
                    await ConnectAsync(loader, ct).ConfigureAwait(false);
                    var (chip, _) = DetectChip(loader, ct);
                    if (chip.Family == ChipFamily.Esp32)
                    {
                        try
                        {
                            loader.SpiAttach(ct);
                            chip = chip with { FlashSize = TryReadFlashSize(loader, ct) };
                        }
                        catch (DeviceException ex)
                        {
                            _logger.LogDebug(ex, "Couldn't read the flash size");
                        }
                    }

                    _logger.LogInformation("Detected {Chip} on {Port} (MAC {Mac}, flash {Flash})", chip.Description, portName, chip.MacAddress, chip.FlashSize);
                    return chip;
                }
                catch (DeviceException ex) when (ex.GetType() != typeof(DeviceException))
                {
                    throw ToPublic(ex);
                }
                finally
                {
                    await LeaveAsync(transport).ConfigureAwait(false);
                }
            },
            ct);
    }

    /// <inheritdoc />
    public Task FlashAsync(string portName, FirmwarePackage package, IProgress<FlashProgress>? progress, CancellationToken ct) =>
        FlashAsync(portName, package, Options.TargetBaudRate, progress, ct);

    /// <summary>
    /// Like <see cref="FlashAsync(string, FirmwarePackage, IProgress{FlashProgress}?, CancellationToken)"/>, with an explicit
    /// transfer baud rate (115200 disables the switch). Falls back to 115200 if the higher rate fails.
    /// </summary>
    public Task FlashAsync(string portName, FirmwarePackage package, int targetBaudRate, IProgress<FlashProgress>? progress, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        ArgumentNullException.ThrowIfNull(package);
        ArgumentOutOfRangeException.ThrowIfLessThan(targetBaudRate, 9600);
        if (package.Images.Count == 0)
        {
            throw new ArgumentException("The package has no images.", nameof(package));
        }

        if (!FlashSizes.TryParse(package.FlashSize, out var flashSize))
        {
            throw new ArgumentException($"Unknown flash size '{package.FlashSize}'.", nameof(package));
        }

        return Task.Run(
            async () =>
            {
                var reporter = new FlashProgressReporter(progress, package.Images.OrderBy(i => i.Offset).ToList());
                reporter.Report(FlashStage.Preparing, 0, "Preparing the firmware…");
                var images = new List<FlashImage>();
                foreach (var image in package.Images.OrderBy(i => i.Offset))
                {
                    ct.ThrowIfCancellationRequested();
                    images.Add(FlashImage.Create(image));
                }

                _logger.LogInformation(
                    "Flashing firmware {Version} to {Port}: {Images}",
                    package.Version,
                    portName,
                    string.Join(", ", images.Select(i => $"{i.Image.Name}@0x{i.Image.Offset:X} {i.Length} bytes")));

                try
                {
                    try
                    {
                        await RunSessionAsync(portName, images, flashSize, targetBaudRate, reporter, ct).ConfigureAwait(false);
                    }
                    catch (DeviceException ex) when (targetBaudRate != EspRomFlasherOptions.RomBaudRate && Options.FallBackToRomBaudRate && IsRetryableAtLowerBaud(ex) && !ct.IsCancellationRequested)
                    {
                        _logger.LogWarning(ex, "Flashing at {Baud} baud failed; retrying at {RomBaud} baud", targetBaudRate, EspRomFlasherOptions.RomBaudRate);
                        reporter.Report(FlashStage.ResettingIntoBootloader, 0.02, "The connection was unstable at high speed. Retrying at a slower speed…", force: true);
                        await RunSessionAsync(portName, images, flashSize, EspRomFlasherOptions.RomBaudRate, reporter, ct).ConfigureAwait(false);
                    }
                }
                catch (DeviceException ex) when (ex.GetType() != typeof(DeviceException))
                {
                    _logger.LogError(ex, "Flashing {Port} failed", portName);
                    throw ToPublic(ex);
                }

                _logger.LogInformation("Firmware {Version} written and verified on {Port}", package.Version, portName);
            },
            ct);
    }

    /// <summary>Internal protocol exceptions become plain <see cref="DeviceException"/>s at the API boundary.</summary>
    private static DeviceException ToPublic(DeviceException ex) => new(ex.Kind, ex.Message, ex);

    private static bool IsRetryableAtLowerBaud(DeviceException ex) =>
        ex.Kind is DeviceErrorKind.Timeout or DeviceErrorKind.FlashWriteFailed or DeviceErrorKind.VerifyFailed or DeviceErrorKind.Unknown;

    private async Task RunSessionAsync(string portName, IReadOnlyList<FlashImage> images, long flashSize, int baud, FlashProgressReporter reporter, CancellationToken ct)
    {
        var transport = _transportFactory.Create();
        var success = false;
        try
        {
            transport.Open(portName, EspRomFlasherOptions.RomBaudRate);
            var loader = new EspRomLoader(transport, _logger, Options.TimeScale);

            reporter.Report(FlashStage.ResettingIntoBootloader, 0.02, "Restarting the board into its bootloader…");
            await ConnectAsync(loader, ct, reporter).ConfigureAwait(false);

            reporter.Report(FlashStage.DetectingChip, 0.05, "Checking the chip…");
            var (chip, btDisabled) = DetectChip(loader, ct);
            _logger.LogInformation("Chip: {Chip}, MAC {Mac}", chip.Description, chip.MacAddress);
            if (chip.Family != ChipFamily.Esp32)
            {
                throw new DeviceException(DeviceErrorKind.WrongChip, WrongChipMessage(chip));
            }

            if (btDisabled)
            {
                throw new DeviceException(DeviceErrorKind.WrongChip, "This ESP32 has Bluetooth permanently disabled in hardware (eFuse), so it can't act as a Switch controller. Please use another ESP32 board.");
            }

            if (baud != transport.BaudRate)
            {
                reporter.Report(FlashStage.ChangingBaudRate, 0.06, "Switching to high-speed transfer…");
                await ChangeBaudRateAsync(loader, baud, reporter, ct).ConfigureAwait(false);
            }

            loader.SpiAttach(ct);
            if (TryReadFlashSize(loader, ct) is { } detected)
            {
                // The ESP-IDF bootloader refuses to boot when the chip is smaller than the size
                // in its header, and the partition table assumes the declared size.
                _logger.LogInformation("Flash chip: {Size}", EspChips.FormatSize(detected));
                if (detected < flashSize)
                {
                    throw new DeviceException(
                        DeviceErrorKind.FlashWriteFailed,
                        $"This board's flash chip holds {EspChips.FormatSize(detected)}, but the firmware needs {EspChips.FormatSize(flashSize)}. Please use an ESP32 board with at least {EspChips.FormatSize(flashSize)} of flash.");
                }
            }

            loader.SpiSetParams((uint)flashSize, ct);

            for (var i = 0; i < images.Count; i++)
            {
                WriteImage(loader, images[i], i, reporter, ct);
            }

            // No FLASH_END: like esptool we don't send it to the ROM loader (the ESP32 ROM answers it with an
            // error). Every image is already verified, and the hard reset below starts the new firmware.
            reporter.Report(FlashStage.Restarting, 0.98, "Restarting the board…");
            await HardResetAsync(transport).ConfigureAwait(false);
            success = true;
            reporter.Report(FlashStage.Done, 1.0, "Firmware installed.", force: true);
        }
        finally
        {
            if (!success)
            {
                await LeaveAsync(transport).ConfigureAwait(false);
            }
            else
            {
                CloseQuietly(transport);
            }
        }
    }

    private void WriteImage(EspRomLoader loader, FlashImage image, int index, FlashProgressReporter reporter, CancellationToken ct)
    {
        var name = image.Image.Name;
        var blocks = image.BlockCount;
        reporter.Image(index, FlashStage.Erasing, 0);
        _logger.LogInformation("Writing {Name} at 0x{Offset:X}: {Size} bytes ({Blocks} blocks)", name, image.Image.Offset, image.Length, blocks);

        loader.FlashBegin(image.EraseSize, (uint)blocks, BlockSize, image.Image.Offset, PerMb(EraseSecondsPerMb, image.EraseSize), ct);
        reporter.Image(index, FlashStage.Writing, 0);

        var timeout = PerMb(WriteSecondsPerMb, BlockSize);
        for (var seq = 0; seq < blocks; seq++)
        {
            ct.ThrowIfCancellationRequested();
            loader.FlashData(image.Block(seq), (uint)seq, timeout, ct);
            reporter.Image(index, FlashStage.Writing, (seq + 1) / (double)blocks);
        }

        reporter.Image(index, FlashStage.Verifying, 0);
        var md5 = loader.FlashMd5(image.Image.Offset, (uint)image.Length, PerMb(Md5SecondsPerMb, image.Length), ct);
        if (!string.Equals(md5, image.Md5, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError("MD5 mismatch for {Name}: chip {Chip}, expected {Expected}", name, md5, image.Md5);
            throw new DeviceException(
                DeviceErrorKind.VerifyFailed,
                $"The {FlashProgressReporter.FriendlyName(name)} didn't verify after writing (checksum mismatch). Please try again; if it keeps failing, try another USB cable or port.");
        }

        reporter.Image(index, FlashStage.Verifying, 1);
        _logger.LogInformation("Verified {Name} (MD5 {Md5})", name, md5);
    }

    private static TimeSpan PerMb(double secondsPerMb, long bytes)
    {
        var t = TimeSpan.FromSeconds(secondsPerMb * bytes / 1_000_000.0);
        return t > MinCommandTimeout ? t : MinCommandTimeout;
    }

    private static string WrongChipMessage(ChipInfo chip) => chip.Family == ChipFamily.Unknown
        ? $"The board didn't identify as an ESP32 ({chip.Description}). JoyConESP needs an original ESP32 with Bluetooth Classic, such as an ESP32-WROOM-32 or ESP32-DevKitC."
        : $"This board has an {chip.Description}, which has no Bluetooth Classic. The Switch needs Bluetooth Classic, so JoyConESP only runs on the original ESP32 (for example ESP32-WROOM-32 or ESP32-DevKitC).";

    private async Task ConnectAsync(EspRomLoader loader, CancellationToken ct, FlashProgressReporter? reporter = null)
    {
        var strategies = new List<ResetKind> { ResetKind.Classic, ResetKind.ClassicLong };
        if (Options.TryUsbJtagSerialReset)
        {
            strategies.Add(ResetKind.UsbJtagSerial);
        }

        var first = true;
        for (var round = 0; round < Math.Max(1, Options.ConnectRounds); round++)
        {
            foreach (var strategy in strategies)
            {
                ct.ThrowIfCancellationRequested();
                _logger.LogDebug("Resetting into the bootloader ({Strategy}, round {Round})", strategy, round + 1);
                loader.FlushInput();
                await ResetAsync(loader.Transport, strategy, ct).ConfigureAwait(false);
                if (!first)
                {
                    reporter?.Report(FlashStage.Syncing, 0.03, "Waiting for the bootloader…");
                }

                first = false;
                for (var attempt = 0; attempt < Math.Max(1, Options.SyncAttemptsPerReset); attempt++)
                {
                    if (loader.TrySync(ct))
                    {
                        _logger.LogInformation("Bootloader answered after {Strategy} reset (attempt {Attempt})", strategy, attempt + 1);
                        reporter?.Report(FlashStage.Syncing, 0.04, "Connected to the bootloader.");
                        return;
                    }

                    await DelayAsync(50, ct).ConfigureAwait(false);
                }
            }
        }

        throw new DeviceException(DeviceErrorKind.BootloaderNoSync, NoSyncHelp);
    }

    private async Task ResetAsync(IRomTransport t, ResetKind kind, CancellationToken ct)
    {
        switch (kind)
        {
            case ResetKind.Classic:
            case ResetKind.ClassicLong:
                t.SetDtr(false); // IO0 high
                t.SetRts(true); // EN low: chip in reset
                await DelayAsync(100, ct).ConfigureAwait(false);
                t.SetDtr(true); // IO0 low
                t.SetRts(false); // EN high: chip starts, samples IO0 = low → download mode
                await DelayAsync(kind == ResetKind.Classic ? 50 : 550, ct).ConfigureAwait(false);
                t.SetDtr(false); // IO0 high again
                break;

            case ResetKind.UsbJtagSerial:
                t.SetRts(false);
                t.SetDtr(false);
                await DelayAsync(100, ct).ConfigureAwait(false);
                t.SetDtr(true);
                t.SetRts(false);
                await DelayAsync(100, ct).ConfigureAwait(false);
                t.SetRts(true);
                t.SetDtr(false);
                t.SetRts(true);
                await DelayAsync(100, ct).ConfigureAwait(false);
                t.SetDtr(false);
                t.SetRts(false);
                break;
        }
    }

    private async Task ChangeBaudRateAsync(EspRomLoader loader, int baud, FlashProgressReporter reporter, CancellationToken ct)
    {
        var t = loader.Transport;
        try
        {
            loader.ChangeBaudRate(baud, ct);
            t.SetBaudRate(baud);
            await DelayAsync(50, ct).ConfigureAwait(false);
            loader.FlushInput();
            for (var i = 0; i < 3; i++)
            {
                try
                {
                    loader.ReadReg(EspChips.ChipDetectMagicRegister, ct, TimeSpan.FromMilliseconds(500));
                    _logger.LogInformation("Switched to {Baud} baud", baud);
                    return;
                }
                catch (DeviceException ex) when (ex is RomTimeoutException or RomStatusException)
                {
                    loader.FlushInput();
                }
            }

            _logger.LogWarning("The board didn't answer at {Baud} baud; falling back to {RomBaud}", baud, EspRomFlasherOptions.RomBaudRate);
        }
        catch (DeviceException ex) when (ex is RomTimeoutException or RomStatusException or RomUnsupportedCommandException)
        {
            _logger.LogWarning(ex, "Changing to {Baud} baud failed; staying at {RomBaud}", baud, EspRomFlasherOptions.RomBaudRate);
        }

        // Unknown link state: reset the chip, which brings the ROM back to its default rate.
        reporter.Report(FlashStage.ResettingIntoBootloader, 0.06, "High-speed transfer isn't working with this board; continuing at normal speed…", force: true);
        t.SetBaudRate(EspRomFlasherOptions.RomBaudRate);
        loader.FlushInput();
        await ConnectAsync(loader, ct, reporter).ConfigureAwait(false);
    }

    private (ChipInfo Chip, bool BluetoothDisabled) DetectChip(EspRomLoader loader, CancellationToken ct)
    {
        var magic = loader.ReadReg(EspChips.ChipDetectMagicRegister, ct);
        var family = EspChips.FromMagic(magic);
        if (family == ChipFamily.Unknown)
        {
            try
            {
                if (loader.GetSecurityInfoChipId(ct) is { } id)
                {
                    family = EspChips.FromSecurityInfoChipId(id);
                }
            }
            catch (DeviceException ex)
            {
                _logger.LogDebug(ex, "GET_SECURITY_INFO failed");
            }
        }

        if (family == ChipFamily.Esp8266)
        {
            loader.StatusLength = 2;
        }

        if (family != ChipFamily.Esp32)
        {
            var desc = family == ChipFamily.Unknown ? $"unknown chip, magic 0x{magic:X8}" : EspChips.FamilyName(family);
            return (new ChipInfo { Family = family, Description = desc }, false);
        }

        try
        {
            var w1 = loader.ReadReg(Esp32Efuse.WordAddress(1), ct);
            var w2 = loader.ReadReg(Esp32Efuse.WordAddress(2), ct);
            var w3 = loader.ReadReg(Esp32Efuse.WordAddress(3), ct);
            var w5 = loader.ReadReg(Esp32Efuse.WordAddress(5), ct);
            var apb = loader.ReadReg(Esp32Efuse.ApbCtlDateRegister, ct);
            return (new ChipInfo
            {
                Family = family,
                Description = Esp32Efuse.GetDescription(w3, w5, apb),
                MacAddress = Esp32Efuse.FormatMac(w1, w2),
            }, Esp32Efuse.IsBluetoothDisabled(w3));
        }
        catch (DeviceException ex) when (ex is not RomTimeoutException)
        {
            _logger.LogWarning(ex, "Couldn't read the ESP32 eFuses");
            return (new ChipInfo { Family = family, Description = "ESP32" }, false);
        }
    }

    private long? TryReadFlashSize(EspRomLoader loader, CancellationToken ct)
    {
        try
        {
            var id = loader.ReadFlashId(ct);
            var size = EspChips.FlashSizeFromJedecId(id);
            _logger.LogDebug("Flash JEDEC id 0x{Id:X6} → {Size}", id, size);
            return size;
        }
        catch (DeviceException ex) when (ex is not RomTimeoutException)
        {
            _logger.LogDebug(ex, "Couldn't read the flash id");
            return null;
        }
    }

    private async Task HardResetAsync(IRomTransport t)
    {
        t.SetDtr(false);
        t.SetRts(true); // EN low
        await DelayAsync(100, CancellationToken.None).ConfigureAwait(false);
        t.SetRts(false); // EN high, IO0 high → runs the firmware
        t.SetDtr(false);
    }

    /// <summary>Best effort after a failure or cancellation: release the lines, reset into the firmware, close.</summary>
    private async Task LeaveAsync(IRomTransport t)
    {
        try
        {
            if (t.IsOpen)
            {
                await HardResetAsync(t).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is DeviceException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Couldn't reset the board while leaving");
        }

        CloseQuietly(t);
    }

    private void CloseQuietly(IRomTransport t)
    {
        try
        {
            t.Close();
        }
        catch (Exception ex) when (ex is DeviceException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Closing the port failed");
        }
        finally
        {
            t.Dispose();
        }
    }

    private Task DelayAsync(int milliseconds, CancellationToken ct)
    {
        var ms = milliseconds * Options.TimeScale;
        return ms < 1 ? Task.CompletedTask : Task.Delay(TimeSpan.FromMilliseconds(ms), ct);
    }
}
