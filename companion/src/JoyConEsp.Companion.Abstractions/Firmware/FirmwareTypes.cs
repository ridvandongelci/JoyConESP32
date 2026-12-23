using JoyConEsp.Companion.Device;

namespace JoyConEsp.Companion.Firmware;

/// <summary>One flash image in a package (docs/FIRMWARE-PACKAGE.md).</summary>
public sealed record FirmwareImage(string Name, string FileName, uint Offset, byte[] Data, string Sha256);

/// <summary>A verified .jcfw package. Instances only come from <see cref="IFirmwareService.OpenPackage"/>.</summary>
public sealed record FirmwarePackage
{
    public required string Version { get; init; }
    public required int ProtocolVersion { get; init; }
    public required string MinAppVersion { get; init; }
    public required string ReleaseNotes { get; init; }
    public required DateTimeOffset CreatedUtc { get; init; }

    /// <summary>"dio", "40m", "4MB".</summary>
    public required string FlashMode { get; init; }

    public required string FlashFrequency { get; init; }
    public required string FlashSize { get; init; }

    public required IReadOnlyList<FirmwareImage> Images { get; init; }

    /// <summary>Key id that signed the manifest.</summary>
    public required string KeyId { get; init; }

    /// <summary>False only when developer mode accepted an untrusted key.</summary>
    public required bool IsTrusted { get; init; }

    /// <summary>Where it was loaded from (bundled, downloaded or user file).</summary>
    public required string SourcePath { get; init; }

    public long TotalBytes => Images.Sum(i => (long)i.Data.Length);
}

public enum FirmwareRejectReason
{
    Malformed,
    UntrustedKey,
    BadSignature,
    HashMismatch,
    WrongChip,
    AppTooOld,
    ProtocolUnsupported,
    TooLarge,
    DownloadFailed,
}

public sealed class FirmwarePackageException : Exception
{
    public FirmwarePackageException(FirmwareRejectReason reason, string message, Exception? inner = null)
        : base(message, inner) => Reason = reason;

    public FirmwareRejectReason Reason { get; }
}

public enum UpdateChannel
{
    Stable,
    Beta,
}

/// <summary>An entry in the signed firmware feed.</summary>
public sealed record FirmwareRelease
{
    public required string Version { get; init; }
    public required UpdateChannel Channel { get; init; }
    public required int ProtocolVersion { get; init; }
    public required string MinAppVersion { get; init; }
    public required Uri Url { get; init; }
    public required long Size { get; init; }
    public required string Sha256 { get; init; }
    public required string ReleaseNotes { get; init; }
    public required DateTimeOffset PublishedUtc { get; init; }
}

public enum FlashStage
{
    Preparing,
    ResettingIntoBootloader,
    Syncing,
    DetectingChip,
    ChangingBaudRate,
    Erasing,
    Writing,
    Verifying,
    Restarting,
    WaitingForFirmware,
    Done,
}

public sealed record FlashProgress(FlashStage Stage, double Fraction, string Message, long BytesDone = 0, long BytesTotal = 0);

/// <summary>Talks to the ESP32 ROM serial bootloader (no firmware needed). Resets the board.</summary>
public interface IFirmwareFlasher
{
    /// <summary>Resets into the bootloader, reads the chip type, then resets back to the firmware.</summary>
    Task<ChipInfo> DetectChipAsync(string portName, CancellationToken ct);

    /// <summary>
    /// Writes every image, checks each one's MD5 against the chip, and resets the
    /// board into the new firmware. Throws <see cref="DeviceException"/> on failure.
    /// The board can't be bricked: the ROM bootloader always survives, so a failed
    /// flash can simply be retried.
    /// </summary>
    Task FlashAsync(string portName, FirmwarePackage package, IProgress<FlashProgress>? progress, CancellationToken ct);
}

/// <summary>Firmware packages: bundled, downloaded and user-supplied; installing them.</summary>
public interface IFirmwareService
{
    /// <summary>The newest verified firmware shipped with the app, or null if none (for example a broken install).</summary>
    FirmwarePackage? GetBundledPackage();

    /// <summary>
    /// Opens and fully verifies a package. Throws <see cref="FirmwarePackageException"/>.
    /// <paramref name="allowUntrusted"/> (developer mode) accepts unknown keys; hashes are still checked.
    /// </summary>
    FirmwarePackage OpenPackage(string path, bool allowUntrusted = false);

    /// <summary>Newest applicable release from the signed feed, or null. Never throws for network trouble; returns null.</summary>
    Task<FirmwareRelease?> CheckForUpdateAsync(UpdateChannel channel, CancellationToken ct);

    /// <summary>Downloads, checks the hash, verifies, caches and returns the package.</summary>
    Task<FirmwarePackage> DownloadAsync(FirmwareRelease release, IProgress<double>? progress, CancellationToken ct);

    /// <summary>The best package to install: the newest of the bundled package and any verified cached download.</summary>
    FirmwarePackage? GetBestLocalPackage();

    /// <summary>
    /// Installs on the device. Borrows the port from <see cref="IDongleManager"/> and
    /// waits for the new firmware to answer HELLO afterwards.
    /// </summary>
    Task InstallAsync(SerialDeviceCandidate device, FirmwarePackage package, IProgress<FlashProgress>? progress, CancellationToken ct);

    /// <summary>True when <paramref name="candidate"/> is newer than <paramref name="installed"/> (SemVer).</summary>
    bool IsNewer(string candidate, string installed);
}
