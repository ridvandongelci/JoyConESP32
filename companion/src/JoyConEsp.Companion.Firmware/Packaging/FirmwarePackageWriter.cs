using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace JoyConEsp.Companion.Firmware.Packaging;

/// <summary>
/// Builds signed .jcfw packages (release side; used by the SignTool). The archive layout is
/// deterministic: fixed entry order and timestamps, <c>manifest.json</c> as UTF-8 without BOM,
/// <c>manifest.sig</c> as the raw 64-byte signature and <c>manifest.keyid</c> as 16 ASCII hex digits.
/// (ECDSA signatures are randomised, so two packs of the same input differ only in <c>manifest.sig</c>.)
/// </summary>
public static class FirmwarePackageWriter
{
    private static readonly DateTimeOffset EntryTimestamp = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Writes a package. Fills in each manifest image's <c>size</c> and <c>sha256</c> from
    /// <paramref name="imageFiles"/> (keyed by the image's <c>file</c>), signs the manifest with
    /// <paramref name="signingKey"/> and writes the archive to <paramref name="output"/>.
    /// </summary>
    /// <returns>The key id that signed the package.</returns>
    public static string Write(Stream output, FirmwareManifest manifest, IReadOnlyDictionary<string, byte[]> imageFiles, ECDsa signingKey)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(imageFiles);
        ArgumentNullException.ThrowIfNull(signingKey);
        TrustedKeys.EnsureP256(signingKey);

        if (manifest.Images is not { Count: > 0 })
        {
            throw new ArgumentException("The manifest lists no images.", nameof(manifest));
        }

        foreach (var image in manifest.Images)
        {
            if (image.File is null || !FirmwarePackageReader.IsSafeEntryName(image.File))
            {
                throw new ArgumentException($"Image '{image.Name}' has an invalid file name '{image.File}'.", nameof(manifest));
            }

            if (!imageFiles.TryGetValue(image.File, out var data))
            {
                throw new ArgumentException($"No data for image file '{image.File}'.", nameof(imageFiles));
            }

            image.Size = data.Length;
            image.Sha256 = Convert.ToHexStringLower(SHA256.HashData(data));
        }

        var manifestBytes = FirmwareJson.SerializeManifest(manifest);
        var signature = signingKey.SignData(manifestBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var keyId = TrustedKeys.ComputeKeyId(signingKey);

        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(zip, FirmwarePackageReader.ManifestEntry, manifestBytes);
            AddEntry(zip, FirmwarePackageReader.SignatureEntry, signature);
            AddEntry(zip, FirmwarePackageReader.KeyIdEntry, Encoding.ASCII.GetBytes(keyId));
            foreach (var image in manifest.Images)
            {
                AddEntry(zip, image.File!, imageFiles[image.File!]);
            }
        }

        return keyId;
    }

    /// <summary>Writes a package to <paramref name="path"/> atomically (temporary file, then rename).</summary>
    /// <returns>The key id that signed the package.</returns>
    public static string Write(string path, FirmwareManifest manifest, IReadOnlyDictionary<string, byte[]> imageFiles, ECDsa signingKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temp = full + ".tmp";
        try
        {
            string keyId;
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                keyId = Write(fs, manifest, imageFiles, signingKey);
            }

            File.Move(temp, full, overwrite: true);
            return keyId;
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    /// <summary>
    /// Re-signs an existing package with another key (key rotation): <c>manifest.json</c> and every image
    /// entry are copied byte for byte, and only <c>manifest.sig</c> and <c>manifest.keyid</c> are replaced.
    /// The manifest holds every image's SHA-256, so the new signature covers the same firmware.
    /// This does not check the input: verify it with <see cref="FirmwarePackageReader"/> first.
    /// </summary>
    /// <returns>The key id that signed the new package.</returns>
    public static string Resign(Stream input, Stream output, ECDsa signingKey)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(signingKey);
        TrustedKeys.EnsureP256(signingKey);

        using var source = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        var manifestEntry = source.GetEntry(FirmwarePackageReader.ManifestEntry)
            ?? throw new ArgumentException($"The package has no {FirmwarePackageReader.ManifestEntry}.", nameof(input));
        var manifestBytes = ReadEntry(manifestEntry);
        var signature = signingKey.SignData(manifestBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var keyId = TrustedKeys.ComputeKeyId(signingKey);

        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(zip, FirmwarePackageReader.ManifestEntry, manifestBytes);
            AddEntry(zip, FirmwarePackageReader.SignatureEntry, signature);
            AddEntry(zip, FirmwarePackageReader.KeyIdEntry, Encoding.ASCII.GetBytes(keyId));
            foreach (var entry in source.Entries)
            {
                if (entry.FullName is FirmwarePackageReader.ManifestEntry or FirmwarePackageReader.SignatureEntry or FirmwarePackageReader.KeyIdEntry)
                {
                    continue;
                }

                AddEntry(zip, entry.FullName, ReadEntry(entry));
            }
        }

        return keyId;
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        using var s = entry.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>Signs arbitrary bytes (the feed) and returns the 64-byte P1363 signature.</summary>
    public static byte[] Sign(ReadOnlySpan<byte> data, ECDsa signingKey)
    {
        ArgumentNullException.ThrowIfNull(signingKey);
        TrustedKeys.EnsureP256(signingKey);
        return signingKey.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    private static void AddEntry(ZipArchive zip, string name, byte[] data)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.SmallestSize);
        entry.LastWriteTime = EntryTimestamp;
        using var s = entry.Open();
        s.Write(data);
    }
}
