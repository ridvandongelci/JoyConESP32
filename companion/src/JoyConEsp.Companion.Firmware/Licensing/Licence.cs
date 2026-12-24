using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JoyConEsp.Companion.Firmware.Packaging;

namespace JoyConEsp.Companion.Firmware.Licensing;

/// <summary>Features that need a licence (docs/LICENSING.md). Everything else is free.</summary>
public enum LicensedFeature
{
    /// <summary>Playing macros on the Switch (macro keys and "Test on the Switch").</summary>
    Macros,

    /// <summary>Placing amiibo on the board's reader (tap, the amiibo key, auto-tap).</summary>
    Amiibo,
}

/// <summary>
/// What a licence grants: one board (by its chip id) and an edition. These exact JSON bytes are signed;
/// see <see cref="LicenceEnvelope"/>.
/// </summary>
public sealed record LicenceDocument
{
    /// <summary>The format this app writes and understands.</summary>
    public const int CurrentFormat = 1;

    /// <summary>The paid edition: macros and amiibo.</summary>
    public const string ProEdition = "pro";

    /// <summary>Format version; <see cref="CurrentFormat"/>.</summary>
    public int Format { get; init; } = CurrentFormat;

    /// <summary>Licence id, for support (for example "L-20270110-8F3K").</summary>
    public required string Id { get; init; }

    /// <summary>Edition; <see cref="ProEdition"/> is the only one so far.</summary>
    public required string Edition { get; init; }

    /// <summary>The board's chip id (factory MAC) in <see cref="Licences.NormalizeBoardId"/> form.</summary>
    public required string BoardId { get; init; }

    /// <summary>When the licence was issued.</summary>
    public required DateTimeOffset Issued { get; init; }

    /// <summary>Null: never expires.</summary>
    public DateTimeOffset? Expires { get; init; }

    /// <summary>The features this licence unlocks.</summary>
    [JsonIgnore]
    public IReadOnlyCollection<LicensedFeature> Features =>
        string.Equals(Edition, ProEdition, StringComparison.OrdinalIgnoreCase) ? [LicensedFeature.Macros, LicensedFeature.Amiibo] : [];
}

/// <summary>
/// A signed licence as stored in a <c>.lic</c> file, on the board, and as returned by the licence server:
/// the licence JSON (base64), its ECDSA P-256 signature (base64, 64 bytes P1363) and the signing key's id.
/// </summary>
public sealed record LicenceEnvelope
{
    /// <summary>Base64 of the UTF-8 <see cref="LicenceDocument"/> JSON that was signed.</summary>
    public required string Licence { get; init; }

    /// <summary>Base64 of the 64-byte signature over the decoded <see cref="Licence"/> bytes.</summary>
    public required string Signature { get; init; }

    /// <summary>The signing key's id (16 hex digits).</summary>
    public required string KeyId { get; init; }
}

/// <summary>Outcome of checking a licence.</summary>
public enum LicenceStatus
{
    /// <summary>Signed by a trusted key, for this board, not expired.</summary>
    Valid,

    /// <summary>Not a licence, or damaged.</summary>
    Malformed,

    /// <summary>Signed by a key this app doesn't trust.</summary>
    UntrustedKey,

    /// <summary>The signature doesn't match (edited or forged).</summary>
    BadSignature,

    /// <summary>Genuine, but its expiry date has passed.</summary>
    Expired,

    /// <summary>Genuine, but for another board.</summary>
    OtherBoard,
}

/// <summary>The result of checking a licence with <see cref="LicenceVerifier"/>.</summary>
/// <param name="Status">What the check found.</param>
/// <param name="Document">The licence when its signature is good (also for <see cref="LicenceStatus.Expired"/> and <see cref="LicenceStatus.OtherBoard"/>).</param>
/// <param name="Message">A sentence for the user.</param>
public sealed record LicenceCheck(LicenceStatus Status, LicenceDocument? Document, string Message)
{
    /// <summary>True for <see cref="LicenceStatus.Valid"/>.</summary>
    public bool IsValid => Status == LicenceStatus.Valid;
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(LicenceDocument))]
[JsonSerializable(typeof(LicenceEnvelope))]
internal sealed partial class LicenceJsonContext : JsonSerializerContext;

/// <summary>Creating and reading licences (docs/LICENSING.md).</summary>
public static class Licences
{
    /// <summary>Largest envelope accepted (the board stores at most 1024 bytes).</summary>
    public const int MaxEnvelopeSize = 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// "AA:BB:CC:DD:EE:FF" from any spelling of 12 hex digits ("aabbccddeeff", "aa-bb-…").
    /// Throws <see cref="ArgumentException"/> when it isn't a board id.
    /// </summary>
    public static string NormalizeBoardId(string boardId) =>
        TryNormalizeBoardId(boardId, out var id) ? id : throw new ArgumentException($"'{boardId}' isn't a board id (12 hex digits, like 24:6F:28:AB:CD:EF).", nameof(boardId));

    /// <summary>See <see cref="NormalizeBoardId"/>.</summary>
    public static bool TryNormalizeBoardId(string? boardId, out string normalized)
    {
        normalized = string.Empty;
        if (boardId is null)
        {
            return false;
        }

        var hex = new StringBuilder(12);
        foreach (char c in boardId)
        {
            if (char.IsAsciiHexDigit(c))
            {
                hex.Append(char.ToUpperInvariant(c));
            }
            else if (c is not (':' or '-' or ' '))
            {
                return false;
            }
        }

        // All zeros is what firmware sends when it couldn't read the chip id: never a real board.
        if (hex.Length != 12 || hex.ToString() == "000000000000")
        {
            return false;
        }

        normalized = string.Join(':', Enumerable.Range(0, 6).Select(i => hex.ToString(i * 2, 2)));
        return true;
    }

    /// <summary>A board id as a file name: 12 hex digits without separators.</summary>
    public static string FileNameFor(string boardId) => NormalizeBoardId(boardId).Replace(":", "", StringComparison.Ordinal);

    /// <summary>A new licence id: "L-yyyyMMdd-" and 8 random hex digits.</summary>
    public static string NewId(DateTimeOffset issued) =>
        string.Create(CultureInfo.InvariantCulture, $"L-{issued:yyyyMMdd}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4))}");

    /// <summary>Signs <paramref name="licence"/> and returns the envelope as UTF-8 JSON bytes.</summary>
    public static byte[] Issue(LicenceDocument licence, ECDsa signingKey)
    {
        ArgumentNullException.ThrowIfNull(licence);
        ArgumentNullException.ThrowIfNull(signingKey);
        TrustedKeys.EnsureP256(signingKey);
        var doc = licence with { BoardId = NormalizeBoardId(licence.BoardId) };
        byte[] json = Utf8NoBom.GetBytes(JsonSerializer.Serialize(doc, LicenceJsonContext.Default.LicenceDocument));
        byte[] signature = FirmwarePackageWriter.Sign(json, signingKey);
        var envelope = new LicenceEnvelope
        {
            Licence = Convert.ToBase64String(json),
            Signature = Convert.ToBase64String(signature),
            KeyId = TrustedKeys.ComputeKeyId(signingKey),
        };
        return SerializeEnvelope(envelope);
    }

    /// <summary>The envelope as UTF-8 JSON (no BOM).</summary>
    public static byte[] SerializeEnvelope(LicenceEnvelope envelope) =>
        Utf8NoBom.GetBytes(JsonSerializer.Serialize(envelope, LicenceJsonContext.Default.LicenceEnvelope));

    /// <summary>Parses an envelope; null when it isn't one.</summary>
    public static LicenceEnvelope? TryParseEnvelope(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty || utf8.Length > MaxEnvelopeSize)
        {
            return null;
        }

        if (utf8.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            utf8 = utf8[3..];
        }

        try
        {
            return JsonSerializer.Deserialize(utf8, LicenceJsonContext.Default.LicenceEnvelope);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static LicenceDocument? TryParseDocument(ReadOnlySpan<byte> utf8)
    {
        try
        {
            return JsonSerializer.Deserialize(utf8, LicenceJsonContext.Default.LicenceDocument);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Checks licences against the licence keys this app trusts. Thread-safe.</summary>
public sealed class LicenceVerifier
{
    private readonly TrustedKeys _keys;

    /// <summary>Uses <paramref name="keys"/> (normally <see cref="TrustedKeys.LoadEmbeddedLicenceKeys"/>).</summary>
    public LicenceVerifier(TrustedKeys keys) => _keys = keys ?? throw new ArgumentNullException(nameof(keys));

    /// <summary>Ids of the trusted licence keys.</summary>
    public IReadOnlyCollection<string> KeyIds => _keys.KeyIds;

    /// <summary>
    /// Checks an envelope (UTF-8 JSON). <paramref name="boardId"/> null skips the board check (for showing a
    /// licence file before a board is connected).
    /// </summary>
    public LicenceCheck Check(ReadOnlySpan<byte> envelopeJson, string? boardId, DateTimeOffset now)
    {
        if (Licences.TryParseEnvelope(envelopeJson) is not { } envelope)
        {
            return new(LicenceStatus.Malformed, null, "This isn't an ESPCon licence, or it's damaged.");
        }

        return Check(envelope, boardId, now);
    }

    /// <inheritdoc cref="Check(ReadOnlySpan{byte}, string?, DateTimeOffset)" />
    public LicenceCheck Check(LicenceEnvelope envelope, string? boardId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        byte[] json, signature;
        try
        {
            json = Convert.FromBase64String(envelope.Licence ?? string.Empty);
            signature = Convert.FromBase64String(envelope.Signature ?? string.Empty);
        }
        catch (FormatException)
        {
            return new(LicenceStatus.Malformed, null, "This isn't an ESPCon licence, or it's damaged.");
        }

        string keyId = (envelope.KeyId ?? string.Empty).Trim().ToLowerInvariant();
        if (!TrustedKeys.IsValidKeyId(keyId) || signature.Length != 64 || json.Length == 0)
        {
            return new(LicenceStatus.Malformed, null, "This isn't an ESPCon licence, or it's damaged.");
        }

        if (!_keys.Contains(keyId))
        {
            return new(LicenceStatus.UntrustedKey, null, $"This licence is signed with a key this version of ESPCon doesn't know ({keyId}).");
        }

        if (!_keys.Verify(keyId, json, signature))
        {
            return new(LicenceStatus.BadSignature, null, "This licence has been changed or isn't genuine.");
        }

        if (Licences.TryParseDocument(json) is not { } doc || doc.Format != LicenceDocument.CurrentFormat ||
            !Licences.TryNormalizeBoardId(doc.BoardId, out var licensedBoard))
        {
            return new(LicenceStatus.Malformed, null, "This licence uses a format this version of ESPCon doesn't understand. Update the app.");
        }

        doc = doc with { BoardId = licensedBoard };
        if (doc.Expires is { } expires && expires <= now)
        {
            return new(LicenceStatus.Expired, doc, string.Create(CultureInfo.InvariantCulture, $"This licence expired on {expires:yyyy-MM-dd}."));
        }

        if (boardId is not null && (!Licences.TryNormalizeBoardId(boardId, out var board) || board != licensedBoard))
        {
            return new(LicenceStatus.OtherBoard, doc, $"This licence is for board {licensedBoard}, not this one.");
        }

        return new(LicenceStatus.Valid, doc, "Valid licence.");
    }
}
