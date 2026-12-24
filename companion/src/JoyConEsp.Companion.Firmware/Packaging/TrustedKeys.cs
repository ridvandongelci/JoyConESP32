using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoyConEsp.Companion.Firmware.Packaging;

/// <summary>
/// The public keys whose signatures the app accepts (ECDSA P-256, SHA-256, IEEE P1363 signatures).
/// The app build embeds every <c>companion/keys/trusted/*.pem</c>; see docs/FIRMWARE-PACKAGE.md, "Keys".
/// Thread-safe.
/// </summary>
public sealed partial class TrustedKeys
{
    /// <summary>Logical name prefix of the embedded key resources.</summary>
    public const string ResourcePrefix = "trusted-keys/";

    private const string P256Oid = "1.2.840.10045.3.1.7";

    private readonly Dictionary<string, byte[]> _spkiByKeyId = new(StringComparer.Ordinal);

    /// <summary>Creates a key set from PEM texts (SubjectPublicKeyInfo). Throws <see cref="ArgumentException"/> on an invalid key.</summary>
    public TrustedKeys(IEnumerable<string> publicKeyPems)
    {
        ArgumentNullException.ThrowIfNull(publicKeyPems);
        foreach (var pem in publicKeyPems)
        {
            Add(pem);
        }
    }

    private TrustedKeys()
    {
    }

    /// <summary>Ids of all trusted keys (16 lowercase hex digits).</summary>
    public IReadOnlyCollection<string> KeyIds => _spkiByKeyId.Keys;

    /// <summary>Number of trusted keys.</summary>
    public int Count => _spkiByKeyId.Count;

    /// <summary>Resource prefix of the embedded licence keys (<c>companion/keys/licence-trusted/*.pem</c>).</summary>
    public const string LicenceResourcePrefix = "licence-keys/";

    /// <summary>The firmware keys compiled into this assembly. Invalid resources are logged and skipped.</summary>
    public static TrustedKeys LoadEmbedded(ILogger? logger = null) => LoadEmbedded(ResourcePrefix, "firmware", logger);

    /// <summary>The licence keys compiled into this assembly (docs/LICENSING.md).</summary>
    public static TrustedKeys LoadEmbeddedLicenceKeys(ILogger? logger = null) => LoadEmbedded(LicenceResourcePrefix, "licence", logger);

    private static TrustedKeys LoadEmbedded(string prefix, string purpose, ILogger? logger)
    {
        logger ??= NullLogger.Instance;
        var keys = new TrustedKeys();
        var asm = typeof(TrustedKeys).Assembly;
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            try
            {
                using var stream = asm.GetManifestResourceStream(name)!;
                using var reader = new StreamReader(stream);
                var id = keys.Add(reader.ReadToEnd());
                logger.LogDebug("Trusted {Purpose} key {KeyId} ({Resource})", purpose, id, name[prefix.Length..]);
            }
            catch (Exception ex) when (ex is ArgumentException or CryptographicException or IOException)
            {
                logger.LogError(ex, "Ignoring invalid trusted key resource {Resource}", name);
            }
        }

        if (keys.Count == 0)
        {
            logger.LogWarning("No trusted {Purpose} keys are embedded in this build; {Purpose} signatures can't be verified", purpose, purpose);
        }

        return keys;
    }

    /// <summary>Loads every <c>*.pem</c> in a directory (the SignTool's <c>--trusted</c>).</summary>
    public static TrustedKeys FromDirectory(string directory)
    {
        var keys = new TrustedKeys();
        foreach (var file in Directory.EnumerateFiles(directory, "*.pem").Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                keys.Add(File.ReadAllText(file));
            }
            catch (Exception ex) when (ex is ArgumentException or CryptographicException)
            {
                throw new ArgumentException($"{Path.GetFileName(file)}: {ex.Message}", nameof(directory), ex);
            }
        }

        return keys;
    }

    /// <summary>True if <paramref name="keyId"/> names a trusted key.</summary>
    public bool Contains(string keyId) => _spkiByKeyId.ContainsKey(keyId);

    /// <summary>
    /// Verifies a 64-byte P1363 signature over <paramref name="data"/> with the trusted key
    /// <paramref name="keyId"/>. False for an unknown key or a bad signature.
    /// </summary>
    public bool Verify(string keyId, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != 64 || !_spkiByKeyId.TryGetValue(keyId, out var spki))
        {
            return false;
        }

        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(spki, out _);
        return key.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    /// <summary>Key id: the first 8 bytes of SHA-256 over the DER SubjectPublicKeyInfo, as 16 lowercase hex digits.</summary>
    public static string ComputeKeyId(ReadOnlySpan<byte> subjectPublicKeyInfo) =>
        Convert.ToHexStringLower(SHA256.HashData(subjectPublicKeyInfo)[..8]);

    /// <summary>Key id of a key (public or private).</summary>
    public static string ComputeKeyId(ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return ComputeKeyId(key.ExportSubjectPublicKeyInfo());
    }

    /// <summary>True if <paramref name="keyId"/> looks like a key id (16 lowercase hex digits).</summary>
    public static bool IsValidKeyId(string? keyId) => keyId is not null && KeyIdRegex().IsMatch(keyId);

    /// <summary>Imports a PEM key (public or PKCS#8 private) and checks that it is ECDSA P-256.</summary>
    public static ECDsa ImportPem(string pem)
    {
        ArgumentNullException.ThrowIfNull(pem);
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(pem);
            EnsureP256(key);
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>Throws <see cref="ArgumentException"/> unless <paramref name="key"/> is on NIST P-256.</summary>
    public static void EnsureP256(ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var curve = key.ExportParameters(false).Curve;
        var oid = curve.Oid;
        var isP256 = key.KeySize == 256 && curve.IsNamed &&
            (oid.Value == P256Oid || oid.FriendlyName is "nistP256" or "ECDSA_P256" or "secp256r1");
        if (!isP256)
        {
            throw new ArgumentException("The key must be an ECDSA key on NIST P-256.");
        }
    }

    private string Add(string pem)
    {
        if (pem.Contains("PRIVATE KEY", StringComparison.Ordinal))
        {
            throw new ArgumentException("A trusted key file contains a PRIVATE key. Only public keys belong in keys/trusted.");
        }

        using var key = ImportPem(pem);
        var spki = key.ExportSubjectPublicKeyInfo();
        var id = ComputeKeyId(spki);
        _spkiByKeyId[id] = spki;
        return id;
    }

    [GeneratedRegex("^[0-9a-f]{16}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyIdRegex();
}
