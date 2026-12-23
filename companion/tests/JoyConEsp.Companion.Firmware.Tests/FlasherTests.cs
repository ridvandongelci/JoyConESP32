using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Firmware.Flashing;
using JoyConEsp.Companion.Firmware.Tests.Fakes;

namespace JoyConEsp.Companion.Firmware.Tests;

public class FlasherTests
{
    private static readonly Lazy<FirmwarePackage> Package = new(() =>
    {
        using var key = TestPackages.NewKey();
        var bytes = TestPackages.Build(key, appSize: 200_000);
        return TestPackages.Reader(TestPackages.Trust(key)).Read(new MemoryStream(bytes), "test.jcfw");
    });

    internal static FakeEspRom NewEsp32()
    {
        var rom = new FakeEspRom();
        rom.Registers[Esp32Efuse.WordAddress(1)] = 0xC4123456;
        rom.Registers[Esp32Efuse.WordAddress(2)] = 0x9A00240A;
        rom.Registers[Esp32Efuse.WordAddress(3)] = ChipDetectionTests.D0wdV3Word3;
        rom.Registers[Esp32Efuse.WordAddress(5)] = ChipDetectionTests.D0wdV3Word5;
        rom.Registers[Esp32Efuse.ApbCtlDateRegister] = ChipDetectionTests.ApbRev3;
        return rom;
    }

    internal static EspRomFlasher NewFlasher(FakeEspRom rom, int targetBaud = 115200, Action<EspRomFlasherOptions>? configure = null)
    {
        var options = new EspRomFlasherOptions { TargetBaudRate = targetBaud, TimeScale = 0.02 };
        configure?.Invoke(options);
        return new EspRomFlasher(rom, null, options);
    }

    private static void AssertFlashMatches(FakeEspRom rom, FirmwarePackage package)
    {
        foreach (var image in package.Images)
        {
            Assert.True(rom.Flash.AsSpan((int)image.Offset, image.Data.Length).SequenceEqual(image.Data), $"{image.Name} differs");
        }

        // Nothing written outside the images (erase rounds to 4 KiB sectors and is 0xFF anyway).
        var written = new bool[rom.Flash.Length];
        foreach (var image in package.Images)
        {
            Array.Fill(written, true, (int)image.Offset, image.Data.Length);
        }

        for (var i = 0; i < rom.Flash.Length; i++)
        {
            if (!written[i] && rom.Flash[i] != 0xFF)
            {
                Assert.Fail($"Unexpected data at 0x{i:X}");
            }
        }
    }

    /// <summary>
    /// Regression: compressed (FLASH_DEFL) writes made the real ESP32 ROM put a stale copy of the bootloader over
    /// NVS (0x9000+) right after the partition table, wiping the Switch pairing and stored amiibo even though
    /// every image verified. The fake ROM reproduces that bug, so this fails if compressed writes come back.
    /// </summary>
    [Fact]
    public async Task FlashPreservesDataOutsideTheImages()
    {
        var rom = NewEsp32();
        var nvs = TestPackages.FakeImage(0x7000, 42); // NVS (0x9000–0xEFFF) and phy_init (0xF000)
        nvs.CopyTo(rom.Flash, 0x9000);
        var tail = TestPackages.FakeImage(0x1000, 43); // past the app (e.g. a SPIFFS/OTA data partition)
        var tailOffset = 0x10000 + ((200_000 + 0xFFF) & ~0xFFF);
        tail.CopyTo(rom.Flash, tailOffset);

        await NewFlasher(rom).FlashAsync("COM9", Package.Value, null, CancellationToken.None);

        Assert.Empty(rom.Errors);
        Assert.All(Package.Value.Images, image => Assert.True(rom.Flash.AsSpan((int)image.Offset, image.Data.Length).SequenceEqual(image.Data), image.Name));
        Assert.True(rom.Flash.AsSpan(0x9000, nvs.Length).SequenceEqual(nvs), "NVS/phy_init was modified");
        Assert.True(rom.Flash.AsSpan(tailOffset, tail.Length).SequenceEqual(tail), "data after the app was modified");
    }

    [Fact]
    public async Task FlashesAllImagesAndVerifies()
    {
        var rom = NewEsp32();
        var progress = new SyncProgress<FlashProgress>();

        await NewFlasher(rom).FlashAsync("COM9", Package.Value, progress, CancellationToken.None);

        Assert.Empty(rom.Errors);
        AssertFlashMatches(rom, Package.Value);
        Assert.Equal(4u << 20, rom.SetParamsTotalSize);
        Assert.Equal(3, rom.Commands.Count(c => c == RomCommand.FlashBegin));
        Assert.DoesNotContain(RomCommand.FlashDeflBegin, rom.Commands); // see FlashPreservesDataOutsideTheImages
        Assert.Equal(3, rom.Commands.Count(c => c == RomCommand.SpiFlashMd5));
        Assert.DoesNotContain(RomCommand.ChangeBaudRate, rom.Commands);
        Assert.True(rom.Commands.IndexOf(RomCommand.SpiAttach) < rom.Commands.IndexOf(RomCommand.SpiSetParams));
        Assert.True(rom.Commands.IndexOf(RomCommand.SpiSetParams) < rom.Commands.IndexOf(RomCommand.FlashBegin));
        Assert.False(rom.FlashEndReceived); // esptool doesn't send FLASH_END to the ROM either
        Assert.False(rom.IsOpen);
        Assert.Equal(1, rom.BootloaderEntries);
        Assert.Equal(1, rom.AppBoots); // hard reset into the new firmware

        // Progress: monotonic, every stage in order, ends at 100 % Done.
        var fractions = progress.Reports.Select(p => p.Fraction).ToList();
        Assert.Equal(fractions.Order(), fractions);
        Assert.Equal(FlashStage.Done, progress.Reports[^1].Stage);
        Assert.Equal(1.0, progress.Reports[^1].Fraction);
        var stages = progress.Reports.Select(p => p.Stage).Distinct().ToList();
        Assert.Equal(
            [FlashStage.Preparing, FlashStage.ResettingIntoBootloader, FlashStage.Syncing, FlashStage.DetectingChip, FlashStage.Erasing, FlashStage.Writing, FlashStage.Verifying, FlashStage.Restarting, FlashStage.Done],
            stages);
        Assert.Contains(progress.Reports, p => p.Message.StartsWith("Writing firmware… ", StringComparison.Ordinal) && p.Message.EndsWith('%'));
        Assert.Equal(Package.Value.TotalBytes, progress.Reports.Where(p => p.Stage == FlashStage.Verifying).Max(p => p.BytesDone));
    }

    [Fact]
    public async Task SwitchesToHighBaudRate()
    {
        var rom = NewEsp32();
        await NewFlasher(rom, 460800).FlashAsync("COM9", Package.Value, null, CancellationToken.None);

        Assert.Empty(rom.Errors);
        Assert.Contains(RomCommand.ChangeBaudRate, rom.Commands);
        Assert.Contains(460800, rom.ChipBaudHistory);
        Assert.Equal(1, rom.BootloaderEntries);
        AssertFlashMatches(rom, Package.Value);
    }

    [Fact]
    public async Task FallsBackTo115200WhenHighBaudDoesNotWork()
    {
        var rom = NewEsp32();
        rom.FailAtHighBaud = true;
        var progress = new SyncProgress<FlashProgress>();

        await NewFlasher(rom, 460800).FlashAsync("COM9", Package.Value, progress, CancellationToken.None);

        Assert.Empty(rom.Errors);
        Assert.Equal(2, rom.BootloaderEntries); // reconnected at 115200
        AssertFlashMatches(rom, Package.Value);
        Assert.Contains(progress.Reports, p => p.Message.Contains("normal speed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FallsBackWhenBaudChangeIsRejected()
    {
        var rom = NewEsp32();
        rom.RejectBaudChange = true;
        await NewFlasher(rom, 921600).FlashAsync("COM9", Package.Value, null, CancellationToken.None);
        Assert.Empty(rom.Errors);
        AssertFlashMatches(rom, Package.Value);
    }

    [Fact]
    public async Task RetriesWholeFlashAt115200AfterErrorAtHighBaud()
    {
        var rom = NewEsp32();
        rom.ErrorOnDataSeq = 5;
        rom.InjectedErrorCode = 0x07;
        rom.InjectOnlyAtHighBaud = true;
        rom.InjectedErrorTimes = 100;

        await NewFlasher(rom, 460800).FlashAsync("COM9", Package.Value, null, CancellationToken.None);

        Assert.Equal(2, rom.BootloaderEntries);
        Assert.Equal(115200, rom.ChipBaudHistory[^1]);
        AssertFlashMatches(rom, Package.Value);
    }

    [Fact]
    public async Task StatusErrorFailsWithFriendlyMessage()
    {
        var rom = NewEsp32();
        rom.ErrorOnDataSeq = 3;
        rom.InjectedErrorCode = 0x08;

        var ex = await Assert.ThrowsAsync<DeviceException>(() => NewFlasher(rom).FlashAsync("COM9", Package.Value, null, CancellationToken.None));

        Assert.Equal(DeviceErrorKind.FlashWriteFailed, ex.Kind);
        Assert.Contains("writing to the flash chip failed", ex.Message, StringComparison.Ordinal);
        Assert.False(rom.IsOpen);
    }

    [Fact]
    public async Task ChecksumErrorReportedByRomFails()
    {
        var rom = NewEsp32();
        rom.ErrorOnDataSeq = 0;
        rom.InjectedErrorCode = 0x07;

        var ex = await Assert.ThrowsAsync<DeviceException>(() => NewFlasher(rom).FlashAsync("COM9", Package.Value, null, CancellationToken.None));
        Assert.Equal(DeviceErrorKind.FlashWriteFailed, ex.Kind);
        Assert.Contains("checksum", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoSyncAsksUserToHoldBoot()
    {
        var rom = NewEsp32();
        rom.AutoResetWired = false; // resets don't reach the chip, and it runs its firmware

        var ex = await Assert.ThrowsAsync<DeviceException>(() => NewFlasher(rom).FlashAsync("COM9", Package.Value, null, CancellationToken.None));

        Assert.Equal(DeviceErrorKind.BootloaderNoSync, ex.Kind);
        Assert.Contains("BOOT", ex.Message, StringComparison.Ordinal);
        Assert.Contains("EN/RESET", ex.Message, StringComparison.Ordinal);
        Assert.False(rom.IsOpen);
        Assert.True(rom.Commands.Count == 0);
    }

    [Fact]
    public async Task WorksWhenUserEnteredBootloaderManually()
    {
        var rom = NewEsp32();
        rom.AutoResetWired = false;
        rom.InBootloader = true;
        rom.IgnoreSyncsAfterReset = 0;

        await NewFlasher(rom).FlashAsync("COM9", Package.Value, null, CancellationToken.None);
        AssertFlashMatches(rom, Package.Value);
    }

    [Fact]
    public async Task SyncRetriesUntilRomAnswers()
    {
        var rom = NewEsp32();
        rom.IgnoreSyncsAfterReset = 3;
        await NewFlasher(rom).FlashAsync("COM9", Package.Value, null, CancellationToken.None);
        AssertFlashMatches(rom, Package.Value);
    }

    [Fact]
    public async Task Md5MismatchFailsVerification()
    {
        var rom = NewEsp32();
        rom.CorruptMd5 = true;

        var ex = await Assert.ThrowsAsync<DeviceException>(() => NewFlasher(rom).FlashAsync("COM9", Package.Value, null, CancellationToken.None));

        Assert.Equal(DeviceErrorKind.VerifyFailed, ex.Kind);
        Assert.False(rom.IsOpen);
        Assert.Equal(1, rom.AppBoots); // left via a reset
    }

    [Fact]
    public async Task Md5MismatchAtHighBaudRetriesThenFails()
    {
        var rom = NewEsp32();
        rom.CorruptMd5 = true;

        var ex = await Assert.ThrowsAsync<DeviceException>(() => NewFlasher(rom, 460800).FlashAsync("COM9", Package.Value, null, CancellationToken.None));

        Assert.Equal(DeviceErrorKind.VerifyFailed, ex.Kind);
        Assert.Equal(2, rom.BootloaderEntries);
    }

    [Fact]
    public async Task TimeoutWhenBoardStopsResponding()
    {
        var rom = NewEsp32();
        rom.StopRespondingAfter = 30;

        var ex = await Assert.ThrowsAsync<DeviceException>(() => NewFlasher(rom).FlashAsync("COM9", Package.Value, null, CancellationToken.None));

        Assert.Equal(DeviceErrorKind.Timeout, ex.Kind);
        Assert.False(rom.IsOpen);
    }

    [Fact]
    public async Task CancellationLeavesPortClosed()
    {
        var rom = NewEsp32();
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress<FlashProgress>(p =>
        {
            if (p.Stage == FlashStage.Writing && p.Fraction > 0.3)
            {
                cts.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NewFlasher(rom).FlashAsync("COM9", Package.Value, progress, cts.Token));

        Assert.False(rom.IsOpen);
        Assert.Equal(1, rom.AppBoots); // DTR/RTS released with a reset
    }

    [Fact]
    public async Task RefusesChipsWithoutBluetoothClassic()
    {
        var rom = NewEsp32();
        rom.Magic = 0x00000009; // ESP32-S3

        var ex = await Assert.ThrowsAsync<DeviceException>(() => NewFlasher(rom).FlashAsync("COM9", Package.Value, null, CancellationToken.None));

        Assert.Equal(DeviceErrorKind.WrongChip, ex.Kind);
        Assert.Contains("ESP32-S3", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(RomCommand.FlashBegin, rom.Commands);
        Assert.All(rom.Flash, b => Assert.Equal(0xFF, b));
    }

    [Fact]
    public async Task RefusesEsp32WithBluetoothDisabled()
    {
        var rom = NewEsp32();
        rom.Registers[Esp32Efuse.WordAddress(3)] |= 1u << 1;

        var ex = await Assert.ThrowsAsync<DeviceException>(() => NewFlasher(rom).FlashAsync("COM9", Package.Value, null, CancellationToken.None));
        Assert.Equal(DeviceErrorKind.WrongChip, ex.Kind);
    }

    [Fact]
    public async Task RefusesFlashSmallerThanPackage()
    {
        var rom = NewEsp32();
        rom.FlashJedecId = 0x1540EF; // 2 MB

        var ex = await Assert.ThrowsAsync<DeviceException>(() => NewFlasher(rom).FlashAsync("COM9", Package.Value, null, CancellationToken.None));
        Assert.Equal(DeviceErrorKind.FlashWriteFailed, ex.Kind);
        Assert.Contains("2 MB", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PortErrorsPropagate()
    {
        var rom = NewEsp32();
        rom.OpenThrows = true;
        var ex = await Assert.ThrowsAsync<DeviceException>(() => NewFlasher(rom).FlashAsync("COM9", Package.Value, null, CancellationToken.None));
        Assert.Equal(DeviceErrorKind.PortBusy, ex.Kind);
    }

    [Fact]
    public async Task FlashesHighlyCompressibleImage()
    {
        // A mostly-0xFF image: tiny compressed blocks that expand a lot (timeout scaling path).
        using var key = TestPackages.NewKey();
        var (m, files) = TestPackages.Sample(appSize: 1_000_000);
        Array.Fill(files["joycon_esp.bin"], (byte)0xFF, 1000, 990_000);
        using var ms = new MemoryStream();
        Packaging.FirmwarePackageWriter.Write(ms, m, files, key);
        var package = TestPackages.Reader(TestPackages.Trust(key)).Read(new MemoryStream(ms.ToArray()), "x.jcfw");
        var rom = NewEsp32();

        await NewFlasher(rom).FlashAsync("COM9", package, null, CancellationToken.None);

        Assert.Empty(rom.Errors);
        AssertFlashMatches(rom, package);
    }
}
