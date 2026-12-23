using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Firmware.Flashing;
using JoyConEsp.Companion.Firmware.Tests.Fakes;

namespace JoyConEsp.Companion.Firmware.Tests;

public class ChipDetectionTests
{
    // eFuse words consistent with esptool's ESP32ROM decoding.
    internal const uint D0wdV3Word3 = (1u << 9) | (1u << 15); // pkg 1 (D0WD), rev bit0
    internal const uint D0wdV3Word5 = (1u << 20) | (1u << 24); // rev bit1, minor 1
    internal const uint ApbRev3 = 1u << 31; // rev bit2

    [Theory]
    [InlineData(0x00F01D83u, ChipFamily.Esp32)]
    [InlineData(0xFFF0C101u, ChipFamily.Esp8266)]
    [InlineData(0x000007C6u, ChipFamily.Esp32S2)]
    [InlineData(0x00000009u, ChipFamily.Esp32S3)]
    [InlineData(0x6921506Fu, ChipFamily.Esp32C3)]
    [InlineData(0x1B31506Fu, ChipFamily.Esp32C3)]
    [InlineData(0x4881606Fu, ChipFamily.Esp32C3)]
    [InlineData(0x4361606Fu, ChipFamily.Esp32C3)]
    [InlineData(0x6F51306Fu, ChipFamily.Esp32C2)]
    [InlineData(0x7C41A06Fu, ChipFamily.Esp32C2)]
    [InlineData(0x2CE0806Fu, ChipFamily.Esp32C6)]
    [InlineData(0xD7B73E80u, ChipFamily.Esp32H2)]
    [InlineData(0x12345678u, ChipFamily.Unknown)]
    public void MapsMagicValues(uint magic, ChipFamily family) => Assert.Equal(family, EspChips.FromMagic(magic));

    [Theory]
    [InlineData(2u, ChipFamily.Esp32S2)]
    [InlineData(5u, ChipFamily.Esp32C3)]
    [InlineData(9u, ChipFamily.Esp32S3)]
    [InlineData(12u, ChipFamily.Esp32C2)]
    [InlineData(13u, ChipFamily.Esp32C6)]
    [InlineData(16u, ChipFamily.Esp32H2)]
    [InlineData(18u, ChipFamily.Esp32P4)]
    [InlineData(20u, ChipFamily.Esp32C61)]
    [InlineData(23u, ChipFamily.Esp32C5)]
    [InlineData(99u, ChipFamily.Unknown)]
    public void MapsSecurityInfoChipIds(uint id, ChipFamily family) => Assert.Equal(family, EspChips.FromSecurityInfoChipId(id));

    [Fact]
    public void DecodesMacLikeEsptool()
    {
        // esptool: struct.pack(">II", word2, word1)[2:8]; bits 16..23 of word2 are the CRC.
        Assert.Equal("24:0A:C4:12:34:56", Esp32Efuse.FormatMac(0xC4123456, 0x9A00240A));
    }

    [Theory]
    [InlineData(D0wdV3Word3, D0wdV3Word5, ApbRev3, "ESP32-D0WD-V3 (revision v3.1)")]
    [InlineData(1u << 15, 0u, 0u, "ESP32-D0WDQ6 (revision v1.0)")]
    [InlineData((1u << 15) | 1u, 0u, 0u, "ESP32-S0WDQ6 (revision v1.0)")]
    [InlineData((1u << 9) | (1u << 15), 1u << 20, 0u, "ESP32-D0WD (revision v2.0)")]
    [InlineData(5u << 9, 0u, 0u, "ESP32-PICO-D4 (revision v0.0)")]
    [InlineData((5u << 9) | (1u << 15), 1u << 20, ApbRev3, "ESP32-PICO-V3 (revision v3.0)")]
    [InlineData(4u << 9, 0u, 0u, "ESP32-U4WDH (revision v0.0)")]
    [InlineData(2u << 9, 0u, 0u, "ESP32-D2WD (revision v0.0)")]
    [InlineData((6u << 9) | (1u << 2), 0u, 0u, "unknown ESP32 (revision v0.0)")] // pkg 14
    [InlineData((7u << 9) | (1u << 15), (1u << 20) | (3u << 24), ApbRev3, "ESP32-D0WDR2-V3 (revision v3.3)")]
    public void DescribesEsp32Variants(uint word3, uint word5, uint apb, string expected) =>
        Assert.Equal(expected, Esp32Efuse.GetDescription(word3, word5, apb));

    [Fact]
    public void DetectsBluetoothDisabledFuse()
    {
        Assert.True(Esp32Efuse.IsBluetoothDisabled(1u << 1));
        Assert.False(Esp32Efuse.IsBluetoothDisabled(D0wdV3Word3));
    }

    [Theory]
    [InlineData(0x1640EFu, 4L << 20)]
    [InlineData(0x1540C8u, 2L << 20)]
    [InlineData(0x184020u, 16L << 20)]
    [InlineData(0x3640A1u, 4L << 20)]
    [InlineData(0xFF40EFu, null)]
    public void DecodesFlashSize(uint jedec, long? expected) => Assert.Equal(expected, EspChips.FlashSizeFromJedecId(jedec));

    [Fact]
    public async Task DetectChipAsyncReadsEsp32Details()
    {
        var rom = FlasherTests.NewEsp32();
        var flasher = FlasherTests.NewFlasher(rom);

        var chip = await flasher.DetectChipAsync("COM9", CancellationToken.None);

        Assert.Equal(ChipFamily.Esp32, chip.Family);
        Assert.True(chip.HasBluetoothClassic);
        Assert.Equal("ESP32-D0WD-V3 (revision v3.1)", chip.Description);
        Assert.Equal("24:0A:C4:12:34:56", chip.MacAddress);
        Assert.Equal(4L << 20, chip.FlashSize);
        Assert.False(rom.IsOpen);
        Assert.Equal(1, rom.AppBoots); // reset back into the firmware
        Assert.Empty(rom.Errors);
    }

    [Theory]
    [InlineData(0x00000009u, ChipFamily.Esp32S3, "ESP32-S3")]
    [InlineData(0x6921506Fu, ChipFamily.Esp32C3, "ESP32-C3")]
    [InlineData(0xFFF0C101u, ChipFamily.Esp8266, "ESP8266")]
    public async Task DetectChipAsyncReportsOtherFamilies(uint magic, ChipFamily family, string description)
    {
        var rom = FlasherTests.NewEsp32();
        rom.Magic = magic;
        var chip = await FlasherTests.NewFlasher(rom).DetectChipAsync("COM9", CancellationToken.None);
        Assert.Equal(family, chip.Family);
        Assert.Equal(description, chip.Description);
        Assert.False(chip.HasBluetoothClassic);
        Assert.Null(chip.MacAddress);
    }

    [Fact]
    public async Task UnknownMagicFallsBackToSecurityInfo()
    {
        var rom = FlasherTests.NewEsp32();
        rom.Magic = 0xDEADBEEF;
        rom.SecurityInfoChipId = 13;
        var chip = await FlasherTests.NewFlasher(rom).DetectChipAsync("COM9", CancellationToken.None);
        Assert.Equal(ChipFamily.Esp32C6, chip.Family);
        Assert.Contains(RomCommand.GetSecurityInfo, rom.Commands);
    }

    [Fact]
    public async Task UnknownChipWithoutSecurityInfoIsUnknown()
    {
        var rom = FlasherTests.NewEsp32();
        rom.Magic = 0xDEADBEEF;
        var chip = await FlasherTests.NewFlasher(rom).DetectChipAsync("COM9", CancellationToken.None);
        Assert.Equal(ChipFamily.Unknown, chip.Family);
        Assert.Contains("DEADBEEF", chip.Description, StringComparison.Ordinal);
    }
}
