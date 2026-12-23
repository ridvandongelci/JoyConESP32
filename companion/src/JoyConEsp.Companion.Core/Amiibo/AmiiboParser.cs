using JoyConEsp.Companion.Amiibo;

namespace JoyConEsp.Companion.Core.Amiibo;

/// <summary>
/// Reads the header fields of an NTAG215 amiibo dump (no keys needed) and decides whether
/// the board can use it: a raw (encrypted) dump of 532..572 bytes with the capability
/// container F1 10 FF EE at byte 12. Decrypted amiitool dumps have it at byte 4.
/// </summary>
public static class AmiiboParser
{
    /// <summary>The usual dump size (135 pages of 4 bytes).</summary>
    public const int StandardSize = 540;

    /// <summary>Smallest size the board accepts.</summary>
    public const int MinSize = 532;

    /// <summary>Largest size the board accepts.</summary>
    public const int MaxSize = 572;

    private static ReadOnlySpan<byte> CapabilityContainer => [0xF1, 0x10, 0xFF, 0xEE];

    private const int RawCcOffset = 12;
    private const int DecryptedCcOffset = 4;
    private const int RawIdOffset = 84; // 0x54
    private const int DecryptedTagHeaderOffset = 0x1D4;
    private const int DecryptedIdOffset = 0x1DC;

    /// <summary>Inspects <paramref name="data"/>. Never throws.</summary>
    public static AmiiboInfo Inspect(ReadOnlySpan<byte> data)
    {
        bool raw = HasCcAt(data, RawCcOffset);
        bool decrypted = !raw && HasCcAt(data, DecryptedCcOffset);

        string uid = "";
        string id = "";
        if (decrypted)
        {
            // amiitool's internal layout keeps the tag's first 8 bytes at 0x1D4 and the id at 0x1DC.
            if (data.Length >= DecryptedTagHeaderOffset + 8)
            {
                uid = Uid(data.Slice(DecryptedTagHeaderOffset, 8));
            }

            if (data.Length >= DecryptedIdOffset + 8)
            {
                id = Convert.ToHexString(data.Slice(DecryptedIdOffset, 8));
            }
        }
        else
        {
            if (data.Length >= 8)
            {
                uid = Uid(data[..8]);
            }

            if (data.Length >= RawIdOffset + 8)
            {
                id = Convert.ToHexString(data.Slice(RawIdOffset, 8));
            }
        }

        string? problem = null;
        if (decrypted)
        {
            problem = "This is a decrypted dump (amiitool). Use the original encrypted .bin.";
        }
        else if (data.Length is < MinSize or > MaxSize)
        {
            problem = $"Wrong size: an amiibo dump is {StandardSize} bytes (this file has {data.Length:N0}).";
        }
        else if (!raw)
        {
            problem = "This doesn't look like an amiibo dump (the NTAG215 header is missing).";
        }

        return new AmiiboInfo
        {
            Size = data.Length,
            UidHex = uid,
            AmiiboIdHex = id,
            IsRawDump = raw,
            LooksDecrypted = decrypted,
            Problem = problem,
        };
    }

    /// <summary>Normalises a UID string (uppercase hex, no separators) for comparisons.</summary>
    public static string NormalizeUid(string uidHex) =>
        new string((uidHex ?? "").Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();

    private static bool HasCcAt(ReadOnlySpan<byte> data, int offset) =>
        data.Length >= offset + 4 && data.Slice(offset, 4).SequenceEqual(CapabilityContainer);

    /// <summary>UID = bytes 0..2 and 4..7 (byte 3 is the check byte BCC0).</summary>
    private static string Uid(ReadOnlySpan<byte> first8)
    {
        Span<byte> uid = stackalloc byte[7];
        first8[..3].CopyTo(uid);
        first8.Slice(4, 4).CopyTo(uid[3..]);
        return Convert.ToHexString(uid);
    }
}
