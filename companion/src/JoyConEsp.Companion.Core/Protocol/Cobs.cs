namespace JoyConEsp.Companion.Core.Protocol;

/// <summary>
/// Consistent Overhead Byte Stuffing: the standard algorithm with code bytes 0x01..0xFF
/// and no trailing zero (docs/PROTOCOL.md, "Framing"). The encoded form never contains 0x00.
/// </summary>
public static class Cobs
{
    /// <summary>The largest possible encoded size for <paramref name="length"/> input bytes.</summary>
    public static int MaxEncodedLength(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return length + (length / 254) + 1;
    }

    /// <summary>Encodes <paramref name="source"/> into <paramref name="destination"/>.</summary>
    /// <returns>The number of bytes written.</returns>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is shorter than <see cref="MaxEncodedLength"/>.</exception>
    public static int Encode(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        if (destination.Length < MaxEncodedLength(source.Length))
        {
            throw new ArgumentException("Destination is too small for the encoded data.", nameof(destination));
        }

        int codeIndex = 0;
        int write = 1;
        byte code = 1;
        foreach (byte b in source)
        {
            if (b == 0)
            {
                destination[codeIndex] = code;
                codeIndex = write++;
                code = 1;
                continue;
            }

            destination[write++] = b;
            code++;
            if (code == 0xFF)
            {
                destination[codeIndex] = code;
                codeIndex = write++;
                code = 1;
            }
        }

        destination[codeIndex] = code;
        return write;
    }

    /// <summary>Encodes <paramref name="source"/> into a new array.</summary>
    public static byte[] Encode(ReadOnlySpan<byte> source)
    {
        byte[] buffer = new byte[MaxEncodedLength(source.Length)];
        int n = Encode(source, buffer);
        return n == buffer.Length ? buffer : buffer.AsSpan(0, n).ToArray();
    }

    /// <summary>
    /// Decodes <paramref name="source"/> (without the 0x00 delimiters) into <paramref name="destination"/>.
    /// </summary>
    /// <returns>False when the input isn't valid COBS (contains 0x00, a code byte points past the end) or doesn't fit.</returns>
    public static bool TryDecode(ReadOnlySpan<byte> source, Span<byte> destination, out int written)
    {
        written = 0;
        int read = 0;
        while (read < source.Length)
        {
            byte code = source[read++];
            if (code == 0)
            {
                written = 0;
                return false;
            }

            int blockLength = code - 1;
            if (read + blockLength > source.Length || written + blockLength > destination.Length)
            {
                written = 0;
                return false;
            }

            ReadOnlySpan<byte> block = source.Slice(read, blockLength);
            if (block.Contains((byte)0))
            {
                written = 0;
                return false;
            }

            block.CopyTo(destination[written..]);
            written += blockLength;
            read += blockLength;

            // A code below 0xFF implies a zero after the block, except at the very end.
            if (code != 0xFF && read < source.Length)
            {
                if (written >= destination.Length)
                {
                    written = 0;
                    return false;
                }

                destination[written++] = 0;
            }
        }

        return true;
    }

    /// <summary>Decodes into a new array, or returns null when the input isn't valid COBS.</summary>
    public static byte[]? Decode(ReadOnlySpan<byte> source)
    {
        byte[] buffer = new byte[source.Length];
        return TryDecode(source, buffer, out int n) ? buffer.AsSpan(0, n).ToArray() : null;
    }
}
