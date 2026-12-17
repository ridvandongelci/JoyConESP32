# JoyConESP

ESP32 firmware that makes the board appear to a Nintendo Switch as a **Pro Controller**, **Joy-Con (L)**, or **Joy-Con (R)** over Bluetooth. You can drive it from GPIO buttons and analog sticks, or from a serial console with no wiring at all. It also emulates amiibo (NFC read and write).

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
| `status`, `reboot`, `help` | |

Button names: `a b x y l r zl zr minus plus home capture lstick rstick up down left right sl sr`

### Amiibo

Load a dump once with `amiibo load ...`. When a game asks you to touch an amiibo, run `amiibo tap`, or press the button set as `BOARD_AMIIBO_TAP_GPIO`. This follows JoyConDroid: each time an NFC session starts, the tag is lifted off the reader, so you tap it when the game prompts you. If a game writes to the amiibo (save data), the updated image is saved to flash.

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
  storage.c               NVS: paired console, type, user calibration, amiibo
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
- **Bluetooth address.** Each controller type gets its own address (`JC_UNIQUE_MAC_PER_TYPE`), because the Switch caches the controller type per address.

## Host test

```sh
cd test/host && make run
```

This plays the console's side of the protocol: the handshake, SPI reads, report modes, IMU, rumble, and the amiibo read/write flow. It checks the replies byte by byte. Any gcc or clang works.

## Status and limitations

- The code was written against the ESP-IDF v5.4 Bluedroid API and has not yet been tested with a real Switch. If the console drops the connection, try changing `JC_REPORT_INTERVAL_MS` and `JC_HANDSHAKE_DELAY_MS`, and look at the `bt_hid` log output.
- IR camera emulation (Joy-Con R) is not implemented. The MCU answers NFC requests only.
- Waking a sleeping Switch from the controller is not supported.
