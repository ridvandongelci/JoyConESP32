using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using JoyConEsp.Companion.Firmware.Licensing;
using JoyConEsp.Companion.Firmware.Packaging;
using JoyConEsp.Companion.Firmware.Tests.Fakes;
using JoyConEsp.SignTool;

namespace JoyConEsp.Companion.Firmware.Tests;

public sealed class LicenceTests : IDisposable
{
    private const string Board = "02:4A:43:45:53:4E";
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly TempDir _dir = new();

    public void Dispose()
    {
        _key.Dispose();
        _dir.Dispose();
    }

    private LicenceVerifier Verifier(ECDsa? key = null) => new(new TrustedKeys([(key ?? _key).ExportSubjectPublicKeyInfoPem()]));

    private static LicenceDocument Doc(string board = Board, DateTimeOffset? expires = null) => new()
    {
        Id = "L-TEST-1",
        Edition = LicenceDocument.ProEdition,
        BoardId = board,
        Issued = Now.AddDays(-1),
        Expires = expires,
    };

    [Fact]
    public void Issued_licence_is_valid_for_its_board_and_unlocks_macros_and_amiibo()
    {
        byte[] lic = Licences.Issue(Doc(), _key);
        Assert.True(lic.Length <= Licences.MaxEnvelopeSize);

        var check = Verifier().Check(lic, "02:4a:43:45:53:4e", Now);
        Assert.True(check.IsValid, check.Message);
        Assert.Equal(Board, check.Document!.BoardId);
        Assert.Equal([LicensedFeature.Macros, LicensedFeature.Amiibo], check.Document.Features.Order());
    }

    [Fact]
    public void Without_a_board_any_genuine_licence_checks_out()
    {
        Assert.True(Verifier().Check(Licences.Issue(Doc(), _key), boardId: null, Now).IsValid);
    }

    [Fact]
    public void Licence_for_another_board_is_refused()
    {
        var check = Verifier().Check(Licences.Issue(Doc(), _key), "11:22:33:44:55:66", Now);
        Assert.Equal(LicenceStatus.OtherBoard, check.Status);
        Assert.Contains(Board, check.Message);
    }

    [Fact]
    public void Expired_licence_is_refused_but_still_shows_its_document()
    {
        byte[] lic = Licences.Issue(Doc(expires: Now.AddDays(30)), _key);
        Assert.True(Verifier().Check(lic, Board, Now).IsValid);

        var later = Verifier().Check(lic, Board, Now.AddDays(31));
        Assert.Equal(LicenceStatus.Expired, later.Status);
        Assert.NotNull(later.Document);
    }

    [Fact]
    public void Changing_the_board_in_a_licence_breaks_its_signature()
    {
        var env = Licences.TryParseEnvelope(Licences.Issue(Doc(), _key))!;
        string json = Encoding.UTF8.GetString(Convert.FromBase64String(env.Licence));
        string forged = json.Replace(Board, "11:22:33:44:55:66", StringComparison.Ordinal);
        var tampered = env with { Licence = Convert.ToBase64String(Encoding.UTF8.GetBytes(forged)) };

        Assert.Equal(LicenceStatus.BadSignature, Verifier().Check(tampered, "11:22:33:44:55:66", Now).Status);
    }

    [Fact]
    public void Licence_signed_with_an_unknown_key_is_refused()
    {
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] lic = Licences.Issue(Doc(), other);
        Assert.Equal(LicenceStatus.UntrustedKey, Verifier().Check(lic, Board, Now).Status);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"licence\":\"!!\",\"signature\":\"AA==\",\"keyId\":\"0011223344556677\"}")]
    public void Garbage_is_malformed(string text)
    {
        Assert.Equal(LicenceStatus.Malformed, Verifier().Check(Encoding.UTF8.GetBytes(text), Board, Now).Status);
    }

    [Fact]
    public void Unknown_format_is_malformed()
    {
        Assert.Equal(LicenceStatus.Malformed, Verifier().Check(Licences.Issue(Doc() with { Format = 2 }, _key), Board, Now).Status);
    }

    [Theory]
    [InlineData("02:4a:43:45:53:4e", "02:4A:43:45:53:4E")]
    [InlineData("024A4345534E", "02:4A:43:45:53:4E")]
    [InlineData("02-4A-43-45-53-4E", "02:4A:43:45:53:4E")]
    public void Board_ids_are_normalised(string input, string expected)
    {
        Assert.True(Licences.TryNormalizeBoardId(input, out var normalized));
        Assert.Equal(expected, normalized);
        Assert.Equal("024A4345534E", Licences.FileNameFor(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("02:4A:43:45:53")]
    [InlineData("ZZ:4A:43:45:53:4E")]
    [InlineData("00:00:00:00:00:00")]
    public void Bad_board_ids_are_rejected(string? input)
    {
        Assert.False(Licences.TryNormalizeBoardId(input, out _));
    }

    [Fact]
    public void Envelope_is_the_documented_json()
    {
        var node = JsonNode.Parse(Licences.Issue(Doc(), _key))!.AsObject();
        Assert.Equal(["licence", "signature", "keyId"], node.Select(p => p.Key));
        Assert.Equal(TrustedKeys.ComputeKeyId(_key), (string?)node["keyId"]);
        var doc = JsonNode.Parse(Convert.FromBase64String((string)node["licence"]!))!.AsObject();
        Assert.Equal(1, (int)doc["format"]!);
        Assert.Equal("pro", (string?)doc["edition"]);
        Assert.Equal(Board, (string?)doc["boardId"]);
        Assert.False(doc.ContainsKey("features"));
    }

    [Fact]
    public void SignTool_issues_and_verifies_licences()
    {
        var keys = _dir.File("keys");
        var trusted = _dir.File("trusted");
        Assert.Equal(0, SignToolCli.Run(["keygen", "--out", keys, "--name", "lic", "--public-out", trusted + Path.DirectorySeparatorChar], TextWriter.Null, TextWriter.Null));
        var key = Path.Combine(keys, "private.pem");

        var o = new StringWriter();
        Assert.Equal(0, SignToolCli.Run(["licence", "issue", "--key", key, "--board", "024a4345534e", "--expires", "2099-12-31", "--out", _dir.Path], o, TextWriter.Null));
        var file = Path.Combine(_dir.Path, "024A4345534E.lic");
        Assert.True(File.Exists(file), o.ToString());

        o = new StringWriter();
        Assert.Equal(0, SignToolCli.Run(["licence", "verify", file, "--board", Board, "--trusted", trusted], o, TextWriter.Null));
        Assert.Contains("VALID licence", o.ToString());
        Assert.Contains("expires 2099-12-31 23:59:59Z", o.ToString());

        Assert.Equal(SignToolCli.ExitFailed, SignToolCli.Run(["licence", "verify", file, "--board", "11:22:33:44:55:66", "--trusted", trusted], TextWriter.Null, TextWriter.Null));
        Assert.Equal(SignToolCli.ExitUsage, SignToolCli.Run(["licence", "issue", "--key", key, "--board", "bad", "--out", _dir.Path], TextWriter.Null, TextWriter.Null));
        Assert.Equal(SignToolCli.ExitUsage, SignToolCli.Run(["licence", "issue", "--key", key, "--board", Board, "--edition", "gold", "--out", _dir.Path], TextWriter.Null, TextWriter.Null));
        // A second issue to the same file needs --force.
        Assert.Equal(SignToolCli.ExitFailed, SignToolCli.Run(["licence", "issue", "--key", key, "--board", Board, "--out", file], TextWriter.Null, TextWriter.Null));
    }
}
