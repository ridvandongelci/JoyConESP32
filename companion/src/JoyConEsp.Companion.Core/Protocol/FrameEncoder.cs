using System.Buffers.Binary;

namespace JoyConEsp.Companion.Core.Protocol;

/// <summary>Builds wire frames: <c>0x00 COBS(type seq payload crc) 0x00</c>.</summary>
public static class FrameEncoder
{
    /// <summary>Encodes a frame including both delimiters.</summary>
    /// <exception cref="ArgumentException">The payload is larger than <see cref="ProtocolConstants.MaxPayload"/>.</exception>
    public static byte[] Encode(MessageType type, byte seq, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > ProtocolConstants.MaxPayload)
        {
            throw new ArgumentException($"Payload is {payload.Length} bytes; the maximum is {ProtocolConstants.MaxPayload}.", nameof(payload));
        }

        int bodyLength = payload.Length + ProtocolConstants.FrameOverhead;
        Span<byte> body = bodyLength <= 256 ? stackalloc byte[bodyLength] : new byte[bodyLength];
        body[0] = (byte)type;
        body[1] = seq;
        payload.CopyTo(body[2..]);
        ushort crc = Crc16Ccitt.Compute(body[..^2]);
        BinaryPrimitives.WriteUInt16LittleEndian(body[^2..], crc);

        byte[] wire = new byte[Cobs.MaxEncodedLength(bodyLength) + 2];
        wire[0] = ProtocolConstants.Delimiter;
        int n = Cobs.Encode(body, wire.AsSpan(1));
        wire[n + 1] = ProtocolConstants.Delimiter;
        return n + 2 == wire.Length ? wire : wire.AsSpan(0, n + 2).ToArray();
    }

    /// <summary>
    /// Decodes one COBS body (without delimiters). Returns null when it isn't a valid frame
    /// (bad COBS, too short, too long, or wrong CRC).
    /// </summary>
    public static Frame? TryDecodeBody(ReadOnlySpan<byte> encoded)
    {
        if (encoded.Length == 0 || encoded.Length > ProtocolConstants.MaxEncodedBody)
        {
            return null;
        }

        Span<byte> body = encoded.Length <= 512 ? stackalloc byte[encoded.Length] : new byte[encoded.Length];
        if (!Cobs.TryDecode(encoded, body, out int n) || n < ProtocolConstants.FrameOverhead || n > ProtocolConstants.MaxBody)
        {
            return null;
        }

        body = body[..n];
        ushort expected = BinaryPrimitives.ReadUInt16LittleEndian(body[^2..]);
        if (Crc16Ccitt.Compute(body[..^2]) != expected)
        {
            return null;
        }

        return new Frame((MessageType)body[0], body[1], body[2..^2].ToArray());
    }
}
