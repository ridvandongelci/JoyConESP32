namespace JoyConEsp.Companion.Firmware.Flashing;

/// <summary>
/// SLIP framing (RFC 1055) as used by the Espressif serial bootloader: every packet is wrapped in
/// 0xC0 bytes; 0xC0 inside the packet becomes 0xDB 0xDC and 0xDB becomes 0xDB 0xDD.
/// </summary>
public static class Slip
{
    /// <summary>Frame delimiter.</summary>
    public const byte End = 0xC0;

    /// <summary>Escape byte.</summary>
    public const byte Esc = 0xDB;

    /// <summary>Escaped <see cref="End"/> (follows <see cref="Esc"/>).</summary>
    public const byte EscEnd = 0xDC;

    /// <summary>Escaped <see cref="Esc"/> (follows <see cref="Esc"/>).</summary>
    public const byte EscEsc = 0xDD;

    /// <summary>Wraps <paramref name="packet"/> in a SLIP frame, including both delimiters.</summary>
    public static byte[] Encode(ReadOnlySpan<byte> packet)
    {
        var extra = 0;
        foreach (var b in packet)
        {
            if (b is End or Esc)
            {
                extra++;
            }
        }

        var frame = new byte[packet.Length + extra + 2];
        var i = 0;
        frame[i++] = End;
        foreach (var b in packet)
        {
            switch (b)
            {
                case End:
                    frame[i++] = Esc;
                    frame[i++] = EscEnd;
                    break;
                case Esc:
                    frame[i++] = Esc;
                    frame[i++] = EscEsc;
                    break;
                default:
                    frame[i++] = b;
                    break;
            }
        }

        frame[i] = End;
        return frame;
    }
}

/// <summary>
/// Incremental SLIP decoder. Bytes outside a frame (boot messages, noise) are ignored;
/// a frame with an invalid escape sequence is dropped.
/// </summary>
public sealed class SlipDecoder
{
    private readonly List<byte> _buffer = new(64);
    private readonly int _maxFrameLength;
    private bool _inFrame;
    private bool _escape;
    private bool _corrupt;

    /// <summary>Creates a decoder that drops frames longer than <paramref name="maxFrameLength"/>.</summary>
    public SlipDecoder(int maxFrameLength = 64 * 1024) => _maxFrameLength = maxFrameLength;

    /// <summary>Number of frames dropped because of bad escapes or excessive length.</summary>
    public int DroppedFrames { get; private set; }

    /// <summary>Forgets any partial frame.</summary>
    public void Reset()
    {
        _buffer.Clear();
        _inFrame = false;
        _escape = false;
        _corrupt = false;
    }

    /// <summary>
    /// Feeds one byte. Returns a complete packet (without delimiters) when <paramref name="b"/>
    /// ends a frame, otherwise null.
    /// </summary>
    public byte[]? Push(byte b)
    {
        if (!_inFrame)
        {
            if (b == Slip.End)
            {
                _inFrame = true;
                _buffer.Clear();
                _escape = false;
                _corrupt = false;
            }

            return null;
        }

        if (b == Slip.End)
        {
            if (_buffer.Count == 0 && !_corrupt)
            {
                // Two delimiters in a row: the first one ended an earlier (empty) frame
                // or we joined mid-stream. Treat this one as the start.
                return null;
            }

            var ok = !_corrupt && !_escape;
            var packet = ok ? _buffer.ToArray() : null;
            if (!ok)
            {
                DroppedFrames++;
            }

            _inFrame = false;
            _buffer.Clear();
            _escape = false;
            _corrupt = false;
            return packet;
        }

        if (_corrupt)
        {
            return null;
        }

        if (_escape)
        {
            _escape = false;
            switch (b)
            {
                case Slip.EscEnd:
                    Append(Slip.End);
                    break;
                case Slip.EscEsc:
                    Append(Slip.Esc);
                    break;
                default:
                    _corrupt = true;
                    break;
            }

            return null;
        }

        if (b == Slip.Esc)
        {
            _escape = true;
            return null;
        }

        Append(b);
        return null;
    }

    private void Append(byte b)
    {
        if (_buffer.Count >= _maxFrameLength)
        {
            _corrupt = true;
            return;
        }

        _buffer.Add(b);
    }
}
