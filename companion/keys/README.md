# Signing keys

The companion app installs only firmware whose manifest is signed by a key it trusts
(see `docs/FIRMWARE-PACKAGE.md`). Keys are ECDSA P-256. A key id is the first 8 bytes of
SHA-256 over the public key's DER SubjectPublicKeyInfo, as 16 hex digits.

| Path | What | In git? |
|---|---|---|
| `keys/trusted/*.pem` | Public keys. **Every file here is compiled into the app** and trusted. | Yes |
| `keys/dev/private.pem` | The development private key (and `public.pem`). | **Never** (gitignored) |
| `keys/licence-trusted/*.pem` | Public **licence** keys (docs/LICENSING.md). Compiled into the app; they verify licences, never firmware. | Yes |
| `keys/licence-dev/private.pem` | The development licence private key. | **Never** (gitignored) |
| `keys/<anything else>` | Gitignored. Keep production keys out of the repo folder anyway. | Never |

## The development key

`keys/trusted/dev-bda303c6cb80ca03.pem` is a **development** key. Its private half exists only on
the machine where it was created (`keys/dev/private.pem`, made with
`SignTool keygen --out keys/dev --name dev`). `build/pack-firmware.ps1` signs with it by default,
so local builds of the app accept locally packed firmware.

If you clone the repo on another machine, you don't have that private key. Create your own dev key
(`SignTool keygen --out keys/dev --name dev --force`), which writes a new `keys/trusted/dev-<keyid>.pem`,
and don't commit it unless the team agrees to switch dev keys.

## Licence keys

Licences (ESPCon Pro) are signed with separate keys, so a leaked licence key can't sign firmware and
the reverse. `keys/licence-trusted/licence-dev-b3f56c1919eeb676.pem` is the development licence key;
its private half is `keys/licence-dev/private.pem` on the machine that made it
(`SignTool keygen --out keys/licence-dev --name licence-dev --public-out keys/licence-trusted/`).
Issue test licences with `SignTool licence issue` (docs/LICENSING.md).

Before selling: make a production licence key the same way as the firmware key below, give its private
half only to the licence server (as a Cloudflare Worker secret), commit its public key to
`keys/licence-trusted/`, and delete `licence-dev-*.pem` from there.

## Before shipping to real users

Anyone with a trusted private key can make firmware that the app will install. So for a public release:

1. Create the production key **on an offline or otherwise well-protected machine**, outside the repo:
   `SignTool keygen --out D:\secure\joyconesp-release-2027 --name release2027 --public-out keys\trusted\`
2. Commit `keys/trusted/release2027-<keyid>.pem`.
3. **Delete `keys/trusted/dev-*.pem`** so release builds don't trust the dev key.
4. Back up the production private key (for example two encrypted USB sticks in separate places,
   plus the passphrase in a password manager). Losing it means shipping an app update with a new key
   before you can publish firmware again.

`docs/RELEASING.md` describes packing, signing the feed, and key rotation.

## Rules

- Never commit a private key (`-----BEGIN PRIVATE KEY-----`). The app refuses to load a trusted
  key file that contains one.
- Never paste a private key into an issue, a chat or a CI log. In CI, keep it in a secret and write
  it to a temporary file only for the signing step.
- If a private key leaks: release an app update that removes its public key from `keys/trusted/`,
  and sign everything after that with a new key.
