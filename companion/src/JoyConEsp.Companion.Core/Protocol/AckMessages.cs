namespace JoyConEsp.Companion.Core.Protocol;

/// <summary>User-facing explanations for non-OK ACK codes.</summary>
public static class AckMessages
{
    /// <summary>A short sentence explaining why <paramref name="command"/> failed with <paramref name="status"/>.</summary>
    public static string Describe(MessageType command, AckStatus status) => (command, status) switch
    {
        (_, AckStatus.Ok) => "Done.",
        (MessageType.AmiiboLoad, AckStatus.BadArgument) => "The board rejected this amiibo file. Use the original (encrypted) dump.",
        (MessageType.AmiiboLoad, AckStatus.BadLength) => "The board rejected this amiibo file: an amiibo dump is 540 bytes.",
        (MessageType.AmiiboLoad, AckStatus.Internal) => "The board couldn't save the amiibo to its flash memory. Try again.",
        (MessageType.AmiiboPresent or MessageType.AmiiboRead, AckStatus.NotFound) => "No amiibo is loaded on the board. Load one first.",
        (MessageType.SetColors or MessageType.GetColors, AckStatus.Unsupported) => "This firmware doesn't support custom colors. Update the firmware.",
        (MessageType.SetLicence or MessageType.GetLicence, AckStatus.Unsupported) => "This firmware can't store a licence. Update the firmware to 1.0.4 or newer.",
        (MessageType.SetLicence, AckStatus.BadLength) => "The licence is too large for the board.",
        (MessageType.SetLicence, AckStatus.Internal) => "The board couldn't save the licence to its flash memory. Try again.",
        (MessageType.SetWifi, AckStatus.Unsupported) => "This firmware was built without Wi-Fi.",
        (_, AckStatus.BadLength) => "The board didn't understand the command. The firmware may be out of date.",
        (_, AckStatus.BadArgument) => "The board rejected a value as invalid.",
        (_, AckStatus.Busy) => "The board is busy. Try again in a moment.",
        (_, AckStatus.NotFound) => "There was nothing on the board to act on.",
        (_, AckStatus.Unsupported) => "This firmware doesn't support that feature. Update the firmware.",
        (_, AckStatus.Internal) => "The board couldn't save to its flash memory. Try again, or reboot the board.",
        (_, AckStatus.BadState) => "That isn't possible right now.",
        _ => $"The board refused the command (code {(byte)status}).",
    };
}
