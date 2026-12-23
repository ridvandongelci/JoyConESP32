# JoyConESP Companion (Windows)

A Windows app that turns a JoyConESP dongle into a complete PC-to-Switch controller setup. The dongle is an
original ESP32 that the Nintendo Switch sees as a Pro Controller or Joy-Con. The app finds the board over USB,
installs and updates its signed firmware, pairs it, maps your keyboard, mouse and gamepad to Switch input, and
manages your amiibo. The app updates itself.

- Users: [docs/USER-GUIDE.md](docs/USER-GUIDE.md)
- How it fits together: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)
- The board protocol: [docs/PROTOCOL.md](docs/PROTOCOL.md)
- Firmware packages and signing: [docs/FIRMWARE-PACKAGE.md](docs/FIRMWARE-PACKAGE.md)
- How flashing works: [docs/FLASHING.md](docs/FLASHING.md)
- Releasing (firmware, feed, installer): [docs/RELEASING.md](docs/RELEASING.md)

## Features

**Setup and the board**
- Guided setup: pick the board, check it, install firmware, choose the controller type, pair with the Switch,
  choose controls.
- USB discovery through WMI. It recognises the CH9102, CH340, CP210x, FTDI and native-USB bridges, flags
  missing drivers with a download link, and notices hot-plugging.
- Board probing tells apart: JoyConESP firmware (and its version), legacy JoyConESP firmware, a blank or
  foreign ESP32, a chip without Bluetooth Classic (S2/S3/C3/C6), and no answer.
- Automatic connection and reconnection. The board is found by its Bluetooth address even when its COM port
  changes, and the connection survives board reboots.
- Device page:
  - firmware, Bluetooth state and player lights;
  - controller type (Pro Controller, left Joy-Con, right Joy-Con);
  - controller colours;
  - the board's optional Wi-Fi page, off by default;
  - reboot and factory reset;
  - live board log with copy and save.

**Firmware**
- A native ESP32 ROM flasher, with no Python or esptool needed:
  - auto-reset into the bootloader, with hold-BOOT guidance as a fallback;
  - chip and eFuse checks, including a check for Bluetooth fused off;
  - a flash-size check;
  - 460800 baud with an automatic 115200 fallback;
  - per-image MD5 verification.
- Signed packages (`.jcfw`, ECDSA P-256 with SHA-256 per image). Untrusted packages are refused unless
  developer mode is on.
- Firmware comes bundled with the app (for offline setup), from the signed HTTPS update feed (stable or beta),
  or from a file. Updates are offered and never forced.

**Input**
- Keyboard and mouse through Raw Input and low-level hooks, and XInput gamepads with rumble passthrough.
- Bindings for any button, stick direction, macro or app action, with hold, toggle or turbo (1–30 Hz).
  Several keys per target, and one key for several targets, with conflict hints.
- Mouse can drive the right stick, the left stick or motion (gyro aiming), with sensitivity, smoothing,
  a small-movement boost, an acceleration curve and inversion.
- Stick feel: walk-speed modifier, smooth start and diagonal normalisation. Gamepad settings: button-position
  matching and dead zone.
- Capture on/off with a global hotkey (default Ctrl+Alt+F12):
  - optional "only while focused" mode;
  - blocks mapped keys from reaching other apps;
  - locks the mouse pointer;
  - shows an on-screen badge;
  - releases everything on Ctrl+Alt+Del or when the PC locks;
  - the firmware releases host input 500 ms after the app goes silent.
- Profiles:
  - four built-in templates;
  - duplicate, rename, delete;
  - import and export (`.json`);
  - switch from the tray or with a hotkey;
  - live apply with auto-save.
- Macros:
  - record from live input or build step by step;
  - per-step timing;
  - play once, while held, or toggle, with repeat;
  - test on the Switch;
  - bind to any key.

**Amiibo**
- Library with drag-and-drop import, validation (rejects decrypted or invalid dumps), duplicate detection by UID,
  search, favourites, rename, export and delete.
- Tap and remove on the board's virtual reader. One amiibo can be set for the tap hotkey, and auto-tap places
  it when a game starts scanning.
- Game data written to an amiibo is saved back to the library, keeping the last 5 versions.

**App**
- WPF with Fluent design (WPF-UI), light, dark or system theme.
- Notification-area icon showing connected or capturing state, with a quick menu.
- Start with Windows (minimised), minimise or close to the tray, single instance.
- Self-update with Velopack (per-user install, no admin), on a stable or beta channel.
- Crash handler and rolling logs, with an optional detailed mode. "Save diagnostics" creates a zip for bug
  reports.
- Demo mode with a simulated board, for trying the app without hardware.
- `JOYCONESP_DATA_DIR` moves all data to one folder, for portable use or testing.

## Build and run

Requirements: Windows 10/11 x64 and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
cd companion
dotnet build JoyConEsp.Companion.slnx
dotnet test JoyConEsp.Companion.slnx
dotnet run --project src/JoyConEsp.Companion.App            # add -- --demo to try it without hardware
```

Useful command-line switches: `--demo`, `--onboarding` (show setup again), `--skip-onboarding`,
`--page=controls` (open a page at start), `--verbose`, `--minimized`.

The app bundles any `.jcfw` in `artifacts/firmware/`. Build and pack the firmware with
`build/pack-firmware.ps1 -Build`, which needs ESP-IDF 5.5. By default packages are signed with the
development key in `keys/dev/` (`keys/README.md`).

To build the installer: `build/publish.ps1 -Version 1.0.0` produces `artifacts/releases/*-Setup.exe` and the
update packages. See [docs/RELEASING.md](docs/RELEASING.md).

## Layout

```
companion/
  src/
    JoyConEsp.Companion.Abstractions  contracts shared by all projects (no logic)
    JoyConEsp.Companion.Core          serial transport, protocol, discovery, connection, simulator, amiibo, settings
    JoyConEsp.Companion.Firmware      package signing/verification, update feed, ESP32 ROM flasher
    JoyConEsp.Companion.Input         capture (Raw Input, hooks, XInput), mapping engine, macros, profiles
    JoyConEsp.Companion.App           WPF app, onboarding, tray, self-update
  tests/                              xUnit tests for Core, Firmware and Input (no hardware needed)
  tools/JoyConEsp.SignTool            keygen / pack / feed / verify
  build/                              pack-firmware.ps1, publish.ps1
  keys/trusted/                       public keys built into the app (private keys are never committed)
  docs/
```

The firmware side of the protocol is in `../main/companion.c`.
