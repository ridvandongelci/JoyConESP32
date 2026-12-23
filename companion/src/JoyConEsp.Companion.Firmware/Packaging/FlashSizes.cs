using System.Globalization;

namespace JoyConEsp.Companion.Firmware.Packaging;

/// <summary>Parses ESP-IDF flash size strings ("4MB", "512KB").</summary>
public static class FlashSizes
{
    /// <summary>Parses "1MB".."128MB" or "256KB"/"512KB" (case-insensitive). Sizes must be powers of two.</summary>
    public static bool TryParse(string? text, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var s = text.Trim().ToUpperInvariant();
        long unit;
        if (s.EndsWith("MB", StringComparison.Ordinal))
        {
            unit = 1L << 20;
        }
        else if (s.EndsWith("KB", StringComparison.Ordinal))
        {
            unit = 1L << 10;
        }
        else
        {
            return false;
        }

        if (!long.TryParse(s.AsSpan(0, s.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0 || n > 1 << 17)
        {
            return false;
        }

        var value = n * unit;
        if ((value & (value - 1)) != 0 || value < 256 * 1024 || value > 128L << 20)
        {
            return false;
        }

        bytes = value;
        return true;
    }

    /// <summary>"4MB" / "512KB" as ESP-IDF writes it.</summary>
    public static string Format(long bytes) => bytes % (1 << 20) == 0
        ? string.Create(CultureInfo.InvariantCulture, $"{bytes >> 20}MB")
        : string.Create(CultureInfo.InvariantCulture, $"{bytes >> 10}KB");
}
