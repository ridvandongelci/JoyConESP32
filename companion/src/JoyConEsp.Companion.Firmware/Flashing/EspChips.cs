using System.Globalization;
using JoyConEsp.Companion.Device;

namespace JoyConEsp.Companion.Firmware.Flashing;

/// <summary>Identifies Espressif chips from what the ROM loader reports (values as in esptool).</summary>
public static class EspChips
{
    /// <summary>Register whose value differs per chip family ("chip detect magic").</summary>
    public const uint ChipDetectMagicRegister = 0x40001000;

    /// <summary>Maps the magic register value to a family; <see cref="ChipFamily.Unknown"/> if unrecognised.</summary>
    public static ChipFamily FromMagic(uint magic) => magic switch
    {
        0x00F01D83 => ChipFamily.Esp32,
        0xFFF0C101 => ChipFamily.Esp8266,
        0x000007C6 => ChipFamily.Esp32S2,
        0x00000009 => ChipFamily.Esp32S3,
        0x6921506F or 0x1B31506F or 0x4881606F or 0x4361606F => ChipFamily.Esp32C3,
        0x6F51306F or 0x7C41A06F => ChipFamily.Esp32C2,
        0x2CE0806F => ChipFamily.Esp32C6,
        0xD7B73E80 => ChipFamily.Esp32H2,
        _ => ChipFamily.Unknown,
    };

    /// <summary>Maps the chip id in GET_SECURITY_INFO (newer chips) to a family.</summary>
    public static ChipFamily FromSecurityInfoChipId(uint chipId) => chipId switch
    {
        2 => ChipFamily.Esp32S2,
        5 => ChipFamily.Esp32C3,
        9 => ChipFamily.Esp32S3,
        12 => ChipFamily.Esp32C2,
        13 => ChipFamily.Esp32C6,
        16 => ChipFamily.Esp32H2,
        18 => ChipFamily.Esp32P4,
        20 => ChipFamily.Esp32C61,
        23 => ChipFamily.Esp32C5,
        _ => ChipFamily.Unknown,
    };

    /// <summary>Marketing name of a family ("ESP32-S3").</summary>
    public static string FamilyName(ChipFamily family) => family switch
    {
        ChipFamily.Esp32 => "ESP32",
        ChipFamily.Esp32S2 => "ESP32-S2",
        ChipFamily.Esp32S3 => "ESP32-S3",
        ChipFamily.Esp32C2 => "ESP32-C2",
        ChipFamily.Esp32C3 => "ESP32-C3",
        ChipFamily.Esp32C5 => "ESP32-C5",
        ChipFamily.Esp32C6 => "ESP32-C6",
        ChipFamily.Esp32C61 => "ESP32-C61",
        ChipFamily.Esp32H2 => "ESP32-H2",
        ChipFamily.Esp32P4 => "ESP32-P4",
        ChipFamily.Esp8266 => "ESP8266",
        _ => "Unknown chip",
    };

    /// <summary>
    /// Flash size in bytes from a JEDEC id as read with command 0x9F (manufacturer in the low
    /// byte, capacity code in bits 16..23), or null if the code is unknown.
    /// </summary>
    public static long? FlashSizeFromJedecId(uint jedecId)
    {
        var code = (int)((jedecId >> 16) & 0xFF);
        return code switch
        {
            >= 0x10 and <= 0x1A => 1L << code,
            >= 0x32 and <= 0x3A => 1L << (code - 0x20),
            0x20 => 64L << 20,
            0x21 => 128L << 20,
            _ => null,
        };
    }

    /// <summary>"4 MB", "512 KB".</summary>
    public static string FormatSize(long bytes) => bytes >= 1 << 20 && bytes % (1 << 20) == 0
        ? string.Create(CultureInfo.InvariantCulture, $"{bytes >> 20} MB")
        : string.Create(CultureInfo.InvariantCulture, $"{bytes >> 10} KB");
}

/// <summary>Decodes the original ESP32's eFuse block 0 (as esptool's ESP32ROM does).</summary>
public static class Esp32Efuse
{
    /// <summary>Base address of the eFuse read registers; word n is at base + 4n.</summary>
    public const uint ReadRegisterBase = 0x3FF5A000;

    /// <summary>APB_CTRL_DATE register; bit 31 is part of the chip revision.</summary>
    public const uint ApbCtlDateRegister = 0x3FF66000 + 0x7C;

    /// <summary>Address of eFuse word <paramref name="n"/>.</summary>
    public static uint WordAddress(int n) => ReadRegisterBase + (uint)(4 * n);

    /// <summary>The factory Wi-Fi MAC from words 1 and 2: "AA:BB:CC:DD:EE:FF".</summary>
    public static string FormatMac(uint word1, uint word2)
    {
        // esptool: struct.pack(">II", word2, word1)[2:8]
        ReadOnlySpan<byte> mac =
        [
            (byte)(word2 >> 8), (byte)word2,
            (byte)(word1 >> 24), (byte)(word1 >> 16), (byte)(word1 >> 8), (byte)word1,
        ];
        return string.Join(':', mac.ToArray().Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
    }

    /// <summary>Package version (chip variant) from word 3.</summary>
    public static int GetPackageVersion(uint word3) => (int)(((word3 >> 9) & 0x07) + (((word3 >> 2) & 0x1) << 3));

    /// <summary>Minor chip revision from word 5.</summary>
    public static int GetMinorRevision(uint word5) => (int)((word5 >> 24) & 0x3);

    /// <summary>Major chip revision (0..3) from words 3, 5 and APB_CTRL_DATE.</summary>
    public static int GetMajorRevision(uint word3, uint word5, uint apbCtlDate)
    {
        var bit0 = (word3 >> 15) & 0x1;
        var bit1 = (word5 >> 20) & 0x1;
        var bit2 = (apbCtlDate >> 31) & 0x1;
        return ((bit2 << 2) | (bit1 << 1) | bit0) switch
        {
            1 => 1,
            3 => 2,
            7 => 3,
            _ => 0,
        };
    }

    /// <summary>True when the eFuse disables Bluetooth (such a chip can't act as a controller).</summary>
    public static bool IsBluetoothDisabled(uint word3) => (word3 & (1 << 1)) != 0;

    /// <summary>True for single-core variants (APP CPU disabled).</summary>
    public static bool IsSingleCore(uint word3) => (word3 & 1) != 0;

    /// <summary>"ESP32-D0WD-V3 (revision v3.1)".</summary>
    public static string GetDescription(uint word3, uint word5, uint apbCtlDate)
    {
        var pkg = GetPackageVersion(word3);
        var major = GetMajorRevision(word3, word5, apbCtlDate);
        var minor = GetMinorRevision(word5);
        var rev3 = major == 3;
        var singleCore = IsSingleCore(word3);
        var name = pkg switch
        {
            0 => singleCore ? "ESP32-S0WDQ6" : "ESP32-D0WDQ6",
            1 => singleCore ? "ESP32-S0WD" : "ESP32-D0WD",
            2 => "ESP32-D2WD",
            4 => "ESP32-U4WDH",
            5 => rev3 ? "ESP32-PICO-V3" : "ESP32-PICO-D4",
            6 => "ESP32-PICO-V3-02",
            7 => "ESP32-D0WDR2-V3",
            _ => "unknown ESP32",
        };

        if (name.StartsWith("ESP32-D0WD", StringComparison.Ordinal) && rev3 && !name.EndsWith("-V3", StringComparison.Ordinal))
        {
            name += "-V3";
        }

        return string.Create(CultureInfo.InvariantCulture, $"{name} (revision v{major}.{minor})");
    }
}
