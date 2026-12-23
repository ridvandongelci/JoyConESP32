# JoyConESP

ESP32 firmware that makes the board appear to a Nintendo Switch as a **Pro Controller**, **Joy-Con (L)**, or **Joy-Con (R)** over Bluetooth. You can drive it from GPIO buttons and analog sticks, from the Windows companion app over USB, from a touch controller page on your phone over Wi-Fi (with phone vibration for game rumble), or from a serial console with no wiring at all. It also emulates amiibo (NFC read and write).

The protocol logic is ported from [JoyConDroid](https://github.com/TeamJCD/JoyConDroid): the HID descriptor, the SPI flash contents, the subcommand handlers, the IMU quaternion packing, and the NFC/MCU state machine. Other details come from dekuNukem's [Nintendo_Switch_Reverse_Engineering](https://github.com/dekuNukem/Nintendo_Switch_Reverse_Engineering) notes.

## Hardware

- **An original ESP32** (ESP32-WROOM-32, ESP32-WROVER, ESP32-DevKitC, and so on). The Switch talks to controllers over **Bluetooth Classic**. The ESP32-S2, S3, C3, C6, and H2 only have BLE, so they **cannot** work with this firmware.
- Optional: buttons, two analog sticks (potentiometers), LEDs, and a rumble motor with a driver transistor. See [main/board_config.h](main/board_config.h).

## Build and flash

You need ESP-IDF **v5.2 or newer**.

```sh
idf.py set-target esp32
idf.py build
idf.py -p COM3 flash monitor        # replace COM3 with your port
```

`idf.py menuconfig` → **JoyConESP** has these settings: the default controller type, the report interval, the reconnect interval, and custom body/button/grip colors.

## Pairing

1. Flash the board and open the monitor. On first boot the status LED (GPIO2) blinks fast, which means the board is in pairing mode.
2. On the Switch, open **Controllers → Change Grip/Order**.
3. The controller connects, and its player LED is assigned. Press `L+R` (`press l+r` in the console) to confirm, just as with a real controller.

The board stores the console's address. On later boots it pages the console to reconnect, and the LED blinks slowly while it does. The Switch has to be awake for this to work.

To pair with a different console, or after removing the controller on the Switch, do one of these:
- hold the **BOOT** button (GPIO0) for 3 seconds, or
- type `pair` in the console.

## Companion app (USB)

**Most users should start with the Windows companion app** in [companion/](companion/README.md). It finds the board, installs and updates the signed firmware without esptool, pairs it, maps keyboard, mouse and gamepad input, and manages amiibo. See the [user guide](companion/docs/USER-GUIDE.md). The rest of this section describes the firmware side.

The Windows companion app talks to the board over the same USB serial port as the console (115200 baud). It uses a framed binary protocol (COBS framing, CRC-16 checks), specified in [companion/docs/PROTOCOL.md](companion/docs/PROTOCOL.md) and implemented in [main/companion.c](main/companion.c). The board starts in text mode, so the console works as before. When the app sends its `HELLO` frame, the port switches to companion mode. In companion mode the board:

- sends its status twice a second and on every change, plus rumble, amiibo save data, and its log lines;
- takes keyboard and mouse input mapped to buttons, sticks, and motion;
- loads, taps, reads back, and clears amiibo;
- pairs, changes the controller type, sets the colors, turns Wi-Fi on or off, reboots, and does a factory reset.

The port returns to text mode when the app sends `BYE`, or when no valid frame arrives for 3 seconds. The app must keep DTR and RTS deasserted, because on most boards they reset the ESP32. The `status` console command shows the mode and the frame counters on its `companion:` line.

## Phone controller (Wi-Fi)

**Wi-Fi is off by default.** Turn it on with `wifi on` in the console or from the companion app. The setting is saved, so Wi-Fi then comes back on after every boot until you turn it off with `wifi off`. Setting a home network (below) also turns Wi-Fi on. With Wi-Fi off, Bluetooth has the radio to itself.

When Wi-Fi is on, the ESP32 runs its own Wi-Fi network and serves a touch controller page: buttons, two thumbsticks, the D-pad (diagonals included), and phone vibration when the game rumbles.

1. Turn Wi-Fi on (`wifi on`).
2. On the phone, join the Wi-Fi network **`JoyConESP-XXXX`**, password **`joyconesp`**. The `XXXX` part comes from the board's MAC address; the `wifi` console command and the boot log print the full name.
3. The page usually opens by itself, like a hotel login page. For vibration and full screen, open **`http://192.168.4.1`** in Chrome instead, and add it to the home screen.
4. Turn the phone sideways. Tap the full-screen button in the top bar.

The phone shows "no internet" on this network. Choose to stay connected; mobile data keeps working.

To use the page on your home network instead, enter its name and password under **Settings › Wi-Fi** on the page, or type `wifi <name> <password>` in the console. The ESP32 restarts and joins that network. While it's connected, it turns its own network off to leave radio time for Bluetooth, and turns it back on if the home network is lost (menuconfig option `JC_WIFI_AP_OFF_ON_HOME`). On the home network the page is at `http://joycon.local` (works on iPhones and most recent Android phones) or at the address that `wifi` prints. Controls respond faster over the ESP32's own network: on a home network the ESP32 has to stay in Wi-Fi power save because it shares the radio with Bluetooth, which delays incoming input by around 100 ms or more, depending on the router.

The top bar shows the Bluetooth state, the player lights the Switch assigned, and a rumble meter. The settings panel turns vibration on or off, changes the controller type, starts pairing, uploads and taps amiibo, and sets up Wi-Fi.

Notes:

- **Vibration needs Android with Chrome** (or another browser that supports vibration). Browsers can only switch the motor on and off, so weaker rumble is approximated by pulsing. iPhones can't vibrate from a web page; the rumble meter still moves. Vibration also stops if it's turned off in the phone's settings or by battery saver.
- Fingers can slide between buttons, and touching between two face buttons presses both.
- If the phone stops sending (it leaves the network, the screen turns off, or the page goes to the background), the ESP32 releases every button after 0.5 seconds.
- Several phones can be connected at once. Their buttons are combined.
- Wi-Fi shares the radio with Bluetooth. If games stutter, set the network channel under `idf.py menuconfig` › JoyConESP › Web controller, or turn Wi-Fi off with `wifi off` (or turn the page off there).

## Serial console (115200 baud)

Use the console to test without wiring anything:

| Command | Effect |
|---|---|
| `press a` / `press l+r 500` | press buttons, release after the given ms (default 100) |
| `hold zl`, `release zl`, `release all` | hold or release buttons |
| `stick l 0 100` | left stick fully up (range -100..100); `stick off` returns to the physical sticks |
| `amiibo load <hex>` | load a 540-byte amiibo dump (1080 hex characters, saved to flash) |
| `amiibo tap` / `amiibo remove` / `amiibo clear` | put the amiibo on the reader / take it off / delete it |
| `pair` | forget the console and enter pairing mode |
| `type pro` / `type left` / `type right` | change the emulated controller (reboots, then needs pairing again) |
| `wifi` | show the Wi-Fi network, password and page address (or that Wi-Fi is off) |
| `wifi on` / `wifi off` | turn Wi-Fi and the phone page on or off now; saved (off by default) |
| `wifi <name> <password>` / `wifi forget` | also join a home network (names without spaces; use the page for others; turns Wi-Fi on) / stop (both reboot) |
| `status`, `reboot`, `help` | `status` also shows the companion protocol mode and frame counters |

Button names: `a b x y l r zl zr minus plus home capture lstick rstick up down left right sl sr`

### Amiibo

Load a dump once, either by uploading the `.bin` file under **Settings › Amiibo** on the phone page or with `amiibo load ...` in the console. Use the raw 540-byte NTAG215 dump; decrypted dumps don't work. When a game asks you to touch an amiibo, run `amiibo tap`, or press the button set as `BOARD_AMIIBO_TAP_GPIO`. This follows JoyConDroid: each time an NFC session starts, the tag is lifted off the reader, so you tap it when the game prompts you. If a game writes to the amiibo (save data), the updated image is saved to flash.

## Wiring

Edit [main/board_config.h](main/board_config.h). Wire each button between its GPIO and GND; internal pull-ups are used. The defaults are:

| Button | GPIO | Button | GPIO |
|---|---|---|---|
| A | 27 | Up | 32 |
| B | 14 | Down | 33 |
| X | 4 | Left | 25 |
| Y | 16 | Right | 26 |
| L / R | 17 / 18 | ZL / ZR | 19 / 21 |
| Minus / Plus | 22 / 23 | Home | 13 |

The sticks are disabled by default (`-1`). Connect each potentiometer wiper to an ADC1 pin (GPIO 32–39; 36/39/34/35 are good choices) and set the pins in the header. The stick rest position is sampled at boot, so don't touch the sticks while the board starts.

Motion data is supported by the protocol core (`jc_input_t.motion`, in g and degrees/s). It is zero by default. To add an IMU, read your sensor in `input_get()` in [main/input.c](main/input.c).

## Layout

```
components/joycon/        platform-independent protocol core (no ESP-IDF dependencies)
  include/joycon.h        public API: jc_init, jc_handle_output, jc_poll, ...
  joycon.c                input reports, subcommands, SPI flash emulation, pacing
  jc_imu.c                6-axis data, quaternion packing mode
  jc_nfc.c                NFC/IR MCU emulation (amiibo read/write)
  jc_data.c               HID descriptor + factory SPI data (from JoyConDroid)
main/
  bt_hid.c                Bluetooth Classic HID device (Bluedroid), pairing, reconnect
  controller.c            runs the core on its own task, wires callbacks
  input.c                 GPIO buttons, ADC sticks, console overrides
  outputs.c               status LED, player LEDs, rumble PWM
  console.c               serial command line
  companion.c             USB companion app protocol (companion/docs/PROTOCOL.md)
  web.c                   Wi-Fi network, captive DNS, mDNS, HTTP + WebSocket server
  web/index.html          the touch controller page (built into the firmware)
  storage.c               NVS: paired console, type, user calibration, amiibo, Wi-Fi, colors
test/host/                host test of the protocol core (make run)
```

The core is a pure state machine. The platform passes in output reports from the console (`jc_handle_output`) and calls `jc_poll()`. `jc_poll()` sends input reports through a callback and returns how long the caller can sleep before the next call. To port the core to another Bluetooth stack (for example BTstack on a Pico W), rewrite only `main/`.

### Notes on the port

- **L2CAP MTU.** Bluedroid's HID device layer limits outgoing packets to 64 bytes, which is too small for the 0x31 NFC report (363 bytes). The top-level [CMakeLists.txt](CMakeLists.txt) defines `HID_DEV_MTU_SIZE=512` for all components to raise the limit.
- **Changes from JoyConDroid:**
  - Subcommand 0x48 reads its enable flag from the argument byte. JoyConDroid read the packet counter.
  - SPI writes copy `len` bytes. JoyConDroid used `copyOfRange(data, 15, len)`.
  - Device info sends the MAC address big-endian, as dekuNukem's notes and joycontrol do.
  - The Pro Controller 0x3F report uses the Pro layout: buttons, D-pad hat, and four 16-bit axes.
  - IMU raw values use the physical scale from the calibration data (about 4096 per g and about 14.3 per °/s) instead of JoyConDroid's empirical gyro factor.
- **Report pacing.** After connecting, the board sends 0x3F reports every 100 ms until the console selects a report mode. After that it sends 0x30/0x31 reports every 15 ms. If Bluedroid has more than 6 reports it hasn't confirmed, periodic reports are dropped so they don't queue up in sniff mode. Subcommand replies are never dropped.
- **Link power mode.** The top-level CMakeLists.txt turns off Bluedroid's own sniff requests for the HID device (`BTA_DM_PM_SNIFF_HD_*_IDX`). They conflicted with the console's and dropped the controller after the grip screen. In games the console sets a 15 ms sniff interval with too little airtime for the 363-byte NFC reports, so most of them are rejected and amiibo scans time out. When the console switches to 0x31, the board waits 300 ms and then asks for a faster link (sniff 6.25–11.25 ms, 4 attempts). There is no public API for this, so it calls Bluedroid's internal `BTM_SetPowerMode` on the Bluedroid task. The console's own schedule returns when the NFC session ends. The console command `fastlink` makes the same request by hand.
- **Bluetooth address.** Each controller type gets its own address (`JC_UNIQUE_MAC_PER_TYPE`), because the Switch caches the controller type per address.

## Host test

```sh
cd test/host && make run
```

This plays the console's side of the protocol: the handshake, SPI reads, report modes, IMU, rumble, and the amiibo read/write flow. It checks the replies byte by byte. Any gcc or clang works.

## Status and limitations

- Tested on a Switch as a Pro Controller with ESP-IDF v5.5.7: pairing, all buttons and both sticks. If the console drops the connection, try changing `JC_REPORT_INTERVAL_MS` and `JC_HANDSHAKE_DELAY_MS`, and look at the `bt_hid` log output.
- IR camera emulation (Joy-Con R) is not implemented. The MCU answers NFC requests only.
- **Waking a sleeping Switch doesn't work, and can't be fixed in firmware.** A fully asleep Switch doesn't answer the ESP32's connection attempts at all (Bluetooth "page timeout"), even when each attempt waits 20 s. For a few seconds while it's going to sleep it still answers, and a connection then wakes it straight back up. To avoid that, the board waits 30 s before reconnecting after the Switch closes the link itself. Press any button to reconnect sooner. Wake the Switch with its power button, and the board reconnects within a few seconds.
