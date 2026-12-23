namespace JoyConEsp.Companion.Firmware.Flashing;

/// <summary>Tuning for <see cref="EspRomFlasher"/>. The defaults match esptool's behaviour.</summary>
public sealed class EspRomFlasherOptions
{
    /// <summary>The ROM loader's power-on baud rate.</summary>
    public const int RomBaudRate = 115200;

    /// <summary>
    /// Baud rate to switch to for writing. 460800 is about four times faster than 115200.
    /// If it fails, the flasher automatically falls back to 115200. Set to 115200 to never switch.
    /// </summary>
    public int TargetBaudRate { get; set; } = 460800;

    /// <summary>How many times to cycle through all reset strategies before giving up.</summary>
    public int ConnectRounds { get; set; } = 2;

    /// <summary>SYNC attempts after each reset.</summary>
    public int SyncAttemptsPerReset { get; set; } = 7;

    /// <summary>Also try the reset sequence for Espressif's built-in USB-JTAG-serial (VID 0x303A). Harmless for other bridges.</summary>
    public bool TryUsbJtagSerialReset { get; set; } = true;

    /// <summary>Retry the whole flash at 115200 baud if it fails at <see cref="TargetBaudRate"/>.</summary>
    public bool FallBackToRomBaudRate { get; set; } = true;

    /// <summary>Multiplies every delay and timeout. 1.0 in production; tests use a small value.</summary>
    public double TimeScale { get; set; } = 1.0;
}
