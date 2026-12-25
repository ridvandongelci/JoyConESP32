# Releasing

A release publishes two things to a GitHub Release:

- **Firmware:** a signed `.jcfw` package and the signed feed (`firmware-feed.json` + `.sig` + `.keyid`).
- **The app:** Velopack packages and `Setup.exe`.

Formats are defined in `docs/FIRMWARE-PACKAGE.md`. The tool is `tools/JoyConEsp.SignTool`. In the
commands below, `SignTool` means `dotnet run --project companion/tools/JoyConEsp.SignTool --` (or the
built `JoyConEsp.SignTool.exe`).

## 1. Keys

The app accepts firmware signed by any public key in `companion/keys/trusted/`; every one of them
is compiled into the app.

### Production key (in use since app 1.0.20)

`keys/trusted/release2026-8067354ac03eb77f.pem` is the only trusted firmware key. Its private half is
kept outside the repo (on the release machine: `%USERPROFILE%\ESPCon-keys\firmware-release2026\private.pem`),
and `build/pack-firmware.ps1` signs with it by default. The development key `dev-bda303c6cb80ca03`
was trusted up to app 1.0.19 and was removed in 1.0.20. To test a package signed with another key,
turn on developer mode in the app.

### Making a production key (how release2026 was made)

1. On an offline or well-protected machine, outside the repo:
   ```powershell
   SignTool keygen --out D:\secure\joyconesp-release-2027 --name release2027 --public-out companion\keys\trusted\
   ```
2. Commit `companion/keys/trusted/release2027-<keyid>.pem`.
3. **Delete `companion/keys/trusted/dev-*.pem`** and commit, so release builds don't trust the dev key.
   Developers keep a dev key locally; they just don't commit it.
4. Back up the private key in two separate places (for example, encrypted USB sticks) and store the
   passphrase for the backup in a password manager.
5. For CI signing: store the PEM as a repository secret. Write it to a temporary file only in the
   signing step, and delete the file afterwards.

### Rotating keys

The app trusts every embedded key, so a rotation takes two releases:

1. Create the new key (`keygen`), commit its public half to `keys/trusted/`, and release the app.
   Keep signing firmware and the feed with the **old** key.
2. Once most users have that app version (or its `minAppVersion` is the floor), sign with the **new**
   key. In a later app release, remove the old public key.

Packages that are already published don't need rebuilding for a rotation: `SignTool resign` checks a
package against the old key and gives it a new signature, keeping the manifest and images byte for byte.
Then rebuild the feed with `SignTool feed --add` for each package and upload all of them together.
This is how the dev-signed feed and firmware 1.0.2–1.0.4 moved to `release2026` with app 1.0.20:

```powershell
SignTool resign joyconesp-1.0.4.jcfw --trusted <folder with the old public key> --key <new private.pem> --out new\
SignTool feed --feed new\firmware-feed.json --key <new private.pem> --add new\joyconesp-1.0.4.jcfw `
    --url https://espcon.axonarcade.com/joyconesp-1.0.4.jcfw --channel stable
```

If a private key leaks: remove its public key, release the app at once, and sign everything after
that with a new key. The feed should be signed with the new key only, so old apps that don't know it
stop seeing updates rather than seeing forged ones.

## 2. Firmware package

1. Set the version in the firmware: `PROJECT_VER` in the top-level `CMakeLists.txt`, for example `1.1.0`
   (SemVer, no "v"). The firmware reports it in HELLO, and the app checks after flashing that it
   matches the package version.
2. Write release notes (Markdown), for example `release-notes/1.1.0.md`.
3. Build and pack:
   ```powershell
   ./companion/build/pack-firmware.ps1 -Build -Notes release-notes/1.1.0.md -Key D:\secure\joyconesp-release-2027\private.pem
   ```
   This runs `idf.py build`, then `SignTool pack` with the version taken from the app image, then
   `SignTool verify`. Output: `companion/artifacts/firmware/joyconesp-1.1.0.jcfw` (gitignored).
   Without `-Key`, the production key in `%USERPROFILE%\ESPCon-keys` is used.

   Manual equivalent:
   ```powershell
   SignTool pack --build build --key <private.pem> --out companion/artifacts/firmware/ --notes notes.md --min-app 1.0.0 --protocol 1
   SignTool verify companion/artifacts/firmware/joyconesp-1.1.0.jcfw
   ```
4. Set `--min-app` higher if this firmware needs features from a newer app. Set `--protocol` to the
   companion protocol version (`docs/PROTOCOL.md`) the firmware speaks.
5. Bundle it with the app: copy the `.jcfw` into the app's `firmware/` output folder (next to the
   executable), so setup and recovery work offline. The App project's build does this; see
   "App packaging" below.

## 3. Firmware feed

The feed lists every firmware version the app can download. Keep the current `firmware-feed.json`
from the previous release, or start fresh.

1. Download the current feed (`https://espcon.axonarcade.com/firmware-feed.json`) into
   `companion/artifacts/feed/`.
2. Add the new package. Its URL is on `espcon.axonarcade.com`, which redirects every path to the same
   file name in the **Latest** GitHub release (`.../releases/latest/download/<file>`):
   ```powershell
   SignTool feed --feed companion/artifacts/feed/firmware-feed.json `
                 --key D:\secure\joyconesp-release-2027\private.pem `
                 --add companion/artifacts/firmware/joyconesp-1.1.0.jcfw `
                 --url https://espcon.axonarcade.com/joyconesp-1.1.0.jcfw `
                 --channel stable
   SignTool verify companion/artifacts/feed/firmware-feed.json
   ```
   - Because the links go through "Latest", **every `.jcfw` the feed lists must also be attached to the
     newest release**, not only the new one. Otherwise older entries stop downloading.
   - After replacing an asset, GitHub can serve the old copy by name for a minute or two. Wait until
     `https://espcon.axonarcade.com/firmware-feed.json` returns the new file before testing: a new
     signature next to a cached old feed fails verification (the app then falls back to its local firmware).
   - Use `--channel beta` for pre-releases (`1.2.0-beta.1`). Beta users see stable releases too.
   - Re-adding the same version and channel replaces that entry.
   - `feed` writes `firmware-feed.json.sig` and `firmware-feed.json.keyid` next to the feed.
3. The app fetches `https://espcon.axonarcade.com/firmware-feed.json` (`UpdateEndpoints.FirmwareFeedUrl`)
   and its `.sig` and `.keyid` next to it, so those three files must be served at that address
   (redirects to another https address are followed). Testers can point Settings → Advanced at another
   https URL (`AppSettings.FirmwareFeedUrl`).
   - The app checks the feed a few seconds after it starts (board connected or not), when a board
     connects, and every 6 hours, as long as "Check for updates automatically" is on. A newer firmware
     is downloaded into the cache (`%LOCALAPPDATA%\ESPCon\firmware`) straight away.
   - When the feed can't be reached or fails verification, the app uses the newest firmware it
     downloaded before, or else the one bundled with the app. So the package URLs in the feed must stay
     valid: an app that downloaded nothing yet needs them.

## 4. GitHub Release

Create release `v1.1.0` and upload:

| Asset | From |
|---|---|
| `joyconesp-1.1.0.jcfw` | step 2 |
| `firmware-feed.json`, `firmware-feed.json.sig`, `firmware-feed.json.keyid` | step 3 |
| Velopack packages: `RELEASES`/`releases.*.json`, `*.nupkg`, `Setup.exe`, portable zip | "App packaging" below |

Check the result by running `SignTool verify` on the downloaded feed, and by using the app's
**Check for updates** with a dev build.

## App packaging (Velopack)

`build/publish.ps1` builds the app's installer and update packages with [Velopack](https://velopack.io):

```powershell
./build/publish.ps1 -Version 1.1.0                 # packs firmware (needs ESP-IDF), tests, publishes, packs
./build/publish.ps1 -Version 1.1.0 -SkipFirmware   # bundle the .jcfw already in artifacts/firmware
```

| Parameter | Meaning |
|---|---|
| `-Version` | App version (SemVer). Default: `<Version>` in `Directory.Build.props`. |
| `-SkipFirmware` | Don't run `pack-firmware.ps1 -Build`; bundle whatever `.jcfw` is in `artifacts/firmware`. |
| `-SkipTests` | Don't run `dotnet test`. |
| `-PreviousReleases <dir>` | The previous release's packages, so vpk can also make a delta update. |
| `-SignParams '<signtool args>'` | Authenticode-sign every executable and `Setup.exe` (passed to `vpk --signParams`). |
| `-Runtime` | Default `win-x64`. |

What it does:

1. It publishes the app **self-contained** for win-x64 (ReadyToRun), so users don't need .NET installed. The
   `.jcfw` files in `artifacts/firmware` are copied into the app's `firmware/` folder. That is the firmware
   offered during setup when the PC is offline.
2. It installs `vpk` locally, pinned to the version of the `Velopack` package that the app references. vpk
   and the library must match.
3. It runs `vpk pack` with package id `JoyConESP.Companion` on the default channel `win`. The package id
   stays from before the app was called ESPCon: changing it would stop existing installs from updating (it
   also names the install folder, `%LOCALAPPDATA%\JoyConESP.Companion`). The installer and portable zip are
   renamed to `ESPCon-…` afterwards. The output goes to `artifacts/releases`:

| File | Purpose |
|---|---|
| `ESPCon-Setup.exe` | Installer: per-user, no admin rights, creates Start menu and desktop shortcuts. |
| `ESPCon-Portable.zip` | Portable copy. It doesn't self-update. |
| `JoyConESP.Companion-<ver>-full.nupkg` (+ `-delta.nupkg`) | The update packages. |
| `releases.win.json`, `RELEASES`, `assets.win.json` | The update index the app reads. |

**How the app finds updates.** `AppUpdateService` uses Velopack's `GithubSource` on this repository.
Stable installs read the latest *release*. On the beta channel (Settings → Updates) prereleases are read too.
Updates download in the background, and the app offers **Restart to update**. Uninstalling also removes the
"Start with Windows" entry.

**Code signing.** Without `-SignParams`, Windows SmartScreen warns about `Setup.exe` ("Windows protected your
PC"). For public releases, sign with an OV/EV certificate. For example, with signtool and a certificate in
the store:
`-SignParams '/a /fd sha256 /tr http://timestamp.digicert.com /td sha256'`.

**CI.** `.github/workflows/companion-release.yml` runs `publish.ps1 -Version <tag> -SkipFirmware -SkipTests`
after packing the firmware with the release key. It then uploads `artifacts/releases/*` together with the
firmware package and the signed feed. Before the first public release, add the production public key to
`keys/trusted/` and remove the development key (`keys/README.md`). Otherwise the app rejects firmware
signed by CI as untrusted.

**Release notes.** If `release-notes/<version>.md` exists, its Markdown is attached to the update and shown
in the app.

## Checklist

- [ ] `PROJECT_VER` bumped; firmware built from a clean tree (the version string has no `-dirty`).
- [ ] `pack-firmware.ps1` passes, including `verify`.
- [ ] Signed with the **production** key; `keys/trusted/` has no dev key in the release branch.
- [ ] The feed was updated from the previous release's feed, and `verify` passes.
- [ ] The release is marked Latest, with all feed files attached.
- [ ] The app bundles the same `.jcfw`.
- [ ] Installed on a real board from the app, with a 460800 → 115200 fallback test on a CH9102 board.
