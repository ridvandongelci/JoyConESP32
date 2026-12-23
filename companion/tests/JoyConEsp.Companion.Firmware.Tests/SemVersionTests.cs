namespace JoyConEsp.Companion.Firmware.Tests;

public class SemVersionTests
{
    [Theory]
    [InlineData("1.2.3", 1, 2, 3, "", "")]
    [InlineData("v1.2.3", 1, 2, 3, "", "")]
    [InlineData("V10.20.30", 10, 20, 30, "", "")]
    [InlineData("1.0.0-alpha", 1, 0, 0, "alpha", "")]
    [InlineData("1.0.0-alpha.1", 1, 0, 0, "alpha.1", "")]
    [InlineData("1.0.0-0.3.7", 1, 0, 0, "0.3.7", "")]
    [InlineData("1.0.0-x.7.z.92", 1, 0, 0, "x.7.z.92", "")]
    [InlineData("1.0.0-x-y-z.--", 1, 0, 0, "x-y-z.--", "")]
    [InlineData("1.0.0+20130313144700", 1, 0, 0, "", "20130313144700")]
    [InlineData("1.0.0-beta+exp.sha.5114f85", 1, 0, 0, "beta", "exp.sha.5114f85")]
    [InlineData("1.0.0+21AF26D3----117B344092BD", 1, 0, 0, "", "21AF26D3----117B344092BD")]
    [InlineData("1.0.0+001", 1, 0, 0, "", "001")]
    [InlineData(" 2.0.0 ", 2, 0, 0, "", "")]
    public void ParsesValidVersions(string text, int major, int minor, int patch, string pre, string build)
    {
        Assert.True(SemVersion.TryParse(text, out var v));
        Assert.Equal(major, v.Major);
        Assert.Equal(minor, v.Minor);
        Assert.Equal(patch, v.Patch);
        Assert.Equal(pre, v.Prerelease);
        Assert.Equal(build, v.Build);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("01.1.1")]
    [InlineData("1.01.1")]
    [InlineData("1.1.01")]
    [InlineData("1.0.0-")]
    [InlineData("1.0.0+")]
    [InlineData("1.0.0-01")]
    [InlineData("1.0.0-alpha..1")]
    [InlineData("1.0.0-alpha_beta")]
    [InlineData("a.b.c")]
    [InlineData("-1.0.0")]
    [InlineData("9158e39-dirty")]
    [InlineData("1.0.0+meta+more")]
    [InlineData("99999999999.0.0")]
    [InlineData("vv1.0.0")]
    public void RejectsInvalidVersions(string text)
    {
        Assert.False(SemVersion.TryParse(text, out _));
        Assert.Throws<FormatException>(() => SemVersion.Parse(text));
    }

    [Fact]
    public void OrdersPerSpecExamples()
    {
        // semver.org §11.
        string[] ordered =
        [
            "1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0-beta.2",
            "1.0.0-beta.11", "1.0.0-rc.1", "1.0.0", "2.0.0", "2.1.0", "2.1.1",
        ];
        for (var i = 0; i < ordered.Length - 1; i++)
        {
            var a = SemVersion.Parse(ordered[i]);
            var b = SemVersion.Parse(ordered[i + 1]);
            Assert.True(a < b, $"{a} < {b}");
            Assert.True(b > a, $"{b} > {a}");
            Assert.Equal(-1, a.CompareTo(b));
        }

        var shuffled = ordered.Reverse().Select(SemVersion.Parse).Order().Select(v => v.ToString());
        Assert.Equal(ordered, shuffled);
    }

    [Fact]
    public void BuildMetadataIsIgnoredForPrecedence()
    {
        Assert.Equal(SemVersion.Parse("1.0.0+a"), SemVersion.Parse("1.0.0+b"));
        Assert.Equal(0, SemVersion.Parse("1.0.0+a").CompareTo(SemVersion.Parse("1.0.0")));
        Assert.Equal(SemVersion.Parse("1.0.0+a").GetHashCode(), SemVersion.Parse("1.0.0").GetHashCode());
        Assert.True(SemVersion.Parse("v1.0.0") == SemVersion.Parse("1.0.0"));
    }

    [Fact]
    public void ComparesLongNumericPrereleaseIdentifiers()
    {
        Assert.True(SemVersion.Parse("1.0.0-99999999999999999999") > SemVersion.Parse("1.0.0-9999999999999999999"));
        Assert.True(SemVersion.Parse("1.0.0-2") < SemVersion.Parse("1.0.0-10"));
        Assert.True(SemVersion.Parse("1.0.0-10") < SemVersion.Parse("1.0.0-a"));
    }

    [Fact]
    public void ToStringIsCanonical()
    {
        Assert.Equal("1.2.3-beta.1+abc", SemVersion.Parse("v1.2.3-beta.1+abc").ToString());
        Assert.Equal("1.2.3-beta.1", SemVersion.Parse("1.2.3-beta.1+abc").WithoutBuild().ToString());
        Assert.True(SemVersion.Parse("1.0.0-rc.1").IsPrerelease);
    }
}
