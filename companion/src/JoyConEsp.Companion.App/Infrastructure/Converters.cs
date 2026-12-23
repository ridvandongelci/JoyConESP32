using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace JoyConEsp.Companion.App.Infrastructure;

/// <summary>
/// "Truthy" → Visible. Truthy: true, non-null, non-empty string/collection, non-zero number.
/// ConverterParameter "Invert" flips it; "Hidden" uses Hidden instead of Collapsed.
/// </summary>
public sealed class VisibleWhenConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        string p = parameter as string ?? "";
        bool truthy = IsTruthy(value);
        if (p.Contains("Invert", StringComparison.OrdinalIgnoreCase)) truthy = !truthy;
        if (truthy) return Visibility.Visible;
        return p.Contains("Hidden", StringComparison.OrdinalIgnoreCase) ? Visibility.Hidden : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    public static bool IsTruthy(object? value) => value switch
    {
        null => false,
        bool b => b,
        string s => s.Length > 0,
        int i => i != 0,
        long l => l != 0,
        double d => d != 0,
        float f => f != 0,
        uint u => u != 0,
        ICollection c => c.Count > 0,
        _ => true,
    };
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}

/// <summary>Enum value == ConverterParameter (by name) → true. ConvertBack picks the enum value (for radio buttons).</summary>
public sealed class EnumEqualsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is null || parameter is null) return false;
        return string.Equals(value.ToString(), parameter.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is true && parameter is not null)
        {
            var enumType = Nullable.GetUnderlyingType(targetType) ?? targetType;
            if (enumType.IsEnum) return Enum.Parse(enumType, parameter.ToString()!, ignoreCase: true);
        }
        return Binding.DoNothing;
    }
}

/// <summary>Enum value == ConverterParameter → Visible.</summary>
public sealed class EnumVisibleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is null || parameter is null) return Visibility.Collapsed;
        var names = parameter.ToString()!.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool invert = names.Length > 0 && names[0] == "!";
        bool match = names.Any(n => string.Equals(value.ToString(), n, StringComparison.OrdinalIgnoreCase));
        if (invert) match = !match;
        return match ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>0x00RRGGBB (uint) → SolidColorBrush.</summary>
public sealed class RgbToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        uint rgb = value switch
        {
            uint u => u,
            int i => (uint)i,
            string s when ColorUtil.TryParseHex(s, out var parsed) => parsed,
            _ => 0x808080,
        };
        var brush = new SolidColorBrush(ColorUtil.ToColor(rgb));
        brush.Freeze();
        return brush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>0..1 → "42 %".</summary>
public sealed class PercentConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        double d = value switch { double x => x, float f => f, int i => i, _ => 0 };
        return d.ToString("P0", CultureInfo.CurrentCulture);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Multiplies a number by ConverterParameter (for drawing offsets).</summary>
public sealed class ScaleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        double d = value switch { double x => x, float f => f, int i => i, _ => 0 };
        double k = double.TryParse(parameter as string, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : 1;
        return d * k;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public static class ColorUtil
{
    public static Color ToColor(uint rgb) =>
        Color.FromRgb((byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));

    public static uint FromColor(Color c) => ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;

    public static string ToHex(uint rgb) => $"#{rgb & 0xFFFFFF:X6}";

    public static bool TryParseHex(string? text, out uint rgb)
    {
        rgb = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim().TrimStart('#');
        if (s.Length == 3) s = string.Concat(s.Select(c => new string(c, 2)));
        return s.Length == 6 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rgb);
    }
}
