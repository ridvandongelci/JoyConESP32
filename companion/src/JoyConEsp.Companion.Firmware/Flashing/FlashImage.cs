namespace JoyConEsp.Companion.Firmware.Flashing;

/// <summary>
/// A flash image prepared for the ROM's uncompressed FLASH_BEGIN/FLASH_DATA commands. It is split into
/// <see cref="RomProtocol.FlashWriteSize"/> blocks, with the last one padded with 0xFF (as esptool does;
/// writing 0xFF into erased flash changes nothing). It also holds the MD5 the chip must report afterwards.
/// </summary>
internal sealed class FlashImage
{
    public const int BlockSize = RomProtocol.FlashWriteSize;

    private FlashImage(FirmwareImage image)
    {
        Image = image;
        Md5 = Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(image.Data));
    }

    public FirmwareImage Image { get; }

    /// <summary>MD5 of the image, lowercase hex.</summary>
    public string Md5 { get; }

    public int Length => Image.Data.Length;

    /// <summary>Number of FLASH_DATA blocks.</summary>
    public int BlockCount => (Length + BlockSize - 1) / BlockSize;

    /// <summary>What FLASH_BEGIN erases: the image size; the ESP32 ROM rounds it up to whole 4 KiB sectors.</summary>
    public uint EraseSize => (uint)Length;

    public static FlashImage Create(FirmwareImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Data.Length == 0)
        {
            throw new ArgumentException($"Image '{image.Name}' is empty.", nameof(image));
        }

        return new FlashImage(image);
    }

    /// <summary>Block <paramref name="seq"/>, padded with 0xFF to <see cref="BlockSize"/>.</summary>
    public byte[] Block(int seq)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(seq);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(seq, BlockCount);
        var block = new byte[BlockSize];
        var start = seq * BlockSize;
        var n = Math.Min(BlockSize, Length - start);
        Image.Data.AsSpan(start, n).CopyTo(block);
        block.AsSpan(n).Fill(0xFF);
        return block;
    }
}
