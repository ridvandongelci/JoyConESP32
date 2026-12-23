using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace JoyConEsp.Companion.Firmware;

/// <summary>
/// A Semantic Versioning 2.0.0 version (https://semver.org): <c>MAJOR.MINOR.PATCH[-prerelease][+build]</c>.
/// A leading <c>v</c> or <c>V</c> is tolerated when parsing ("v1.2.3").
/// </summary>
/// <remarks>
/// Ordering follows the spec's precedence rules: build metadata is ignored, a pre-release
/// version sorts before the release, and pre-release identifiers compare numerically when
/// both are numeric and in ASCII order otherwise. Equality is consistent with ordering, so
/// <c>1.0.0+a == 1.0.0+b</c>.
/// </remarks>
public readonly struct SemVersion : IEquatable<SemVersion>, IComparable<SemVersion>, IComparable
{
    private readonly string? _prerelease;
    private readonly string? _build;

    /// <summary>Creates a version. Throws <see cref="ArgumentException"/> if a part is invalid.</summary>
    public SemVersion(int major, int minor, int patch, string? prerelease = null, string? build = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(major);
        ArgumentOutOfRangeException.ThrowIfNegative(minor);
        ArgumentOutOfRangeException.ThrowIfNegative(patch);
        if (!string.IsNullOrEmpty(prerelease) && !ValidIdentifiers(prerelease, numericNoLeadingZero: true))
        {
            throw new ArgumentException($"'{prerelease}' is not a valid pre-release tag.", nameof(prerelease));
        }

        if (!string.IsNullOrEmpty(build) && !ValidIdentifiers(build, numericNoLeadingZero: false))
        {
            throw new ArgumentException($"'{build}' is not valid build metadata.", nameof(build));
        }

        Major = major;
        Minor = minor;
        Patch = patch;
        _prerelease = string.IsNullOrEmpty(prerelease) ? null : prerelease;
        _build = string.IsNullOrEmpty(build) ? null : build;
    }

    /// <summary>Major version.</summary>
    public int Major { get; }

    /// <summary>Minor version.</summary>
    public int Minor { get; }

    /// <summary>Patch version.</summary>
    public int Patch { get; }

    /// <summary>Pre-release tag without the dash ("beta.2"), or an empty string.</summary>
    public string Prerelease => _prerelease ?? string.Empty;

    /// <summary>Build metadata without the plus ("abc123"), or an empty string.</summary>
    public string Build => _build ?? string.Empty;

    /// <summary>True when the version has a pre-release tag.</summary>
    public bool IsPrerelease => _prerelease is not null;

    /// <summary>Parses a version. Throws <see cref="FormatException"/> if it isn't valid SemVer 2.0.</summary>
    public static SemVersion Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return TryParse(text, out var v) ? v : throw new FormatException($"'{text}' is not a valid version (expected MAJOR.MINOR.PATCH, for example 1.2.3).");
    }

    /// <summary>Parses a version; returns false if <paramref name="text"/> isn't valid SemVer 2.0.</summary>
    public static bool TryParse([NotNullWhen(true)] string? text, out SemVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var s = text.Trim().AsSpan();
        if (s.Length > 0 && (s[0] == 'v' || s[0] == 'V'))
        {
            s = s[1..];
        }

        string? build = null;
        var plus = s.IndexOf('+');
        if (plus >= 0)
        {
            build = s[(plus + 1)..].ToString();
            s = s[..plus];
            if (!ValidIdentifiers(build, numericNoLeadingZero: false))
            {
                return false;
            }
        }

        string? pre = null;
        var dash = s.IndexOf('-');
        if (dash >= 0)
        {
            pre = s[(dash + 1)..].ToString();
            s = s[..dash];
            if (!ValidIdentifiers(pre, numericNoLeadingZero: true))
            {
                return false;
            }
        }

        Span<Range> parts = stackalloc Range[4];
        if (s.Split(parts, '.') != 3)
        {
            return false;
        }

        if (!TryParseCore(s[parts[0]], out var major) || !TryParseCore(s[parts[1]], out var minor) || !TryParseCore(s[parts[2]], out var patch))
        {
            return false;
        }

        version = new SemVersion(major, minor, patch, pre, build);
        return true;
    }

    private static bool TryParseCore(ReadOnlySpan<char> s, out int value)
    {
        value = 0;
        if (s.Length == 0 || (s.Length > 1 && s[0] == '0'))
        {
            return false;
        }

        foreach (var c in s)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool ValidIdentifiers(string ids, bool numericNoLeadingZero)
    {
        if (ids.Length == 0)
        {
            return false;
        }

        foreach (var id in ids.Split('.'))
        {
            if (id.Length == 0)
            {
                return false;
            }

            var numeric = true;
            foreach (var c in id)
            {
                var digit = c is >= '0' and <= '9';
                if (!digit && !(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '-'))
                {
                    return false;
                }

                numeric &= digit;
            }

            if (numericNoLeadingZero && numeric && id.Length > 1 && id[0] == '0')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Compares by SemVer precedence (build metadata ignored).</summary>
    public int CompareTo(SemVersion other)
    {
        var c = Major.CompareTo(other.Major);
        if (c != 0)
        {
            return c;
        }

        c = Minor.CompareTo(other.Minor);
        if (c != 0)
        {
            return c;
        }

        c = Patch.CompareTo(other.Patch);
        if (c != 0)
        {
            return c;
        }

        return ComparePrerelease(_prerelease, other._prerelease);
    }

    private static int ComparePrerelease(string? a, string? b)
    {
        if (a is null)
        {
            return b is null ? 0 : 1;
        }

        if (b is null)
        {
            return -1;
        }

        var x = a.Split('.');
        var y = b.Split('.');
        for (var i = 0; i < Math.Min(x.Length, y.Length); i++)
        {
            var xn = IsNumeric(x[i]);
            var yn = IsNumeric(y[i]);
            int c;
            if (xn && yn)
            {
                // Arbitrarily long numbers: no leading zeros, so longer means larger.
                c = x[i].Length != y[i].Length ? x[i].Length.CompareTo(y[i].Length) : string.CompareOrdinal(x[i], y[i]);
            }
            else if (xn)
            {
                c = -1;
            }
            else if (yn)
            {
                c = 1;
            }
            else
            {
                c = string.CompareOrdinal(x[i], y[i]);
            }

            if (c != 0)
            {
                return Math.Sign(c);
            }
        }

        return x.Length.CompareTo(y.Length);
    }

    private static bool IsNumeric(string s)
    {
        foreach (var c in s)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public int CompareTo(object? obj) => obj switch
    {
        null => 1,
        SemVersion v => CompareTo(v),
        _ => throw new ArgumentException("Object is not a SemVersion.", nameof(obj)),
    };

    /// <summary>True when both have the same precedence (build metadata ignored).</summary>
    public bool Equals(SemVersion other) => CompareTo(other) == 0;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is SemVersion v && Equals(v);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, _prerelease);

    /// <summary>The canonical text, without a leading "v" ("1.2.3-beta.1+abc").</summary>
    public override string ToString()
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");
        if (_prerelease is not null)
        {
            sb.Append('-').Append(_prerelease);
        }

        if (_build is not null)
        {
            sb.Append('+').Append(_build);
        }

        return sb.ToString();
    }

    /// <summary>The version without build metadata ("1.2.3-beta.1").</summary>
    public SemVersion WithoutBuild() => new(Major, Minor, Patch, _prerelease);

    /// <summary>Precedence equality.</summary>
    public static bool operator ==(SemVersion left, SemVersion right) => left.Equals(right);

    /// <summary>Precedence inequality.</summary>
    public static bool operator !=(SemVersion left, SemVersion right) => !left.Equals(right);

    /// <summary>Lower precedence.</summary>
    public static bool operator <(SemVersion left, SemVersion right) => left.CompareTo(right) < 0;

    /// <summary>Higher precedence.</summary>
    public static bool operator >(SemVersion left, SemVersion right) => left.CompareTo(right) > 0;

    /// <summary>Lower or equal precedence.</summary>
    public static bool operator <=(SemVersion left, SemVersion right) => left.CompareTo(right) <= 0;

    /// <summary>Higher or equal precedence.</summary>
    public static bool operator >=(SemVersion left, SemVersion right) => left.CompareTo(right) >= 0;
}
