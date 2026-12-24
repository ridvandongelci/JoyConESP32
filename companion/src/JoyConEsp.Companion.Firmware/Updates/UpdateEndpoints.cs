namespace JoyConEsp.Companion.Firmware.Updates;

/// <summary>Default update locations. <c>AppSettings.FirmwareFeedUrl</c> overrides the firmware feed.</summary>
public static class UpdateEndpoints
{
    /// <summary>
    /// The signed firmware feed (its <c>.sig</c> and <c>.keyid</c> sit next to it). Checked when the app
    /// starts; when it can't be reached the app uses the newest downloaded or bundled firmware.
    /// </summary>
    public const string FirmwareFeedUrl = "https://doncon.axonarcade.com/firmware-feed.json";

    /// <summary>Suffix of the detached feed signature (64 raw bytes).</summary>
    public const string SignatureSuffix = ".sig";

    /// <summary>Suffix of the file naming the key that signed the feed (16 hex characters).</summary>
    public const string KeyIdSuffix = ".keyid";
}
