using System.Text;
using JoyConEsp.Companion.Core.Protocol;

namespace JoyConEsp.Companion.Core.Tests.Protocol;

public class FrameReaderTests
{
    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    [Fact]
    public void Frames_and_text_between_them()
    {
        byte[] stream = Concat(
            Encoding.ASCII.GetBytes("ets Jun  8 2016\r\nrst:0x1 (POWERON)\r\n"),
            FrameEncoder.Encode(MessageType.Pong, 1, Payloads.EncodePong(42)),
            Encoding.ASCII.GetBytes("W (99) BT: raw print\n"),
            FrameEncoder.Encode(MessageType.Rumble, 2, [128]));

        List<FrameReaderItem> items = new FrameReader().Feed(stream);
        Assert.Equal(["ets Jun  8 2016", "rst:0x1 (POWERON)"], items.Take(2).Select(i => i.Text));
        Assert.Equal(MessageType.Pong, items[2].Frame!.Type);
        Assert.Equal("W (99) BT: raw print", items[3].Text);
        Assert.Equal(MessageType.Rumble, items[4].Frame!.Type);
        Assert.Equal(5, items.Count);
    }

    [Fact]
    public void Byte_by_byte_feeding_gives_the_same_result()
    {
        byte[] stream = Concat(
            Encoding.ASCII.GetBytes("hello\n"),
            FrameEncoder.Encode(MessageType.Status, 9, new byte[34]),
            FrameEncoder.Encode(MessageType.Log, 10, Payloads.EncodeLog(Device.DeviceLogLevel.Info, "I (1) x: y")));

        var reader = new FrameReader();
        var items = new List<FrameReaderItem>();
        foreach (byte b in stream)
        {
            reader.Feed([b], items);
        }

        Assert.Equal("hello", items[0].Text);
        Assert.Equal(MessageType.Status, items[1].Frame!.Type);
        Assert.Equal(MessageType.Log, items[2].Frame!.Type);
        Assert.Equal(3, items.Count);
    }

    [Fact]
    public void Text_inside_a_frame_corrupts_it_into_text_and_the_next_frame_survives()
    {
        byte[] frame = FrameEncoder.Encode(MessageType.Pong, 1, Payloads.EncodePong(0x01020304));
        byte[] broken = Concat(frame[..4], Encoding.ASCII.GetBytes("BTDM: oops\n"), frame[4..]);
        byte[] stream = Concat(broken, FrameEncoder.Encode(MessageType.Pong, 2, Payloads.EncodePong(7)));

        var reader = new FrameReader();
        List<FrameReaderItem> items = reader.Feed(stream);
        Frame good = Assert.Single(items, i => i.IsFrame).Frame!;
        Assert.Equal(2, good.Seq);
        Assert.True(reader.BadFrames >= 1);
        Assert.Contains(items, i => i.Text?.Contains("BTDM: oops", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void Plain_text_mode_emits_lines_without_any_zero()
    {
        var reader = new FrameReader();
        List<FrameReaderItem> items = reader.Feed(Encoding.ASCII.GetBytes("JoyConESP console ready, type 'help'\nusage: amiibo load"));
        Assert.Equal("JoyConESP console ready, type 'help'", Assert.Single(items).Text);
        Assert.True(reader.HasPending);
        Assert.Equal("usage: amiibo load", Assert.Single(reader.FlushIdle()).Text);
        Assert.False(reader.HasPending);
    }

    [Fact]
    public void Text_after_last_frame_needs_idle_flush()
    {
        var reader = new FrameReader();
        byte[] stream = Concat(FrameEncoder.Encode(MessageType.Ack, 3, [4, 0]), Encoding.ASCII.GetBytes("back in text mode\nmore"));
        List<FrameReaderItem> items = reader.Feed(stream);
        Assert.Single(items);
        List<FrameReaderItem> flushed = reader.FlushIdle();
        Assert.Equal(["back in text mode", "more"], flushed.Select(i => i.Text));

        // After the flush, text lines come out immediately again.
        Assert.Equal("next", Assert.Single(reader.Feed("next\n"u8)).Text);
    }

    [Fact]
    public void Empty_frames_are_ignored()
    {
        Assert.Empty(new FrameReader().Feed([0, 0, 0, 0]));
    }

    [Fact]
    public void Overlong_chunk_spills_as_text()
    {
        var reader = new FrameReader();
        byte[] junk = Enumerable.Repeat((byte)'x', ProtocolConstants.MaxEncodedBody + 50).ToArray();
        List<FrameReaderItem> items = reader.Feed(Concat([0], junk, "\n"u8.ToArray()));
        Assert.All(items, i => Assert.False(i.IsFrame));
        Assert.Equal(junk.Length, items.Sum(i => i.Text!.Length));
    }

    [Fact]
    public void Ansi_codes_and_carriage_returns_are_stripped()
    {
        Assert.Equal("I (5) app: hi", Assert.Single(new FrameReader().Feed("\u001b[0;32mI (5) app: hi\u001b[0m\r\n"u8)).Text);
    }

    [Fact]
    public void Binary_garbage_becomes_a_placeholder()
    {
        string text = Assert.Single(new FrameReader().Feed([0x01, 0x02, 0x03, 0x04, 0x05, (byte)'\n'])).Text!;
        Assert.StartsWith("<", text, StringComparison.Ordinal);
    }
}
