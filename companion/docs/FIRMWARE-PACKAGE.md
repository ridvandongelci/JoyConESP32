# Firmware packages, the update feed, and signing

The companion app installs only firmware that a trusted key has signed. This document defines three things:
- the package format (`.jcfw`);
- the update feed (`firmware-feed.json`);
- how signing works.

Who implements what:
- **App side:** `JoyConEsp.Companion.Firmware` (`Packaging/`, `Updates/`, `FirmwareService`).
- **Release side:** `tools/JoyConEsp.SignTool`.

## Keys

- **Algorithm:** ECDSA over NIST P-256 with SHA-256. Signatures are 64 bytes in IEEE P1363 format (`r ‖ s`, 32 bytes each), which is .NET's `DSASignatureFormat.IeeeP1363FixedFieldConcatenation`.
- **Public keys:** SubjectPublicKeyInfo (SPKI), stored as PEM (`-----BEGIN PUBLIC KEY-----`).
- **Private keys:** PKCS#8 PEM (`-----BEGIN PRIVATE KEY-----`). **Never commit a private key.** `companion/keys/` is gitignored except for `companion/keys/trusted/*.pem`.
- **Key id:** the first 8 bytes of SHA-256 over the DER-encoded SPKI, as 16 lowercase hex digits.
- **Trusted keys in the app:** every `companion/keys/trusted/*.pem` is embedded as a resource. The app accepts a signature from any of them, which lets you rotate keys: ship the new key in one app release, then start signing with it in the next.
- **Development key:** `keys/trusted/dev-<keyid>.pem` is a development key. Its private half exists only on the developer's machine (`companion/keys/dev/private.pem`, created by `SignTool keygen`). **Before shipping to real users, create a production key, put its public half in `keys/trusted/`, and remove the dev public key.** `docs/RELEASING.md` walks through this.

## Package format: `.jcfw`

A ZIP archive (deflate) containing:

| Entry | Contents |
|---|---|
| `manifest.json` | UTF-8 JSON, below |
| `manifest.sig` | 64-byte raw ECDSA signature over the **exact bytes** of `manifest.json` |
| `manifest.keyid` | 16 hex characters: the id of the signing key (ASCII, no newline) |
| `<image files>` | the binary images listed in the manifest, for example `bootloader.bin`, `partition-table.bin`, `joycon_esp.bin` |

### manifest.json

```json
{
  "format": 1,
  "product": "joyconesp",
  "version": "1.0.0",
  "chip": "esp32",
  "protocol": 1,
  "minAppVersion": "1.0.0",
  "createdUtc": "2026-12-22T10:00:00Z",
  "releaseNotes": "Markdown text, shown before installing.",
  "flash": { "mode": "dio", "freq": "40m", "size": "4MB" },
  "images": [
    { "name": "bootloader",      "file": "bootloader.bin",      "offset": 4096,  "size": 26000,   "sha256": "<64 hex>" },
    { "name": "partition-table", "file": "partition-table.bin", "offset": 32768, "size": 3072,    "sha256": "<64 hex>" },
    { "name": "app",             "file": "joycon_esp.bin",      "offset": 65536, "size": 1316448, "sha256": "<64 hex>" }
  ]
}
```

### The app's checks, in order

Any failure rejects the package with a specific reason.

1. **Structure.** The ZIP has the three manifest entries. Total uncompressed size is at most 16 MiB (zip-bomb protection). No entry path contains `..`, `/` or `\`.
2. **Signature.**
   - The key id must name a trusted key; otherwise the reason is `UntrustedKey`.
   - The signature must verify over the raw `manifest.json` bytes; otherwise the reason is `BadSignature`.
3. **Manifest parse.**
   - `format == 1`, `product == "joyconesp"` and `chip == "esp32"`; otherwise `Malformed` or `WrongChip`.
   - `version` must be valid SemVer 2.0.
4. **App version.** `minAppVersion` must be ≤ the running app's version; otherwise `AppTooOld`, and the user is told to update the app first.
5. **Images.** For each image:
   - the file exists in the archive;
   - its size matches;
   - its SHA-256 matches (otherwise `HashMismatch`);
   - its offset is 4 KiB-aligned, except the bootloader at 0x1000;
   - images don't overlap and fit inside the declared flash size;
   - an `app` image exists at 0x10000.
6. **Protocol.** `protocol` must be one the app supports; otherwise `ProtocolUnsupported`.

**Developer mode** (Settings → Advanced, off by default) allows installing a package whose signing key is untrusted, after a clear warning. Hash checks still apply. Unsigned raw `.bin` files are never accepted.

## Update feed: `firmware-feed.json`

The app fetches the feed from a configurable URL (`AppSettings.FirmwareFeedUrl`), with a default set in `UpdateEndpoints` (`https://doncon.axonarcade.com/firmware-feed.json`). It checks when it starts and downloads a newer package into its cache right away; when the feed can't be reached it uses the newest downloaded package, or else the bundled one. A detached signature sits next to it: `firmware-feed.json.sig` (64-byte raw signature) and `firmware-feed.json.keyid`.

```json
{
  "format": 1,
  "generatedUtc": "2026-12-22T10:00:00Z",
  "firmware": [
    {
      "version": "1.0.0",
      "channel": "stable",
      "protocol": 1,
      "minAppVersion": "1.0.0",
      "url": "https://example.com/joyconesp-1.0.0.jcfw",
      "size": 812345,
      "sha256": "<64 hex of the .jcfw file>",
      "releaseNotes": "…",
      "publishedUtc": "2026-12-22T10:00:00Z"
    }
  ]
}
```

- **Channels:** `stable` and `beta`. A user on beta sees both.
- **Picking an update:** the newest version whose `minAppVersion` is ≤ the app's version and whose `protocol` the app supports.
- **Downloads:**
  - Use HTTPS only; `http://` URLs are refused.
  - Download to a temporary file, then check its size and SHA-256 against the feed entry.
  - Then run the full package checks above.
  - Only then move it to `%LocalAppData%\JoyConESP\firmware\`.
- **Downgrades:** the app never installs an older version than the board has, unless the user explicitly picks "reinstall / older version".
- **Offline:** every app build bundles the firmware it was built with, as `firmware/joyconesp-<version>.jcfw` next to the executable. Setup and recovery work without internet.

## App updates

The app updates itself with Velopack (`docs/RELEASING.md`). Velopack checks its packages' SHA-256 hashes on its own. For production, also Authenticode-sign the executables and `Setup.exe`, so Windows SmartScreen trusts them.
