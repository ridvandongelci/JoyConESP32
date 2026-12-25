# Signing keys

The companion app installs only firmware whose manifest is signed by a key it trusts
(see `docs/FIRMWARE-PACKAGE.md`). Keys are ECDSA P-256. A key id is the first 8 bytes of
SHA-256 over the public key's DER SubjectPublicKeyInfo, as 16 hex digits.

| Path | What | In git? |
|---|---|---|
| `keys/trusted/*.pem` | Public firmware keys. **Every file here is compiled into the app** and trusted. | Yes |
| `keys/licence-trusted/*.pem` | Public **licence** keys (docs/LICENSING.md). Compiled into the app; they verify licences, never firmware. | Yes |
| `keys/<anything else>` | Gitignored. Keep private keys out of the repo folder anyway. | Never |

## Production keys (trusted since app 1.0.20)

| Key | Key id | Public half | Private half (release machine only) |
|---|---|---|---|
| Firmware and feed | `8067354ac03eb77f` | `keys/trusted/release2026-8067354ac03eb77f.pem` | `%USERPROFILE%\ESPCon-keys\firmware-release2026\private.pem` |
| Licences | `51824f2cb5320121` | `keys/licence-trusted/licence-release2026-51824f2cb5320121.pem` | `%USERPROFILE%\ESPCon-keys\licence-release2026\private.pem` |

They were made with
`SignTool keygen --out %USERPROFILE%\ESPCon-keys\firmware-release2026 --name release2026 --public-out keys\trusted\`
(and the same with `licence-release2026` and `keys\licence-trusted\`). Firmware and licences use separate
keys, so a leaked licence key can't sign firmware and the reverse.

`build/pack-firmware.ps1` and `build/issue-licence.ps1` sign with these by default. The licence private
key should also go to the licence server (as a Cloudflare Worker secret) once it exists.

Back up both private keys (for example two encrypted USB sticks in separate places, plus the passphrase
in a password manager). Losing the firmware key means shipping an app update with a new key before you
can publish firmware again; losing the licence key means you can't issue licences until the same.

## Development keys (no longer trusted)

Up to app 1.0.19 the app also trusted the development keys `dev-bda303c6cb80ca03` (firmware) and
`licence-dev-b3f56c1919eeb676` (licences). Their public halves were removed in 1.0.20, so anything signed
with them is rejected. To try a package signed with any other key, turn on developer mode in the app
(hashes are still checked).

## Rules

- Never commit a private key (`-----BEGIN PRIVATE KEY-----`). The app refuses to load a trusted
  key file that contains one.
- Never paste a private key into an issue, a chat or a CI log. In CI, keep it in a secret and write
  it to a temporary file only for the signing step.
- If a private key leaks: release an app update that removes its public key from `keys/trusted/`,
  and sign everything after that with a new key.
