using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Firmware;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.App.Services;

/// <summary>Plain-language explanations for device and firmware problems (no jargon).</summary>
public static class HelpText
{
    public static string ForError(DeviceErrorKind kind) => kind switch
    {
        DeviceErrorKind.PortNotFound => "The board isn't plugged in any more. Plug it back in and try again.",
        DeviceErrorKind.PortBusy => "Another program is using the board's port. Close Arduino IDE, PlatformIO, a serial monitor or any other app that talks to the board, then try again.",
        DeviceErrorKind.AccessDenied => "Windows refused access to the port. Close other programs that use the board, or unplug it and plug it back in.",
        DeviceErrorKind.DriverProblem => "Windows has a driver problem with this USB device. Install the USB driver for your board (see the links below), then unplug and replug it.",
        DeviceErrorKind.Timeout => "The board stopped answering. Try a different USB cable or port, then try again.",
        DeviceErrorKind.Disconnected => "The board was disconnected. Check the cable and try again.",
        DeviceErrorKind.ProtocolMismatch => "The firmware on the board is too new or too old for this app. Update the firmware (or the app) to fix this.",
        DeviceErrorKind.Rejected => "The board refused the request.",
        DeviceErrorKind.BootloaderNoSync => "The board didn't enter install mode by itself. Hold the BOOT button on the board, press and release EN (or RESET), keep holding BOOT for a second, then click Retry.",
        DeviceErrorKind.WrongChip => "This board's chip doesn't have Bluetooth Classic, which the Switch needs. Use an original ESP32 (ESP32-WROOM-32, ESP32-DevKitC and similar).",
        DeviceErrorKind.FlashWriteFailed => "Writing to the board failed part-way. Nothing is broken: try again, ideally with a different USB cable or port.",
        DeviceErrorKind.VerifyFailed => "The check after writing found differences. Use a shorter or better USB cable, plug straight into the PC (not a hub) and try again.",
        _ => "Something went wrong talking to the board. Unplug it, plug it back in and try again.",
    };

    public static string ForReject(FirmwareRejectReason reason) => reason switch
    {
        FirmwareRejectReason.UntrustedKey => "This firmware isn't signed by the ESPCon project, so it was refused to keep your board safe. Only install firmware from the official releases.",
        FirmwareRejectReason.BadSignature or FirmwareRejectReason.HashMismatch => "This firmware file has been changed or is damaged, so it was refused. Download it again from the official releases.",
        FirmwareRejectReason.Malformed => "This isn't a valid ESPCon firmware package (.jcfw).",
        FirmwareRejectReason.WrongChip => "This firmware is for a different chip.",
        FirmwareRejectReason.AppTooOld => "This firmware needs a newer version of the app. Update the app first (Settings → Updates).",
        FirmwareRejectReason.ProtocolUnsupported => "This firmware uses a protocol this app doesn't understand. Update the app first.",
        FirmwareRejectReason.TooLarge => "The firmware file is too large.",
        FirmwareRejectReason.DownloadFailed => "The download failed. Check your internet connection and try again; the firmware that came with the app still works offline.",
        _ => "The firmware package was refused.",
    };

    public static string StageText(FlashStage stage) => stage switch
    {
        FlashStage.Preparing => "Getting ready…",
        FlashStage.ResettingIntoBootloader => "Restarting the board into install mode…",
        FlashStage.Syncing => "Connecting to the board…",
        FlashStage.DetectingChip => "Checking the chip…",
        FlashStage.ChangingBaudRate => "Speeding up the connection…",
        FlashStage.Erasing => "Erasing the old firmware…",
        FlashStage.Writing => "Writing the new firmware…",
        FlashStage.Verifying => "Checking what was written…",
        FlashStage.Restarting => "Restarting the board…",
        FlashStage.WaitingForFirmware => "Waiting for the new firmware to start…",
        FlashStage.Done => "Done",
        _ => stage.ToString(),
    };

    public static string BluetoothText(BluetoothState state, DeviceStatusFlags flags, int? player, bool setUp = true)
    {
        if ((flags & DeviceStatusFlags.ReconnectPaused) != 0)
            return "Switch is asleep";
        return state switch
        {
            BluetoothState.Starting => "Starting Bluetooth…",
            BluetoothState.Pairing => "Waiting to pair — open Change Grip/Order on the Switch",
            BluetoothState.Reconnecting => "Looking for your Switch (it must be awake)",
            BluetoothState.Connected when !setUp => "Linked to the Switch, waiting for it to set the controller up",
            BluetoothState.Connected => player is int p ? $"Connected to the Switch · Player {p}" : "Connected to the Switch",
            BluetoothState.Off => "Disconnected — press Connect to use it again",
            _ => state.ToString(),
        };
    }

    public static string InputModeText(byte mode) => mode switch
    {
        0x30 => "In game",
        0x31 => "Reading amiibo",
        0x3F => "Menu",
        _ => "Not started",
    };

    public static string ControllerName(ControllerType type) => type switch
    {
        ControllerType.Pro => "Pro Controller",
        ControllerType.LeftJoyCon => "Joy-Con (L)",
        ControllerType.RightJoyCon => "Joy-Con (R)",
        _ => type.ToString(),
    };

    public static string BridgeName(UsbBridgeKind kind) => kind switch
    {
        UsbBridgeKind.Ch9102 => "WCH CH9102",
        UsbBridgeKind.Ch340 => "WCH CH340",
        UsbBridgeKind.Cp210x => "Silicon Labs CP210x",
        UsbBridgeKind.Ftdi => "FTDI",
        UsbBridgeKind.EspressifUsbJtag => "Espressif USB (built-in)",
        _ => "Unknown USB adapter",
    };

    public static string? DriverUrl(UsbBridgeKind kind) => kind switch
    {
        UsbBridgeKind.Ch9102 or UsbBridgeKind.Ch340 => Infrastructure.AppInfo.WchDriverUrl,
        UsbBridgeKind.Cp210x => Infrastructure.AppInfo.SiliconLabsDriverUrl,
        UsbBridgeKind.Ftdi => Infrastructure.AppInfo.FtdiDriverUrl,
        _ => null,
    };

    public static string ChipName(ChipFamily family) => family switch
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
        _ => "an unknown chip",
    };

    /// <summary>Friendly message for any exception from a service call.</summary>
    public static string ForException(Exception ex) => ex switch
    {
        UserFacingException u => u.Message,
        ProRequiredException p => p.Message,
        Firmware.Licensing.LicenceServerException l => l.Message,
        DeviceException d when d.Kind == DeviceErrorKind.Rejected && d.AckStatus == 4 => "There's nothing to act on (for example, no amiibo is loaded on the board).",
        DeviceException d when d.Kind == DeviceErrorKind.Rejected && d.AckStatus == 2 => "The board rejected the data (for example a decrypted amiibo dump).",
        DeviceException d when d.Kind == DeviceErrorKind.Rejected && d.AckStatus == 5 => "Your board's firmware doesn't support this. Update the firmware.",
        DeviceException d => HelpText.ForError(d.Kind),
        FirmwarePackageException f => ForReject(f.Reason),
        OperationCanceledException => "Cancelled.",
        UnauthorizedAccessException => "Windows denied access to the file or folder.",
        IOException io => "A file couldn't be read or written: " + io.Message,
        _ => ex.Message,
    };
}

/// <summary>An error whose message is written for the user.</summary>
public sealed class UserFacingException(string message, Exception? inner = null) : Exception(message, inner);
