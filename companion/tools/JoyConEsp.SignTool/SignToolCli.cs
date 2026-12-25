using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using JoyConEsp.Companion.Firmware;
using JoyConEsp.Companion.Firmware.Licensing;
using JoyConEsp.Companion.Firmware.Packaging;
using JoyConEsp.Companion.Firmware.Updates;

namespace JoyConEsp.SignTool;

/// <summary>
/// The SignTool command line: <c>keygen</c>, <c>pack</c>, <c>resign</c>, <c>feed</c>, <c>verify</c>, <c>keyid</c>, <c>licence</c>.
/// Exit codes: 0 success, 1 usage error, 2 failure (verification failed, file problems).
/// </summary>
public static class SignToolCli
{
    /// <summary>Success.</summary>
    public const int ExitOk = 0;

    /// <summary>Bad command line.</summary>
    public const int ExitUsage = 1;

    /// <summary>The operation failed.</summary>
    public const int ExitFailed = 2;

    private const string Help = """
        ESPCon SignTool - signs firmware packages and the update feed (docs/RELEASING.md).

        Usage:
          SignTool keygen --out <dir> [--name dev] [--public-out <file|dir>] [--force]
              Creates an ECDSA P-256 key pair: <dir>/private.pem (PKCS#8) and <dir>/public.pem.
              The public key is also written to companion/keys/trusted/<name>-<keyid>.pem
              (or --public-out). Refuses to overwrite a private key unless --force.

          SignTool pack --build <idf build dir> --key <private.pem> --out <file.jcfw|dir>
                        [--version x.y.z] [--notes notes.md] [--min-app 1.0.0] [--protocol 1]
                        [--chip esp32] [--allow-version-mismatch]
              Builds a signed .jcfw from an ESP-IDF build (flasher_args.json). The version defaults
              to the one embedded in the app image (PROJECT_VER); the package version must match
              what the firmware reports, unless --allow-version-mismatch.

          SignTool resign <file.jcfw> --key <new private.pem> --out <file.jcfw|dir> [--trusted <dir>] [--force]
              Re-signs a package with another key (key rotation). The package is verified first against
              --trusted (the keys that signed it; default: companion/keys/trusted); its manifest and images
              are kept byte for byte, so the firmware and its hashes don't change.

          SignTool feed --feed <firmware-feed.json> --key <private.pem> --add <file.jcfw>
                        --url <https url of the .jcfw> [--channel stable|beta] [--trusted <dir>]
              Creates or updates the feed (replacing an entry with the same version and channel)
              and writes firmware-feed.json.sig and firmware-feed.json.keyid next to it.

          SignTool verify <file.jcfw|firmware-feed.json> [--trusted <dir>]
              Verifies a package or a feed against the trusted keys (default: companion/keys/trusted,
              else the keys built into this tool) and prints a summary.

          SignTool keyid <key.pem>
              Prints the key id of a public or private key.

          SignTool licence issue --key <licence private.pem> --board <AA:BB:CC:DD:EE:FF> --out <file.lic|dir>
                        [--edition pro] [--expires yyyy-mm-dd] [--id <licence id>]
              Issues a signed licence for one board (docs/LICENSING.md). The board id is the chip id
              the app shows on the Licence page. Use a licence key, never the firmware key.

          SignTool licence verify <file.lic> [--board <id>] [--trusted <dir>]
              Checks a licence against the trusted licence keys (default: companion/keys/licence-trusted,
              else the keys built into this tool) and prints it.

        Exit codes: 0 success, 1 usage error, 2 failure.
        """;

    /// <summary>Runs the tool.</summary>
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help" or "/?")
        {
            stdout.WriteLine(Help);
            return args.Length == 0 ? ExitUsage : ExitOk;
        }

        try
        {
            var parsed = Args.Parse(args.Skip(1));
            if (parsed.Has("help") || parsed.Has("h"))
            {
                stdout.WriteLine(Help);
                return ExitOk;
            }

            return args[0] switch
            {
                "keygen" => KeyGen(parsed, stdout),
                "pack" => Pack(parsed, stdout, stderr),
                "resign" => Resign(parsed, stdout),
                "feed" => Feed(parsed, stdout),
                "verify" => Verify(parsed, stdout, stderr),
                "keyid" => KeyId(parsed, stdout),
                "licence" or "license" => Licence(parsed, stdout),
                _ => throw new UsageException($"Unknown command '{args[0]}'."),
            };
        }
        catch (UsageException ex)
        {
            stderr.WriteLine($"error: {ex.Message}");
            stderr.WriteLine("Run 'SignTool --help' for usage.");
            return ExitUsage;
        }
        catch (FirmwarePackageException ex)
        {
            stderr.WriteLine($"INVALID ({ex.Reason}): {ex.Message}");
            return ExitFailed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or CryptographicException or System.Text.Json.JsonException or KeyNotFoundException)
        {
            stderr.WriteLine($"error: {ex.Message}");
            return ExitFailed;
        }
    }

    private static int KeyGen(Args a, TextWriter o)
    {
        a.AllowOnly("out", "name", "public-out", "force");
        a.NoPositional();
        var outDir = Path.GetFullPath(a.Required("out"));
        var name = a.Get("name") ?? "dev";
        if (!FirmwarePackageReader.IsSafeEntryName(name) || name.Contains(' ', StringComparison.Ordinal))
        {
            throw new UsageException("--name must be a simple name such as 'dev' or 'release2027'.");
        }

        var privatePath = Path.Combine(outDir, "private.pem");
        if (File.Exists(privatePath) && !a.Has("force"))
        {
            throw new InvalidOperationException($"{privatePath} already exists. Refusing to overwrite a private key (use --force if you really mean it).");
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var keyId = TrustedKeys.ComputeKeyId(key);
        Directory.CreateDirectory(outDir);
        File.WriteAllText(privatePath, key.ExportPkcs8PrivateKeyPem() + "\n", new UTF8Encoding(false));
        var publicPem = key.ExportSubjectPublicKeyInfoPem() + "\n";
        var localPublic = Path.Combine(outDir, "public.pem");
        File.WriteAllText(localPublic, publicPem, new UTF8Encoding(false));

        string? trustedPath = null;
        var publicOut = a.Get("public-out");
        if (publicOut is not null)
        {
            trustedPath = Directory.Exists(publicOut) || publicOut.EndsWith('/') || publicOut.EndsWith('\\')
                ? Path.Combine(publicOut, $"{name}-{keyId}.pem")
                : publicOut;
        }
        else if (FindCompanionRoot() is { } root)
        {
            trustedPath = Path.Combine(root, "keys", "trusted", $"{name}-{keyId}.pem");
        }

        if (trustedPath is not null)
        {
            trustedPath = Path.GetFullPath(trustedPath);
            Directory.CreateDirectory(Path.GetDirectoryName(trustedPath)!);
            File.WriteAllText(trustedPath, publicPem, new UTF8Encoding(false));
        }

        o.WriteLine($"Key id:      {keyId}");
        o.WriteLine($"Private key: {privatePath}   (NEVER commit or share this file)");
        o.WriteLine($"Public key:  {localPublic}");
        if (trustedPath is not null)
        {
            o.WriteLine($"Trusted key: {trustedPath}   (commit this; the app embeds every keys/trusted/*.pem)");
        }
        else
        {
            o.WriteLine("Trusted key: not written (companion folder not found; pass --public-out).");
        }

        return ExitOk;
    }

    private static int Pack(Args a, TextWriter o, TextWriter e)
    {
        a.AllowOnly("build", "key", "out", "version", "notes", "min-app", "protocol", "chip", "allow-version-mismatch");
        a.NoPositional();
        var build = EspIdfBuild.Load(a.Required("build"));
        using var key = LoadPrivateKey(a.Required("key"));

        var chip = a.Get("chip") ?? FirmwareManifest.SupportedChip;
        if (chip != FirmwareManifest.SupportedChip)
        {
            throw new UsageException($"--chip {chip} isn't supported; ESPCon firmware packages are for '{FirmwareManifest.SupportedChip}' only.");
        }

        if (!string.IsNullOrEmpty(build.Chip) && build.Chip != chip)
        {
            throw new InvalidOperationException($"The build is for '{build.Chip}', not '{chip}'. Run 'idf.py set-target {chip}' and rebuild.");
        }

        var versionText = a.Get("version") ?? build.AppDescVersion ?? build.ProjectVersion
            ?? throw new UsageException("Couldn't find the firmware version in the build; pass --version.");
        if (!SemVersion.TryParse(versionText, out var version))
        {
            throw new UsageException($"The firmware version '{versionText}' isn't SemVer (x.y.z). Set PROJECT_VER in CMakeLists.txt, rebuild, or pass --version.");
        }

        if (build.AppDescVersion is { } embedded && (!SemVersion.TryParse(embedded, out var ev) || ev != version))
        {
            var msg = $"The app image reports version '{embedded}' (PROJECT_VER) but the package version is '{version}'. " +
                      "After flashing, the companion checks that the board reports the package version.";
            if (!a.Has("allow-version-mismatch"))
            {
                throw new InvalidOperationException(msg + " Rebuild with PROJECT_VER set, or pass --allow-version-mismatch for a test package.");
            }

            e.WriteLine($"warning: {msg}");
        }

        var minAppText = a.Get("min-app") ?? "1.0.0";
        if (!SemVersion.TryParse(minAppText, out var minApp))
        {
            throw new UsageException($"--min-app '{minAppText}' isn't a valid version.");
        }

        var protocolText = a.Get("protocol") ?? "1";
        if (!int.TryParse(protocolText, NumberStyles.None, CultureInfo.InvariantCulture, out var protocol) || protocol < 1)
        {
            throw new UsageException($"--protocol '{protocolText}' must be a positive number.");
        }

        if (!FlashSizes.TryParse(build.FlashSize, out _))
        {
            throw new InvalidOperationException($"Unsupported flash size '{build.FlashSize}' in flasher_args.json.");
        }

        if (!build.Images.Any(i => i.Name == "app" && i.Offset == 0x10000))
        {
            throw new InvalidOperationException("The build has no app image at 0x10000.");
        }

        var notes = a.Get("notes") is { } notesPath ? File.ReadAllText(notesPath, Encoding.UTF8).Trim() : string.Empty;
        foreach (var w in build.Warnings)
        {
            e.WriteLine($"warning: {w}");
        }

        var manifest = new FirmwareManifest
        {
            Format = FirmwareManifest.CurrentFormat,
            Product = FirmwareManifest.ProductId,
            Version = version.ToString(),
            Chip = chip,
            Protocol = protocol,
            MinAppVersion = minApp.ToString(),
            CreatedUtc = CreatedTimestamp(),
            ReleaseNotes = notes,
            Flash = new FirmwareManifestFlash { Mode = build.FlashMode, Freq = build.FlashFrequency, Size = build.FlashSize },
            Images = build.Images.Select(i => new FirmwareManifestImage { Name = i.Name, File = i.FileName, Offset = i.Offset }).ToList(),
        };

        var outArg = a.Required("out");
        var outPath = Directory.Exists(outArg) || outArg.EndsWith('/') || outArg.EndsWith('\\')
            ? Path.Combine(outArg, FirmwareFeedClient.CacheFileName(version.ToString()))
            : outArg;
        outPath = Path.GetFullPath(outPath);

        var files = build.Images.ToDictionary(i => i.FileName, i => i.Data, StringComparer.Ordinal);
        var keyId = FirmwarePackageWriter.Write(outPath, manifest, files, key);

        // Read it back exactly as the app would (with this key trusted), as a sanity check.
        var self = new TrustedKeys([key.ExportSubjectPublicKeyInfoPem()]);
        var package = new FirmwarePackageReader(self, appVersion: null, supportedProtocols: null).Read(outPath);

        o.WriteLine($"Packed {outPath}");
        o.WriteLine($"  size {new FileInfo(outPath).Length} bytes, sha256 {Sha256File(outPath)}");
        PrintPackage(o, package, trusted: null);
        o.WriteLine($"  signed with key {keyId}");
        return ExitOk;
    }

    private static int Feed(Args a, TextWriter o)
    {
        a.AllowOnly("feed", "key", "add", "url", "channel", "trusted");
        a.NoPositional();
        var feedPath = Path.GetFullPath(a.Required("feed"));
        using var key = LoadPrivateKey(a.Required("key"));
        var packagePath = Path.GetFullPath(a.Required("add"));
        var urlText = a.Required("url");
        if (!Uri.TryCreate(urlText, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
        {
            throw new UsageException("--url must be an absolute https:// URL (the app refuses anything else).");
        }

        var channel = (a.Get("channel") ?? "stable").ToLowerInvariant();
        if (channel is not ("stable" or "beta"))
        {
            throw new UsageException("--channel must be 'stable' or 'beta'.");
        }

        // The package must verify against the signing key or the repo's trusted keys.
        var pems = new List<string> { key.ExportSubjectPublicKeyInfoPem() };
        var trustedDir = a.Get("trusted") ?? (FindCompanionRoot() is { } root ? Path.Combine(root, "keys", "trusted") : null);
        if (trustedDir is not null && Directory.Exists(trustedDir))
        {
            pems.AddRange(Directory.EnumerateFiles(trustedDir, "*.pem").Select(File.ReadAllText));
        }

        var keys = new TrustedKeys(pems);
        var package = new FirmwarePackageReader(keys, appVersion: null, supportedProtocols: null).Read(packagePath);

        FirmwareFeedDocument doc;
        if (File.Exists(feedPath))
        {
            doc = FirmwareJson.DeserializeFeed(File.ReadAllBytes(feedPath));
            if (doc.Format != FirmwareFeedDocument.CurrentFormat)
            {
                throw new InvalidOperationException($"{feedPath} has format {doc.Format}; expected {FirmwareFeedDocument.CurrentFormat}.");
            }
        }
        else
        {
            doc = new FirmwareFeedDocument { Format = FirmwareFeedDocument.CurrentFormat };
        }

        var entries = doc.Firmware ?? [];
        var version = SemVersion.Parse(package.Version);
        entries.RemoveAll(x => SemVersion.TryParse(x.Version, out var v) && v == version && string.Equals(x.Channel, channel, StringComparison.OrdinalIgnoreCase));
        var now = Now();
        entries.Add(new FirmwareFeedEntry
        {
            Version = package.Version,
            Channel = channel,
            Protocol = package.ProtocolVersion,
            MinAppVersion = package.MinAppVersion,
            Url = url.AbsoluteUri,
            Size = new FileInfo(packagePath).Length,
            Sha256 = Sha256File(packagePath),
            ReleaseNotes = package.ReleaseNotes,
            PublishedUtc = now,
        });
        doc.Firmware = entries
            .OrderByDescending(x => SemVersion.TryParse(x.Version, out var v) ? v : default)
            .ThenBy(x => x.Channel, StringComparer.Ordinal)
            .ToList();
        doc.GeneratedUtc = now;

        var bytes = FirmwareJson.SerializeFeed(doc);
        var signature = FirmwarePackageWriter.Sign(bytes, key);
        var keyId = TrustedKeys.ComputeKeyId(key);
        Directory.CreateDirectory(Path.GetDirectoryName(feedPath)!);
        WriteAtomic(feedPath, bytes);
        WriteAtomic(feedPath + UpdateEndpoints.SignatureSuffix, signature);
        WriteAtomic(feedPath + UpdateEndpoints.KeyIdSuffix, Encoding.ASCII.GetBytes(keyId));

        o.WriteLine($"Updated {feedPath} ({doc.Firmware.Count} entries), signed with key {keyId}");
        o.WriteLine($"  added {package.Version} ({channel}) -> {url.AbsoluteUri}");
        o.WriteLine($"  upload together: {Path.GetFileName(feedPath)}, {Path.GetFileName(feedPath)}{UpdateEndpoints.SignatureSuffix}, {Path.GetFileName(feedPath)}{UpdateEndpoints.KeyIdSuffix}, {Path.GetFileName(packagePath)}");
        return ExitOk;
    }

    private static int Verify(Args a, TextWriter o, TextWriter e)
    {
        a.AllowOnly("trusted");
        if (a.Positional.Count != 1)
        {
            throw new UsageException("verify takes exactly one file.");
        }

        var path = Path.GetFullPath(a.Positional[0]);
        var (keys, source) = LoadTrusted(a.Get("trusted"));
        o.WriteLine($"Trusted keys ({source}): {(keys.Count == 0 ? "none" : string.Join(", ", keys.KeyIds))}");

        if (string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase))
        {
            var sigPath = path + UpdateEndpoints.SignatureSuffix;
            var keyIdPath = path + UpdateEndpoints.KeyIdSuffix;
            if (!File.Exists(sigPath) || !File.Exists(keyIdPath))
            {
                throw new InvalidOperationException($"{Path.GetFileName(sigPath)} and {Path.GetFileName(keyIdPath)} must sit next to the feed.");
            }

            var doc = FirmwareFeedClient.VerifyFeed(File.ReadAllBytes(path), File.ReadAllBytes(sigPath), File.ReadAllText(keyIdPath), keys);
            var releases = FirmwareFeedClient.ParseReleases(doc);
            o.WriteLine($"VALID feed {path}");
            o.WriteLine($"  signed by {File.ReadAllText(keyIdPath).Trim()}, generated {doc.GeneratedUtc:u}, {doc.Firmware?.Count ?? 0} entries ({releases.Count} valid)");
            foreach (var r in releases)
            {
                o.WriteLine($"  {r.Version,-14} {r.Channel,-7} protocol {r.ProtocolVersion}  minApp {r.MinAppVersion}  {r.Size} bytes  {r.Url}");
            }

            if (releases.Count != (doc.Firmware?.Count ?? 0))
            {
                e.WriteLine("warning: some feed entries are invalid and will be ignored by the app.");
            }

            return ExitOk;
        }

        var package = new FirmwarePackageReader(keys, appVersion: null, supportedProtocols: null).Read(path);
        o.WriteLine($"VALID package {path}");
        PrintPackage(o, package, trusted: true);
        return ExitOk;
    }

    private static int Resign(Args a, TextWriter o)
    {
        a.AllowOnly("key", "out", "trusted", "force");
        if (a.Positional.Count != 1)
        {
            throw new UsageException("resign takes exactly one .jcfw file.");
        }

        var input = Path.GetFullPath(a.Positional[0]);
        var (oldKeys, source) = LoadTrusted(a.Get("trusted"));
        var original = new FirmwarePackageReader(oldKeys, appVersion: null, supportedProtocols: null).Read(input);
        o.WriteLine($"Verified {input} (version {original.Version}, key {original.KeyId}, trusted keys from {source})");

        using var key = LoadPrivateKey(a.Required("key"));
        var outPath = Path.GetFullPath(a.Required("out"));
        if (Directory.Exists(outPath))
        {
            outPath = Path.Combine(outPath, Path.GetFileName(input));
        }

        if (string.Equals(outPath, input, StringComparison.OrdinalIgnoreCase))
        {
            throw new UsageException("--out must not be the input file.");
        }

        if (File.Exists(outPath) && !a.Has("force"))
        {
            throw new InvalidOperationException($"{outPath} exists; pass --force to overwrite it.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        var temp = outPath + ".tmp";
        string keyId;
        try
        {
            using (var inStream = File.OpenRead(input))
            using (var outStream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                keyId = FirmwarePackageWriter.Resign(inStream, outStream, key);
            }

            // Check the result with only the new key: same firmware, new signature.
            var newKeys = new TrustedKeys([key.ExportSubjectPublicKeyInfoPem()]);
            var resigned = new FirmwarePackageReader(newKeys, appVersion: null, supportedProtocols: null).Read(temp);
            if (resigned.Version != original.Version || resigned.Images.Count != original.Images.Count
                || !resigned.Images.Zip(original.Images).All(p => p.First.Sha256 == p.Second.Sha256 && p.First.Offset == p.Second.Offset))
            {
                throw new InvalidOperationException("The re-signed package does not match the original.");
            }

            File.Move(temp, outPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }

        o.WriteLine($"Re-signed {outPath}");
        o.WriteLine($"  key {original.KeyId} -> {keyId}, size {new FileInfo(outPath).Length} bytes, sha256 {Sha256File(outPath)}");
        return ExitOk;
    }

    private static int KeyId(Args a, TextWriter o)
    {
        a.AllowOnly();
        if (a.Positional.Count != 1)
        {
            throw new UsageException("keyid takes exactly one PEM file.");
        }

        using var key = TrustedKeys.ImportPem(File.ReadAllText(a.Positional[0]));
        o.WriteLine(TrustedKeys.ComputeKeyId(key));
        return ExitOk;
    }

    private static int Licence(Args a, TextWriter o)
    {
        string sub = a.Positional.Count > 0 ? a.Positional[0] : throw new UsageException("licence needs 'issue' or 'verify'.");
        return sub switch
        {
            "issue" => LicenceIssue(a, o),
            "verify" => LicenceVerify(a, o),
            _ => throw new UsageException($"Unknown licence command '{sub}'. Use 'issue' or 'verify'."),
        };
    }

    private static int LicenceIssue(Args a, TextWriter o)
    {
        a.AllowOnly("key", "board", "out", "edition", "expires", "id", "force");
        if (a.Positional.Count != 1)
        {
            throw new UsageException($"Unexpected argument '{a.Positional[1]}'.");
        }

        if (!Licences.TryNormalizeBoardId(a.Required("board"), out var board))
        {
            throw new UsageException("--board must be the board's chip id, such as AA:BB:CC:DD:EE:FF (12 hex digits).");
        }

        var edition = a.Get("edition") ?? LicenceDocument.ProEdition;
        if (edition != LicenceDocument.ProEdition)
        {
            throw new UsageException($"--edition '{edition}' isn't known; the app knows '{LicenceDocument.ProEdition}'.");
        }

        DateTimeOffset? expires = null;
        if (a.Get("expires") is { } exp)
        {
            if (!DateTime.TryParseExact(exp, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                throw new UsageException("--expires must be a date such as 2027-12-31.");
            }

            // The end of that day, UTC.
            expires = new DateTimeOffset(day.Date.AddDays(1).AddSeconds(-1), TimeSpan.Zero);
        }

        var issued = Now();
        if (expires <= issued)
        {
            throw new UsageException("--expires is in the past.");
        }

        var id = a.Get("id") ?? Licences.NewId(issued);
        if (id.Length is 0 or > 64 || id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
        {
            throw new UsageException("--id may only hold letters, digits, '-', '_' and '.', up to 64 characters.");
        }

        var doc = new LicenceDocument { Id = id, Edition = edition, BoardId = board, Issued = issued, Expires = expires };
        using var key = LoadPrivateKey(a.Required("key"));
        var envelope = Licences.Issue(doc, key);

        var outPath = Path.GetFullPath(a.Required("out"));
        if (Directory.Exists(outPath))
        {
            outPath = Path.Combine(outPath, Licences.FileNameFor(board) + ".lic");
        }

        if (File.Exists(outPath) && !a.Has("force"))
        {
            throw new InvalidOperationException($"{outPath} exists; pass --force to overwrite it.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        WriteAtomic(outPath, envelope);
        o.WriteLine($"Issued licence {id} ({edition}) for board {board}{(expires is { } e ? $", expires {e:u}" : "")}");
        o.WriteLine($"  signed by {TrustedKeys.ComputeKeyId(key)}, {envelope.Length} bytes");
        o.WriteLine($"  {outPath}");
        return ExitOk;
    }

    private static int LicenceVerify(Args a, TextWriter o)
    {
        a.AllowOnly("board", "trusted");
        if (a.Positional.Count != 2)
        {
            throw new UsageException("licence verify takes exactly one file.");
        }

        var path = Path.GetFullPath(a.Positional[1]);
        var (keys, source) = LoadTrustedLicenceKeys(a.Get("trusted"));
        o.WriteLine($"Trusted licence keys ({source}): {(keys.Count == 0 ? "none" : string.Join(", ", keys.KeyIds))}");

        var bytes = File.ReadAllBytes(path);
        var check = new LicenceVerifier(keys).Check(bytes, a.Get("board"), DateTimeOffset.UtcNow);
        if (check.Document is { } d)
        {
            o.WriteLine($"  licence {d.Id}, edition {d.Edition}, board {d.BoardId}, issued {d.Issued:u}, {(d.Expires is { } e ? $"expires {e:u}" : "never expires")}");
            o.WriteLine($"  unlocks: {string.Join(", ", d.Features)}");
        }

        if (!check.IsValid)
        {
            o.WriteLine($"INVALID ({check.Status}): {check.Message}");
            return ExitFailed;
        }

        o.WriteLine($"VALID licence {path}");
        return ExitOk;
    }

    private static (TrustedKeys Keys, string Source) LoadTrustedLicenceKeys(string? dir)
    {
        if (dir is not null)
        {
            return (TrustedKeys.FromDirectory(dir), Path.GetFullPath(dir));
        }

        if (FindCompanionRoot() is { } root && Directory.Exists(Path.Combine(root, "keys", "licence-trusted")))
        {
            var d = Path.Combine(root, "keys", "licence-trusted");
            return (TrustedKeys.FromDirectory(d), d);
        }

        return (TrustedKeys.LoadEmbeddedLicenceKeys(), "built in");
    }

    private static void PrintPackage(TextWriter o, FirmwarePackage p, bool? trusted)
    {
        o.WriteLine($"  version {p.Version}, chip esp32, protocol {p.ProtocolVersion}, minAppVersion {p.MinAppVersion}, created {p.CreatedUtc:u}");
        o.WriteLine($"  flash {p.FlashMode} {p.FlashFrequency} {p.FlashSize}");
        if (trusted == true)
        {
            o.WriteLine($"  key {p.KeyId} (trusted)");
        }

        foreach (var i in p.Images)
        {
            o.WriteLine($"  0x{i.Offset:X6}  {i.Name,-16} {i.FileName,-22} {i.Data.Length,9} bytes  sha256 {i.Sha256}");
        }

        if (!string.IsNullOrWhiteSpace(p.ReleaseNotes))
        {
            o.WriteLine($"  release notes: {p.ReleaseNotes.Split('\n')[0].Trim()}{(p.ReleaseNotes.Contains('\n', StringComparison.Ordinal) ? " …" : "")}");
        }
    }

    private static (TrustedKeys Keys, string Source) LoadTrusted(string? dir)
    {
        if (dir is not null)
        {
            return (TrustedKeys.FromDirectory(dir), Path.GetFullPath(dir));
        }

        if (FindCompanionRoot() is { } root && Directory.Exists(Path.Combine(root, "keys", "trusted")))
        {
            var d = Path.Combine(root, "keys", "trusted");
            return (TrustedKeys.FromDirectory(d), d);
        }

        return (TrustedKeys.LoadEmbedded(), "built in");
    }

    private static ECDsa LoadPrivateKey(string path)
    {
        var pem = File.ReadAllText(path);
        if (!pem.Contains("PRIVATE KEY", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{path} isn't a private key (expected '-----BEGIN PRIVATE KEY-----').");
        }

        return TrustedKeys.ImportPem(pem);
    }

    /// <summary>Finds the companion folder (contains JoyConEsp.Companion.slnx) from the current directory or the tool's location.</summary>
    internal static string? FindCompanionRoot()
    {
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var d = new DirectoryInfo(start); d is not null; d = d.Parent)
            {
                if (File.Exists(Path.Combine(d.FullName, "JoyConEsp.Companion.slnx")))
                {
                    return d.FullName;
                }

                if (File.Exists(Path.Combine(d.FullName, "companion", "JoyConEsp.Companion.slnx")))
                {
                    return Path.Combine(d.FullName, "companion");
                }
            }
        }

        return null;
    }

    private static DateTimeOffset Now()
    {
        var n = DateTimeOffset.UtcNow;
        return new DateTimeOffset(n.Year, n.Month, n.Day, n.Hour, n.Minute, n.Second, TimeSpan.Zero);
    }

    private static DateTimeOffset CreatedTimestamp()
    {
        // Reproducible builds: honour SOURCE_DATE_EPOCH when set.
        var epoch = Environment.GetEnvironmentVariable("SOURCE_DATE_EPOCH");
        return long.TryParse(epoch, NumberStyles.None, CultureInfo.InvariantCulture, out var s)
            ? DateTimeOffset.FromUnixTimeSeconds(s)
            : Now();
    }

    private static string Sha256File(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
    }

    private sealed class UsageException(string message) : Exception(message);

    /// <summary>Minimal "--name value" / "--flag" / positional parser.</summary>
    private sealed class Args
    {
        private static readonly HashSet<string> Flags = ["force", "allow-version-mismatch", "help", "h"];
        private readonly Dictionary<string, string?> _options = new(StringComparer.Ordinal);

        public List<string> Positional { get; } = [];

        public static Args Parse(IEnumerable<string> args)
        {
            var result = new Args();
            using var it = args.GetEnumerator();
            while (it.MoveNext())
            {
                var arg = it.Current;
                if (arg.StartsWith("--", StringComparison.Ordinal) || (arg.StartsWith('-') && arg.Length == 2 && !char.IsDigit(arg[1])))
                {
                    var name = arg.TrimStart('-');
                    string? value = null;
                    var eq = name.IndexOf('=', StringComparison.Ordinal);
                    if (eq >= 0)
                    {
                        value = name[(eq + 1)..];
                        name = name[..eq];
                    }
                    else if (!Flags.Contains(name))
                    {
                        if (!it.MoveNext())
                        {
                            throw new UsageException($"--{name} needs a value.");
                        }

                        value = it.Current;
                    }

                    if (!result._options.TryAdd(name, value))
                    {
                        throw new UsageException($"--{name} given twice.");
                    }
                }
                else
                {
                    result.Positional.Add(arg);
                }
            }

            return result;
        }

        public bool Has(string name) => _options.ContainsKey(name);

        public string? Get(string name) => _options.TryGetValue(name, out var v) ? v : null;

        public string Required(string name) => Get(name) is { Length: > 0 } v ? v : throw new UsageException($"--{name} is required.");

        public void NoPositional()
        {
            if (Positional.Count > 0)
            {
                throw new UsageException($"Unexpected argument '{Positional[0]}'.");
            }
        }

        public void AllowOnly(params string[] names)
        {
            foreach (var key in _options.Keys)
            {
                if (!names.Contains(key) && key is not ("help" or "h"))
                {
                    throw new UsageException($"Unknown option --{key}.");
                }
            }
        }
    }
}
