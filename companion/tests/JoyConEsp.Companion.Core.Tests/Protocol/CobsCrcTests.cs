using JoyConEsp.Companion.Core.Protocol;

namespace JoyConEsp.Companion.Core.Tests.Protocol;

public class CobsCrcTests
{
    [Fact]
    public void Crc_check_value()
    {
        Assert.Equal(0x29B1, Crc16Ccitt.Compute("123456789"u8));
    }

    [Fact]
    public void Crc_of_ping_example()
    {
        Assert.Equal(0x2BC8, Crc16Ccitt.Compute([0x02, 0x05]));
    }

    [Fact]
    public void Crc_update_in_pieces_matches()
    {
        ushort a = Crc16Ccitt.Update(Crc16Ccitt.Update(Crc16Ccitt.InitialValue, "1234"u8), "56789"u8);
        Assert.Equal(0x29B1, a);
    }

    [Theory]
    [InlineData("", "01")]
    [InlineData("00", "0101")]
    [InlineData("0000", "010101")]
    [InlineData("1122", "031122")]
    [InlineData("11220033", "0311220233")]
    [InlineData("11000000", "02110101 01")]
    [InlineData("020505C82B", "06020505C82B")]
    [InlineData("0205C82B", "050205C82B")]
    public void Cobs_known_vectors(string input, string expected)
    {
        byte[] raw = TestUtil.Hex(input);
        byte[] enc = Cobs.Encode(raw);
        Assert.Equal(TestUtil.Hex(expected), enc);
        Assert.Equal(raw, Cobs.Decode(enc));
    }

    [Fact]
    public void Cobs_254_nonzero_bytes_uses_full_block()
    {
        byte[] raw = Enumerable.Range(1, 254).Select(i => (byte)i).ToArray();
        byte[] enc = Cobs.Encode(raw);
        Assert.Equal(256, enc.Length);
        Assert.Equal(0xFF, enc[0]);
        Assert.DoesNotContain((byte)0, enc);
        Assert.Equal(raw, Cobs.Decode(enc));
    }

    [Fact]
    public void Cobs_255_nonzero_bytes()
    {
        byte[] raw = Enumerable.Range(0, 255).Select(i => (byte)(i % 255 + 1)).ToArray();
        byte[] enc = Cobs.Encode(raw);
        Assert.DoesNotContain((byte)0, enc);
        Assert.True(enc.Length <= Cobs.MaxEncodedLength(raw.Length));
        Assert.Equal(raw, Cobs.Decode(enc));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(253)]
    [InlineData(254)]
    [InlineData(255)]
    [InlineData(600)]
    [InlineData(1204)]
    public void Cobs_round_trips_random_and_zero_heavy(int length)
    {
        var rng = new Random(length);
        byte[] random = new byte[length];
        rng.NextBytes(random);
        byte[] zeros = new byte[length];
        byte[] mixed = Enumerable.Range(0, length).Select(i => i % 3 == 0 ? (byte)0 : (byte)i).ToArray();
        foreach (byte[] raw in new[] { random, zeros, mixed })
        {
            byte[] enc = Cobs.Encode(raw);
            Assert.DoesNotContain((byte)0, enc);
            Assert.True(enc.Length <= Cobs.MaxEncodedLength(length));
            Assert.Equal(raw, Cobs.Decode(enc));
        }
    }

    [Theory]
    [InlineData("0511")]          // code points past the end
    [InlineData("021100")]        // contains zero
    [InlineData("00")]
    public void Cobs_rejects_invalid_input(string input)
    {
        Assert.Null(Cobs.Decode(TestUtil.Hex(input)));
    }

    [Fact]
    public void Ping_example_on_the_wire()
    {
        byte[] wire = FrameEncoder.Encode(MessageType.Ping, 5, []);
        Assert.Equal(TestUtil.Hex("00 05 02 05 C8 2B 00"), wire);
    }

    [Fact]
    public void Max_payload_frame_round_trips()
    {
        byte[] payload = new byte[ProtocolConstants.MaxPayload];
        new Random(1).NextBytes(payload);
        payload[10] = 0;
        byte[] wire = FrameEncoder.Encode(MessageType.AmiiboData, 200, payload);
        Frame f = Assert.Single(new FrameReader().Feed(wire)).Frame!;
        Assert.Equal(MessageType.AmiiboData, f.Type);
        Assert.Equal(200, f.Seq);
        Assert.Equal(payload, f.Payload);
    }

    [Fact]
    public void Oversized_payload_is_refused()
    {
        Assert.Throws<ArgumentException>(() => FrameEncoder.Encode(MessageType.Log, 0, new byte[ProtocolConstants.MaxPayload + 1]));
    }

    [Fact]
    public void Bad_crc_is_not_a_frame()
    {
        byte[] wire = FrameEncoder.Encode(MessageType.Ping, 5, []);
        wire[^2] ^= 0x01;
        Assert.Null(FrameEncoder.TryDecodeBody(wire.AsSpan(1, wire.Length - 2)));
    }

    [Fact]
    public void Too_short_body_is_not_a_frame()
    {
        Assert.Null(FrameEncoder.TryDecodeBody(Cobs.Encode([0x02, 0x05, 0xC8])));
    }
}
