using System.Text;

namespace JoyConEsp.Companion.Core.Protocol;

/// <summary>One thing the <see cref="FrameReader"/> found in the byte stream: a frame or a line of text.</summary>
public readonly record struct FrameReaderItem
{
    private FrameReaderItem(Frame? frame, string? text)
    {
        Frame = frame;
        Text = text;
    }

    /// <summary>The decoded frame, or null for text.</summary>
    public Frame? Frame { get; }

    /// <summary>A line of plain text (no newline), or null for a frame.</summary>
    public string? Text { get; }

    /// <summary>True when this item is a frame.</summary>
    public bool IsFrame => Frame is not null;

    /// <summary>Creates a frame item.</summary>
    public static FrameReaderItem ForFrame(Frame frame) => new(frame, null);

    /// <summary>Creates a text item.</summary>
    public static FrameReaderItem ForText(string text) => new(null, text);
}

/// <summary>
/// Splits the incoming byte stream into frames and text (docs/PROTOCOL.md, "Receiving").
/// Feed it bytes as they arrive; everything that isn't a valid frame comes out as text lines.
/// Not thread-safe: use it from one reader loop.
/// </summary>
/// <remarks>
/// Every frame starts with 0x00, so bytes that don't follow a 0x00 can't be a frame and are
/// passed straight to the text decoder (the board's text console never sends 0x00). Bytes
/// that follow a 0x00 are held until the next 0x00; if that never comes (the board went back
/// to text mode), call <see cref="FlushIdle(List{FrameReaderItem})"/> after a quiet period.
/// </remarks>
public sealed class FrameReader
{
    /// <summary>Longest text line before it is emitted without a newline.</summary>
    public const int MaxLineLength = 1024;

    private readonly byte[] _pending = new byte[ProtocolConstants.MaxEncodedBody + 1];
    private readonly List<byte> _line = new(128);
    private int _pendingLength;
    private bool _afterDelimiter;

    /// <summary>Number of complete frames decoded so far.</summary>
    public long FramesDecoded { get; private set; }

    /// <summary>Number of delimited chunks that failed COBS or CRC checks.</summary>
    public long BadFrames { get; private set; }

    /// <summary>True when bytes are buffered that haven't been emitted yet.</summary>
    public bool HasPending => _pendingLength > 0 || _line.Count > 0;

    /// <summary>Processes <paramref name="data"/> and returns what was found.</summary>
    public List<FrameReaderItem> Feed(ReadOnlySpan<byte> data)
    {
        var items = new List<FrameReaderItem>();
        Feed(data, items);
        return items;
    }

    /// <summary>Processes <paramref name="data"/>, appending what was found to <paramref name="output"/>.</summary>
    public void Feed(ReadOnlySpan<byte> data, List<FrameReaderItem> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        foreach (byte b in data)
        {
            if (b == ProtocolConstants.Delimiter)
            {
                CompletePending(output);
                _afterDelimiter = true;
                continue;
            }

            if (!_afterDelimiter)
            {
                AppendText(b, output);
                continue;
            }

            _pending[_pendingLength++] = b;
            if (_pendingLength > ProtocolConstants.MaxEncodedBody)
            {
                // Too long to be a frame: it's text (or garbage) after all.
                SpillPendingAsText(output);
                _afterDelimiter = false;
            }
        }
    }

    /// <summary>
    /// Call when no bytes arrived for a while (about 100 ms): emits buffered bytes that
    /// never got a closing 0x00 as text, plus any partial line.
    /// </summary>
    public List<FrameReaderItem> FlushIdle()
    {
        var items = new List<FrameReaderItem>();
        FlushIdle(items);
        return items;
    }

    /// <inheritdoc cref="FlushIdle()"/>
    public void FlushIdle(List<FrameReaderItem> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (_pendingLength > 0)
        {
            SpillPendingAsText(output);
            _afterDelimiter = false;
        }

        EmitLine(output);
    }

    /// <summary>Forgets all buffered bytes.</summary>
    public void Reset()
    {
        _pendingLength = 0;
        _line.Clear();
        _afterDelimiter = false;
    }

    private void CompletePending(List<FrameReaderItem> output)
    {
        if (_pendingLength == 0)
        {
            return;
        }

        Frame? frame = FrameEncoder.TryDecodeBody(_pending.AsSpan(0, _pendingLength));
        if (frame is not null)
        {
            _pendingLength = 0;
            FramesDecoded++;
            EmitLine(output); // text before a frame ends at the frame
            output.Add(FrameReaderItem.ForFrame(frame));
            return;
        }

        BadFrames++;
        SpillPendingAsText(output);
        EmitLine(output);
    }

    private void SpillPendingAsText(List<FrameReaderItem> output)
    {
        int n = _pendingLength;
        _pendingLength = 0;
        for (int i = 0; i < n; i++)
        {
            AppendText(_pending[i], output);
        }
    }

    private void AppendText(byte b, List<FrameReaderItem> output)
    {
        if (b == (byte)'\n')
        {
            EmitLine(output);
            return;
        }

        _line.Add(b);
        if (_line.Count >= MaxLineLength)
        {
            EmitLine(output);
        }
    }

    private void EmitLine(List<FrameReaderItem> output)
    {
        if (_line.Count == 0)
        {
            return;
        }

        string? text = TextSanitizer.Clean(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_line));
        _line.Clear();
        if (text is not null)
        {
            output.Add(FrameReaderItem.ForText(text));
        }
    }
}

/// <summary>Turns raw serial bytes into a readable log line.</summary>
internal static class TextSanitizer
{
    /// <summary>
    /// Decodes UTF-8, strips ANSI colour codes and control characters. Returns null for
    /// blank lines and a short placeholder for binary garbage.
    /// </summary>
    public static string? Clean(ReadOnlySpan<byte> bytes)
    {
        string decoded = Encoding.UTF8.GetString(bytes);
        var sb = new StringBuilder(decoded.Length);
        int bad = 0;
        for (int i = 0; i < decoded.Length; i++)
        {
            char c = decoded[i];
            if (c == '\u001B')
            {
                // ESC [ params letter
                if (i + 1 < decoded.Length && decoded[i + 1] == '[')
                {
                    i += 2;
                    while (i < decoded.Length && !char.IsAsciiLetter(decoded[i]))
                    {
                        i++;
                    }
                }

                continue;
            }

            if (c == '\t')
            {
                sb.Append(' ');
            }
            else if (c == '\r')
            {
                // dropped
            }
            else if (char.IsControl(c) || c == '\uFFFD')
            {
                bad++;
            }
            else
            {
                sb.Append(c);
            }
        }

        string text = sb.ToString().Trim();
        if (bad > 0 && bad * 4 >= Math.Max(1, decoded.Length))
        {
            return $"<{bytes.Length} bytes of unreadable data>";
        }

        return text.Length == 0 ? null : text;
    }
}
