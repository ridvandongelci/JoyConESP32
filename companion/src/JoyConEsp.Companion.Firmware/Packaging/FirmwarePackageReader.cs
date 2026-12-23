using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoyConEsp.Companion.Firmware.Packaging;

/// <summary>
/// Opens a .jcfw package and runs every check of docs/FIRMWARE-PACKAGE.md, in order:
/// structure, signature, manifest, app version, images, protocol. Throws
/// <see cref="FirmwarePackageException"/> with the specific <see cref="FirmwareRejectReason"/>.
/// Thread-safe.
/// </summary>
public sealed class FirmwarePackageReader
{
    /// <summary>Most uncompressed bytes a package may contain (zip-bomb protection).</summary>
    public const long MaxUncompressedSize = 16L * 1024 * 1024;

    /// <summary>Largest .jcfw file accepted.</summary>
    public const long MaxPackageFileSize = 32L * 1024 * 1024;

    /// <summary>Package file extension.</summary>
    public const string Extension = ".jcfw";

    /// <summary>Manifest entry name.</summary>
    public const string ManifestEntry = "manifest.json";

    /// <summary>Signature entry name.</summary>
    public const string SignatureEntry = "manifest.sig";

    /// <summary>Key id entry name.</summary>
    public const string KeyIdEntry = "manifest.keyid";

    private const long MaxManifestSize = 1024 * 1024;
    private const uint AppOffset = 0x10000;
    private const uint SectorSize = 0x1000;
    private static readonly string[] FlashModes = ["qio", "qout", "dio", "dout"];
    private static readonly string[] FlashFrequencies = ["80m", "40m", "26m", "20m"];

    private readonly TrustedKeys _keys;
    private readonly Func<SemVersion?> _appVersion;
    private readonly Func<IReadOnlyCollection<int>?> _protocols;
    private readonly ILogger _logger;

    /// <summary>Creates the app's reader: app version and protocols come from <paramref name="options"/>.</summary>
    public FirmwarePackageReader(TrustedKeys keys, FirmwareOptions options, ILogger<FirmwarePackageReader>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _keys = keys ?? throw new ArgumentNullException(nameof(keys));
        _appVersion = () => options.GetAppVersion();
        _protocols = () => options.SupportedProtocols.ToArray();
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// Creates a reader with explicit checks. A null <paramref name="appVersion"/> skips the
    /// <c>minAppVersion</c> check; null <paramref name="supportedProtocols"/> accepts any protocol (release tooling).
    /// </summary>
    public FirmwarePackageReader(TrustedKeys keys, SemVersion? appVersion, IReadOnlyCollection<int>? supportedProtocols, ILogger? logger = null)
    {
        _keys = keys ?? throw new ArgumentNullException(nameof(keys));
        _appVersion = () => appVersion;
        _protocols = () => supportedProtocols;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>The trusted keys this reader checks against.</summary>
    public TrustedKeys Keys => _keys;

    /// <summary>Opens and verifies the package at <paramref name="path"/>.</summary>
    /// <param name="path">A .jcfw file.</param>
    /// <param name="allowUntrusted">Developer mode: accept a key that isn't trusted (hashes are still checked).</param>
    public FirmwarePackage Read(string path, bool allowUntrusted = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        if (string.Equals(Path.GetExtension(full), ".bin", StringComparison.OrdinalIgnoreCase))
        {
            throw Reject(FirmwareRejectReason.Malformed, "Raw .bin files can't be installed. Choose a signed JoyConESP firmware package (.jcfw).");
        }

        FileInfo info;
        try
        {
            info = new FileInfo(full);
            if (!info.Exists)
            {
                throw Reject(FirmwareRejectReason.Malformed, $"The firmware file '{Path.GetFileName(full)}' doesn't exist.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Reject(FirmwareRejectReason.Malformed, $"The firmware file couldn't be read: {ex.Message}", ex);
        }

        if (info.Length > MaxPackageFileSize)
        {
            throw Reject(FirmwareRejectReason.TooLarge, "The firmware file is too large to be a JoyConESP firmware package.");
        }

        try
        {
            using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Read(stream, full, allowUntrusted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Reject(FirmwareRejectReason.Malformed, $"The firmware file couldn't be read: {ex.Message}", ex);
        }
    }

    /// <summary>Verifies a package from a seekable stream. <paramref name="sourcePath"/> is recorded in the result.</summary>
    public FirmwarePackage Read(Stream stream, string sourcePath, bool allowUntrusted = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ZipArchive zip;
        try
        {
            zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException ex)
        {
            throw Reject(FirmwareRejectReason.Malformed, "This file isn't a JoyConESP firmware package (or it's damaged).", ex);
        }

        using (zip)
        {
            return ReadArchive(zip, sourcePath, allowUntrusted);
        }
    }

    private FirmwarePackage ReadArchive(ZipArchive zip, string sourcePath, bool allowUntrusted)
    {
        // 1. Structure.
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        long total = 0;
        foreach (var e in zip.Entries)
        {
            var name = e.FullName;
            if (!IsSafeEntryName(name))
            {
                throw Reject(FirmwareRejectReason.Malformed, $"The package contains an unsafe file name ('{name}').");
            }

            if (!entries.TryAdd(name, e))
            {
                throw Reject(FirmwareRejectReason.Malformed, $"The package contains '{name}' twice.");
            }

            total += e.Length;
            if (e.Length < 0 || total > MaxUncompressedSize)
            {
                throw Reject(FirmwareRejectReason.TooLarge, "The package is larger than any JoyConESP firmware can be (over 16 MiB uncompressed).");
            }
        }

        foreach (var required in new[] { ManifestEntry, SignatureEntry, KeyIdEntry })
        {
            if (!entries.ContainsKey(required))
            {
                throw Reject(FirmwareRejectReason.Malformed, $"The package is missing '{required}', so it isn't a valid JoyConESP firmware package.");
            }
        }

        var manifestBytes = ReadEntry(entries[ManifestEntry], MaxManifestSize);
        var signature = ReadEntry(entries[SignatureEntry], 1024);
        var keyId = Encoding.ASCII.GetString(ReadEntry(entries[KeyIdEntry], 1024)).Trim().ToLowerInvariant();
        if (!TrustedKeys.IsValidKeyId(keyId))
        {
            throw Reject(FirmwareRejectReason.Malformed, "The package's key id is malformed.");
        }

        // 2. Signature.
        var trusted = _keys.Contains(keyId);
        if (!trusted)
        {
            if (!allowUntrusted)
            {
                throw Reject(FirmwareRejectReason.UntrustedKey, $"This firmware is signed with an unknown key ({keyId}), so it isn't official JoyConESP firmware and can't be installed. (Developers can allow it in Settings → Advanced → Developer mode.)");
            }

            _logger.LogWarning("Developer mode: accepting firmware signed by untrusted key {KeyId} ({Path})", keyId, sourcePath);
        }
        else if (signature.Length != 64 || !_keys.Verify(keyId, manifestBytes, signature))
        {
            throw Reject(FirmwareRejectReason.BadSignature, "The firmware package has been modified or damaged (signature check failed). Download it again from the official source.");
        }

        // 3. Manifest.
        FirmwareManifest m;
        try
        {
            m = FirmwareJson.DeserializeManifest(manifestBytes);
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or NotSupportedException)
        {
            throw Reject(FirmwareRejectReason.Malformed, $"The package's manifest is malformed: {ex.Message}", ex);
        }

        if (m.Format != FirmwareManifest.CurrentFormat)
        {
            throw Reject(FirmwareRejectReason.Malformed, $"The package uses format {m.Format?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(none)"}, which this app doesn't understand. Update the app.");
        }

        if (!string.Equals(m.Product, FirmwareManifest.ProductId, StringComparison.Ordinal))
        {
            throw Reject(FirmwareRejectReason.Malformed, "This package isn't JoyConESP firmware.");
        }

        if (!string.Equals(m.Chip, FirmwareManifest.SupportedChip, StringComparison.Ordinal))
        {
            throw Reject(FirmwareRejectReason.WrongChip, $"This firmware is for '{m.Chip}', but JoyConESP boards use the original ESP32.");
        }

        if (!SemVersion.TryParse(m.Version, out var version))
        {
            throw Reject(FirmwareRejectReason.Malformed, $"The package's version '{m.Version}' isn't a valid version number.");
        }

        if (!SemVersion.TryParse(m.MinAppVersion, out var minApp))
        {
            throw Reject(FirmwareRejectReason.Malformed, $"The package's minimum app version '{m.MinAppVersion}' isn't a valid version number.");
        }

        if (m.Protocol is not int protocol || protocol < 1)
        {
            throw Reject(FirmwareRejectReason.Malformed, "The package doesn't say which companion protocol it speaks.");
        }

        if (m.Flash is not { } flash || !FlashModes.Contains(flash.Mode) || !FlashFrequencies.Contains(flash.Freq) || !FlashSizes.TryParse(flash.Size, out var flashSize))
        {
            throw Reject(FirmwareRejectReason.Malformed, "The package's flash settings are missing or invalid.");
        }

        if (m.Images is not { Count: > 0 } manifestImages)
        {
            throw Reject(FirmwareRejectReason.Malformed, "The package contains no flash images.");
        }

        // 4. App version.
        if (_appVersion() is { } app && minApp > app)
        {
            throw Reject(FirmwareRejectReason.AppTooOld, $"This firmware ({version}) needs JoyConESP Companion {minApp} or newer, and you have {app}. Update the app first, then install the firmware.");
        }

        // 5. Images.
        var images = new List<FirmwareImage>(manifestImages.Count);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mi in manifestImages)
        {
            if (string.IsNullOrWhiteSpace(mi.Name) || !names.Add(mi.Name))
            {
                throw Reject(FirmwareRejectReason.Malformed, "The package lists an image without a name, or the same name twice.");
            }

            if (mi.File is not { } file || !IsSafeEntryName(file) || file.StartsWith("manifest.", StringComparison.OrdinalIgnoreCase) || !files.Add(file))
            {
                throw Reject(FirmwareRejectReason.Malformed, $"The package's '{mi.Name}' image has an invalid file name.");
            }

            if (!entries.TryGetValue(file, out var entry))
            {
                throw Reject(FirmwareRejectReason.Malformed, $"The package is missing the '{mi.Name}' image ({file}).");
            }

            if (mi.Offset is not uint offset || mi.Size is not long size || size <= 0)
            {
                throw Reject(FirmwareRejectReason.Malformed, $"The package's '{mi.Name}' image has no offset or size.");
            }

            if (mi.Sha256 is not { Length: 64 } expectedHash || !IsHex(expectedHash))
            {
                throw Reject(FirmwareRejectReason.Malformed, $"The package's '{mi.Name}' image has an invalid SHA-256.");
            }

            if (entry.Length != size)
            {
                throw Reject(FirmwareRejectReason.HashMismatch, $"The '{mi.Name}' image is damaged (its size doesn't match). Download the firmware again.");
            }

            var data = ReadEntry(entry, size, FirmwareRejectReason.HashMismatch);
            if (data.Length != size)
            {
                throw Reject(FirmwareRejectReason.HashMismatch, $"The '{mi.Name}' image is damaged (its size doesn't match). Download the firmware again.");
            }

            var actualHash = Convert.ToHexStringLower(SHA256.HashData(data));
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw Reject(FirmwareRejectReason.HashMismatch, $"The '{mi.Name}' image is damaged (checksum mismatch). Download the firmware again.");
            }

            if (offset % SectorSize != 0)
            {
                throw Reject(FirmwareRejectReason.Malformed, $"The '{mi.Name}' image's offset 0x{offset:X} isn't aligned to a 4 KiB flash sector.");
            }

            images.Add(new FirmwareImage(mi.Name, file, offset, data, actualHash));
        }

        var sorted = images.OrderBy(i => i.Offset).ToList();
        for (var i = 0; i < sorted.Count; i++)
        {
            var end = (long)sorted[i].Offset + sorted[i].Data.Length;
            if (end > flashSize)
            {
                throw Reject(FirmwareRejectReason.Malformed, $"The '{sorted[i].Name}' image doesn't fit in the {flash.Size} flash.");
            }

            if (i + 1 < sorted.Count && end > sorted[i + 1].Offset)
            {
                throw Reject(FirmwareRejectReason.Malformed, $"The '{sorted[i].Name}' and '{sorted[i + 1].Name}' images overlap.");
            }
        }

        if (!images.Any(i => i.Name == "app" && i.Offset == AppOffset))
        {
            throw Reject(FirmwareRejectReason.Malformed, "The package has no application image at 0x10000.");
        }

        // 6. Protocol.
        if (_protocols() is { } protocols && !protocols.Contains(protocol))
        {
            throw Reject(FirmwareRejectReason.ProtocolUnsupported, $"This firmware ({version}) uses companion protocol {protocol}, which this version of the app doesn't support. Update the app first.");
        }

        _logger.LogDebug("Verified firmware package {Version} ({Path}), key {KeyId}, trusted={Trusted}", version, sourcePath, keyId, trusted);

        return new FirmwarePackage
        {
            Version = version.ToString(),
            ProtocolVersion = protocol,
            MinAppVersion = minApp.ToString(),
            ReleaseNotes = m.ReleaseNotes ?? string.Empty,
            CreatedUtc = m.CreatedUtc ?? DateTimeOffset.MinValue,
            FlashMode = flash.Mode!,
            FlashFrequency = flash.Freq!,
            FlashSize = flash.Size!,
            Images = sorted,
            KeyId = keyId,
            IsTrusted = trusted,
            SourcePath = sourcePath,
        };
    }

    /// <summary>True for a plain file name: no directories, no "..".</summary>
    public static bool IsSafeEntryName(string name) =>
        !string.IsNullOrWhiteSpace(name) &&
        !name.Contains("..", StringComparison.Ordinal) &&
        name.IndexOfAny(['/', '\\', ':', '\0']) < 0;

    private static bool IsHex(string s) => s.All(char.IsAsciiHexDigit);

    private static byte[] ReadEntry(ZipArchiveEntry entry, long maxBytes, FirmwareRejectReason corruptReason = FirmwareRejectReason.Malformed)
    {
        if (entry.Length > maxBytes)
        {
            throw Reject(FirmwareRejectReason.TooLarge, $"'{entry.FullName}' in the package is too large.");
        }

        try
        {
            using var s = entry.Open();
            using var ms = new MemoryStream((int)Math.Min(entry.Length, maxBytes));
            var buffer = new byte[81920];
            int n;
            while ((n = s.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (ms.Length + n > maxBytes)
                {
                    throw Reject(FirmwareRejectReason.TooLarge, $"'{entry.FullName}' in the package is too large.");
                }

                ms.Write(buffer, 0, n);
            }

            return ms.ToArray();
        }
        catch (InvalidDataException ex)
        {
            throw Reject(corruptReason, $"'{entry.FullName}' in the package is damaged. Download the firmware again.", ex);
        }
    }

    private static FirmwarePackageException Reject(FirmwareRejectReason reason, string message, Exception? inner = null) => new(reason, message, inner);
}
