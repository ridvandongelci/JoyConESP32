# Architecture

The JoyConESP Companion is a Windows app that sets up and drives a JoyConESP dongle: an original ESP32 that
appears to a Nintendo Switch as a Pro Controller or Joy-Con. The app talks to the dongle over the board's
USB serial port. The dongle talks to the Switch over Bluetooth Classic.

```
 keyboard / mouse / XInput pad
            │  Raw Input, low-level hooks, XInput polling
            ▼
 ┌────────────────────┐   ControllerInput   ┌───────────────────┐  SET_INPUT frames  ┌──────────┐  BT HID  ┌────────┐
 │ Input (InputEngine)│ ──────────────────► │ Core (DongleMgr)  │ ─────────────────► │  ESP32   │ ───────► │ Switch │
 └────────────────────┘                     │ COBS + CRC frames │ ◄───────────────── │ firmware │ ◄─────── │        │
            ▲  profiles                     └───────────────────┘  STATUS, RUMBLE,   └──────────┘          └────────┘
            │                                   ▲     ▲            AMIIBO_WRITTEN, LOG     ▲
 ┌────────────────────┐                         │     │                                  │ ROM bootloader
 │ App (WPF, MVVM)    │ ────────────────────────┘     │                                  │ (SLIP, FLASH_*)
 │ onboarding, pages  │ ──► Firmware (FirmwareService, EspRomFlasher) ──────────────────────┘
 └────────────────────┘        ▲ signed .jcfw packages, signed feed (HTTPS)
```

## Projects

| Project | Role | Depends on |
|---|---|---|
| `JoyConEsp.Companion.Abstractions` | The contract: Switch types (buttons, sticks, motion), device and firmware interfaces, the mapping model and settings. It has no logic, so every other project can be built and tested against it alone. | – |
| `JoyConEsp.Companion.Core` | Serial transport, protocol codec, discovery and probing, the connection and dongle manager, the demo-mode simulator, the amiibo library, and settings storage. | Abstractions |
| `JoyConEsp.Companion.Firmware` | The firmware package reader and writer (ECDSA P-256), trusted keys, the signed update feed client, and the native ESP32 ROM flasher. | Abstractions |
| `JoyConEsp.Companion.Input` | Keyboard, mouse and XInput capture; the mapping evaluator (sticks, mouse-to-stick, mouse-to-gyro, turbo, toggles, macros); profiles. | Abstractions |
| `JoyConEsp.Companion.App` | The WPF UI (WPF-UI, CommunityToolkit.Mvvm, Generic Host, Serilog), onboarding, the tray, and Velopack self-update. | all of the above |
| `tools/JoyConEsp.SignTool` | Command-line tool for keygen, pack, feed, verify and keyid (`docs/RELEASING.md`). | Firmware |

Each backend project registers itself with one DI extension: `AddCompanionCore()`, `AddCompanionFirmware()`
and `AddCompanionInput()`. All three use `TryAdd`, so the app can override any service.

## Key flows

**Discovery and onboarding.** `DeviceDiscovery` lists COM ports through WMI. It parses VID/PID and serial
numbers, classifies the USB bridge (CH9102/CH340/CP210x/FTDI/native), and flags missing drivers.
`DeviceProber` then classifies a port:

- it sends `HELLO`: a JoyConESP board answers with `HELLO_RESP`;
- it listens for the old text console: legacy JoyConESP firmware;
- it tries the ROM bootloader: a blank or foreign ESP32, or a chip without Bluetooth Classic.

Onboarding uses the result to choose between "connect", "install firmware" and "this board can't work".

**Connection.** `DongleConnection` runs the companion protocol (`docs/PROTOCOL.md`): COBS framing with
CRC-16, sequence numbers, retries, a 1 s keepalive, and parsing of STATUS, RUMBLE, AMIIBO_WRITTEN and LOG
events. `DongleManager` owns at most one connection. It:

- reconnects automatically, preferring the dongle's Bluetooth address over the COM port;
- survives reboots after SET_TYPE, REBOOT and FACTORY_RESET;
- gives the flasher exclusive use of the port (`RunWithPortAsync`).

**Firmware.** A `.jcfw` package is a ZIP with a manifest that is signed with ECDSA P-256 over its exact bytes,
plus the images. Each image's SHA-256 is in the manifest (`docs/FIRMWARE-PACKAGE.md`). `FirmwareService`
gets packages from three places: the copy bundled with the app, the signed HTTPS feed, or a file the user
picks. Packages signed with an untrusted key are refused unless developer mode is on. `EspRomFlasher` speaks the
ESP32 ROM bootloader protocol directly (`docs/FLASHING.md`), so neither Python nor esptool is needed. It
writes uncompressed blocks, because the ROM's compressed writes corrupt NVS when several images are
written in one session.

**Input.** `InputEngine` runs a high-resolution tick (about 8 ms). Each tick it takes a snapshot of the
keyboard, mouse and XInput state, evaluates the active `MappingProfile`, and raises `InputChanged`. Capture is
switched on and off with a global hotkey, Ctrl+Alt+F12 by default. While it is on, the mouse cursor can be
locked and keys can be suppressed so they don't reach other apps. The app forwards every change to
`IDongleManager.SendInput`. The firmware releases host input 500 ms after the last frame, so a crashed app
can't leave buttons held.

**Amiibo.** `AmiiboLibrary` stores encrypted NTAG215 dumps (532–572 bytes, normally 540) under `%APPDATA%`.
It rejects duplicates by UID and reads the character id. When a game writes to the tag (AMIIBO_WRITTEN),
the app saves the new image and keeps the last 5 versions as backups.

## Data on disk

| What | Where |
|---|---|
| Settings (`settings.json`), profiles, amiibo library | `%APPDATA%\JoyConESP\` |
| Logs (Serilog, rolling), firmware download cache | `%LOCALAPPDATA%\JoyConESP\` |
| Installed app | Velopack's per-user install folder under `%LOCALAPPDATA%` (no admin rights needed) |

Every file is written atomically: to a temporary file with write-through, then moved into place. If the
settings file is corrupt, it is renamed `settings.corrupt-<timestamp>.json` and defaults are used.

## Trust and updates

- **Firmware:** the public keys in `companion/keys/trusted/` are embedded in the Firmware assembly. Packages
  and the feed are signed with the matching private key, which is only ever stored as the CI secret
  `FIRMWARE_SIGNING_KEY`. The feed must be served over HTTPS, and its signature is checked before any
  entry is used. The app also checks each package's own signature after downloading it.
- **App:** Velopack, from GitHub Releases (`docs/RELEASING.md`). Updates are downloaded in the
  background and applied on restart.
- **Development key:** every `.pem` in `keys/trusted/` is embedded in every build, including the
  development key `dev-bda303c6cb80ca03`. Its private half is on the developer's machine. Before the first
  public release, delete it from `keys/trusted/` and add the production public key (`keys/README.md`).
  Developer mode can install packages signed with an untrusted key; their hashes are still checked.

## Testing

- `dotnet test JoyConEsp.Companion.slnx` runs the unit and integration tests. They cover the protocol
  test vectors, the connection against an in-memory simulated dongle, discovery parsing, package and feed
  signatures, the flasher against a fake ESP32 ROM (which also reproduces the ROM's compressed-write
  bug), and the mapping evaluator.
- No test opens a real COM port.
- **Demo mode** adds a simulated dongle (`SimulatedDongle`), so the whole UI can be used without
  hardware. It is also useful for UI work and screenshots.
