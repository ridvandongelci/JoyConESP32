using System.IO.Compression;
using JoyConEsp.Companion.Firmware.Flashing;
using JoyConEsp.Companion.Firmware.Tests.Fakes;

namespace JoyConEsp.Companion.Firmware.Tests;

public class ProtocolTests
{
    [Fact]
    public void SlipEscapesEndAndEsc()
    {
        var frame = Slip.Encode([0x01, 0xC0, 0x02, 0xDB, 0x03]);
        Assert.Equal(new byte[] { 0xC0, 0x01, 0xDB, 0xDC, 0x02, 0xDB, 0xDD, 0x03, 0xC0 }, frame);
    }

    [Fact]
    public void SlipRoundTripsRandomData()
    {
        var rng = new Random(42);
        for (var n = 0; n < 200; n++)
        {
            var data = new byte[rng.Next(0, 300)];
            rng.NextBytes(data);
            if (data.Length == 0)
            {
                continue;
            }

            var decoder = new SlipDecoder();
            byte[]? result = null;
            foreach (var b in Slip.Encode(data))
            {
                result = decoder.Push(b) ?? result;
            }

            Assert.Equal(data, result);
        }
    }

    [Fact]
    public void SlipDecoderIgnoresTextOutsideFramesAndHandlesBackToBackFrames()
    {
        var decoder = new SlipDecoder();
        var stream = new List<byte>();
        stream.AddRange("rst:0x1 (POWERON_RESET)\r\n"u8.ToArray());
        stream.AddRange(Slip.Encode([1, 2, 3]));
        stream.AddRange(Slip.Encode([4, 5]));
        stream.AddRange("noise"u8.ToArray());
        stream.AddRange(Slip.Encode([6]));
        var packets = stream.Select(decoder.Push).Where(p => p is not null).ToList();
        Assert.Equal(3, packets.Count);
        Assert.Equal(new byte[] { 1, 2, 3 }, packets[0]);
        Assert.Equal(new byte[] { 4, 5 }, packets[1]);
        Assert.Equal(new byte[] { 6 }, packets[2]);
    }

    [Fact]
    public void SlipDecoderDropsFrameWithInvalidEscape()
    {
        var decoder = new SlipDecoder();
        byte[] bad = [0xC0, 0x01, 0xDB, 0x42, 0x02, 0xC0];
        Assert.All(bad, b => Assert.Null(decoder.Push(b)));
        Assert.Equal(1, decoder.DroppedFrames);
        byte[]? good = null;
        foreach (var b in Slip.Encode([9, 9]))
        {
            good = decoder.Push(b) ?? good;
        }

        Assert.Equal(new byte[] { 9, 9 }, good);
    }

    [Fact]
    public void ChecksumIsEfXorData()
    {
        Assert.Equal(0xEFu, RomProtocol.Checksum([]));
        Assert.Equal(0x00u, RomProtocol.Checksum([0xEF]));
        Assert.Equal((uint)(0xEF ^ 0x01 ^ 0x02 ^ 0xFF), RomProtocol.Checksum([0x01, 0x02, 0xFF]));
    }

    [Fact]
    public void BuildsRequestHeader()
    {
        var p = RomProtocol.BuildRequest(RomCommand.FlashDeflData, [0xAA, 0xBB, 0xCC], 0x12345678);
        Assert.Equal(new byte[] { 0x00, 0x11, 0x03, 0x00, 0x78, 0x56, 0x34, 0x12, 0xAA, 0xBB, 0xCC }, p);
    }

    [Fact]
    public void SyncPayloadMatchesProtocol()
    {
        var s = RomProtocol.SyncPayload.ToArray();
        Assert.Equal(36, s.Length);
        Assert.Equal(new byte[] { 0x07, 0x07, 0x12, 0x20 }, s[..4]);
        Assert.All(s[4..], b => Assert.Equal(0x55, b));
    }

    [Fact]
    public void ParsesResponseAndSplitsFourStatusBytes()
    {
        byte[] packet = [0x01, 0x0A, 0x04, 0x00, 0x83, 0x1D, 0xF0, 0x00, 0x00, 0x00, 0x00, 0x00];
        var r = RomProtocol.ParseResponse(packet)!;
        Assert.Equal(RomCommand.ReadReg, r.Command);
        Assert.Equal(0x00F01D83u, r.Value);
        Assert.True(RomProtocol.TrySplitStatus(r.Data, 4, out var status, out var error, out var payload));
        Assert.Equal(0, status);
        Assert.Equal(0, error);
        Assert.Empty(payload);
    }

    [Fact]
    public void ParsesStatusErrorAndPayload()
    {
        // MD5-style reply: 32 payload bytes then status 01 07 00 00.
        var data = new byte[36];
        "0123456789abcdef0123456789abcdef"u8.CopyTo(data);
        data[32] = 1;
        data[33] = 7;
        Assert.True(RomProtocol.TrySplitStatus(data, 4, out var status, out var error, out var payload));
        Assert.Equal(1, status);
        Assert.Equal(7, error);
        Assert.Equal(32, payload.Length);
        Assert.Contains("checksum", RomProtocol.DescribeError(error), StringComparison.Ordinal);
    }

    [Fact]
    public void FallsBackToTwoStatusBytes()
    {
        Assert.True(RomProtocol.TrySplitStatus([0x00, 0x00], 4, out var status, out _, out var payload));
        Assert.Equal(0, status);
        Assert.Empty(payload);
        Assert.False(RomProtocol.TrySplitStatus([0x00], 4, out _, out _, out _));
    }

    [Theory]
    [InlineData(new byte[] { 0x00, 0x08, 0x00, 0x00, 0, 0, 0, 0 })] // request direction
    [InlineData(new byte[] { 0x01, 0x08, 0x10, 0x00, 0, 0, 0, 0, 0, 0 })] // size larger than data
    [InlineData(new byte[] { 0x01, 0x08 })] // too short
    public void RejectsNonResponses(byte[] packet) => Assert.Null(RomProtocol.ParseResponse(packet));

    [Fact]
    public void FlashImageSplitsIntoPaddedBlocks()
    {
        var data = TestPackages.FakeImage(26_144, 7); // the real bootloader size: 25 full blocks + 544 bytes
        var image = FlashImage.Create(new FirmwareImage("bootloader", "bootloader.bin", 0x1000, data, ""));

        Assert.Equal(26, image.BlockCount);
        Assert.Equal(26_144u, image.EraseSize);
        var joined = Enumerable.Range(0, image.BlockCount).SelectMany(image.Block).ToArray();
        Assert.Equal(26 * 0x400, joined.Length);
        Assert.Equal(data, joined[..data.Length]);
        Assert.All(joined[data.Length..], b => Assert.Equal(0xFF, b));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Block(26));
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(data)), image.Md5);
    }

}
