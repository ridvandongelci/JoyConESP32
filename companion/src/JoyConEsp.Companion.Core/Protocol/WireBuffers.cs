using System.Buffers.Binary;
using System.Text;

namespace JoyConEsp.Companion.Core.Protocol;

/// <summary>Little-endian reader over a payload. Throws <see cref="ProtocolException"/> on short data.</summary>
internal ref struct WireReader
{
    private readonly ReadOnlySpan<byte> _data;
    private readonly string _what;
    private int _pos;

    public WireReader(ReadOnlySpan<byte> data, string what)
    {
        _data = data;
        _what = what;
        _pos = 0;
    }

    public readonly int Remaining => _data.Length - _pos;

    public byte U8() => Take(1)[0];

    public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

    public short S16() => BinaryPrimitives.ReadInt16LittleEndian(Take(2));

    public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

    public ReadOnlySpan<byte> Bytes(int n) => Take(n);

    public ReadOnlySpan<byte> Rest() => Take(Remaining);

    public string Str8()
    {
        int n = U8();
        return Encoding.UTF8.GetString(Take(n));
    }

    private ReadOnlySpan<byte> Take(int n)
    {
        if (n < 0 || _pos + n > _data.Length)
        {
            throw new ProtocolException($"{_what} payload is too short ({_data.Length} bytes).");
        }

        ReadOnlySpan<byte> s = _data.Slice(_pos, n);
        _pos += n;
        return s;
    }
}

/// <summary>Little-endian writer into a growable buffer.</summary>
internal sealed class WireWriter
{
    private readonly List<byte> _buf;

    public WireWriter(int capacity = 32) => _buf = new List<byte>(capacity);

    public WireWriter U8(byte v)
    {
        _buf.Add(v);
        return this;
    }

    public WireWriter U16(ushort v)
    {
        Span<byte> s = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(s, v);
        return Bytes(s);
    }

    public WireWriter S16(short v)
    {
        Span<byte> s = stackalloc byte[2];
        BinaryPrimitives.WriteInt16LittleEndian(s, v);
        return Bytes(s);
    }

    public WireWriter U32(uint v)
    {
        Span<byte> s = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(s, v);
        return Bytes(s);
    }

    public WireWriter Bytes(ReadOnlySpan<byte> b)
    {
        foreach (byte x in b)
        {
            _buf.Add(x);
        }

        return this;
    }

    /// <summary>u8 length + UTF-8 bytes, truncated to 255 bytes.</summary>
    public WireWriter Str8(string s)
    {
        byte[] b = Encoding.UTF8.GetBytes(s);
        int n = Math.Min(b.Length, 255);
        U8((byte)n);
        return Bytes(b.AsSpan(0, n));
    }

    public byte[] ToArray() => _buf.ToArray();
}
