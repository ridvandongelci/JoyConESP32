# ESPCon companion protocol, version 1

This is how the Windows companion app talks to the ESPCon firmware over the board's USB serial port. The firmware side is in `main/companion.c` and the app side is in `JoyConEsp.Companion.Core/Protocol`. Both must follow this document exactly. If you change it, bump `PROTOCOL_VERSION` on both sides.

## Transport

- UART0 through the board's USB-serial bridge (CH9102, CP2102, CH340, …), **115200 baud, 8N1**, no flow control.
- The host must keep **DTR and RTS deasserted** (false) while connected. On most ESP32 boards these lines drive EN/IO0 through the auto-reset circuit, so asserting them resets the board or holds it in the bootloader.
- All multi-byte integers are **little-endian**. All strings are UTF-8 without a terminator.

## Framing

```
wire  := 0x00  COBS(body)  0x00
body  := type:u8  seq:u8  payload:u8[0..1200]  crc:u16
```

- **COBS** is Consistent Overhead Byte Stuffing: the standard algorithm with code bytes 0x01..0xFF and no trailing zero. The encoded body never contains 0x00, so 0x00 marks frame boundaries.
- **crc** is CRC-16/CCITT-FALSE (poly 0x1021, init 0xFFFF, not reflected, xorout 0x0000), computed over `type seq payload`. Check value: `"123456789"` → `0x29B1`.
- Every frame starts and ends with 0x00. Two zeros in a row are an empty frame and are ignored.
- The maximum body size, payload plus 4, is 1204 bytes. A receiver drops anything larger.

**Receiving.** Collect bytes until a 0x00. If anything was collected, COBS-decode it and check the length (at least 4) and the CRC.
- **On success:** it's a frame.
- **On failure, on the host:** treat the collected bytes as plain text output from the board. Boot ROM messages, logs printed before the handshake, and raw `ets_printf` output all arrive this way.
- **On failure, on the device:** drop the bytes silently.

The board's Bluetooth controller library can print raw text straight to the UART at any time. Such text can land inside a frame, so **a device→host frame can be lost**. The host must treat every command as retryable: it resends on timeout with the same `seq`. Every command is idempotent.

## Modes

The firmware boots in **text mode**: the human console (`help`, `press a`, …) with plain-text logs.

1. **Entering companion mode.** The host sends `HELLO`. When the console reader sees a 0x00 byte, it starts parsing frames instead of text. In text mode every valid frame other than `HELLO` is ignored. Every valid `HELLO` gets a `HELLO_RESP`, but only one whose `proto` equals the firmware's `PROTOCOL_VERSION` switches modes; on a mismatch the firmware stays in text mode, and the host can still read `fw_version` from the reply. On a valid `HELLO` with a matching `proto` the firmware:
   - replies `HELLO_RESP`;
   - routes all `ESP_LOG` output into `LOG` frames (`esp_log_set_vprintf`);
   - stops echoing typed characters.
2. **In companion mode** the firmware sends `STATUS` every 500 ms, and also within 50 ms of any change to it.
3. **Keepalive.** The host must send a valid frame at least every **1000 ms**: `PING`, `SET_INPUT` or any command. If no valid frame arrives for **3000 ms**, the firmware:
   - clears the host input;
   - restores plain-text logging;
   - returns to text mode.
4. **Leaving.** `BYE` returns to text mode immediately, after an `ACK`.
5. **Reboots.** A reboot (`REBOOT`, `SET_TYPE`, `FACTORY_RESET`, a reset, a crash) always comes back in text mode. The host resends `HELLO` every 500 ms until it gets an answer. The board takes about 1.5 s to boot.

**Host input expiry.** Input from `SET_INPUT` is applied for `input_timeout_ms` (from `HELLO_RESP`, 500 ms) after each `SET_INPUT`. After that it's released, so an unplugged cable or a crashed app can't leave buttons held. The host sends `SET_INPUT` whenever its input changes, and at least every 100 ms while anything is pressed or deflected. When idle, it sends one neutral `SET_INPUT` and then relies on `PING` for the keepalive.

## Sequence numbers and responses

- The host increments `seq` (u8, wrapping) for each new command, and reuses it when resending.
- Each command gets exactly one response with the **same `seq`**: either the specific response type listed below, or `ACK`. `SET_INPUT` is the exception: it has no response.
- Events the device sends on its own (`STATUS`, `RUMBLE`, `AMIIBO_WRITTEN`, `LOG`) carry the device's own counter in `seq`. The host ignores it.
- The host waits **300 ms** for a response, then resends, up to 3 attempts. `AMIIBO_LOAD` waits **1500 ms**, because it writes flash.
- A `STATUS` sent in reply to `GET_STATUS` carries the request's `seq`. A host may also just take the next periodic `STATUS`.

### ACK status codes

| Code | Name | Meaning |
|---|---|---|
| 0 | OK | done |
| 1 | BAD_LENGTH | payload size wrong for this command |
| 2 | BAD_ARGUMENT | a value is out of range or invalid (for example a decrypted amiibo dump) |
| 3 | BUSY | try again later |
| 4 | NOT_FOUND | nothing to act on (for example no amiibo loaded) |
| 5 | UNSUPPORTED | unknown command, or a feature not built in |
| 6 | INTERNAL | flash or NVS error |
| 7 | BAD_STATE | not possible right now |

## Host → device commands

| Type | Name | Payload | Response |
|---|---|---|---|
| 0x01 | HELLO | `proto:u8` (=1), `host_caps:u32` (0, reserved) | `HELLO_RESP` |
| 0x02 | PING | empty | `PONG` |
| 0x03 | GET_STATUS | empty | `STATUS` |
| 0x04 | BYE | empty | `ACK`, then text mode |
| 0x10 | SET_INPUT | see below | none |
| 0x11 | CLEAR_INPUT | empty | `ACK` |
| 0x20 | AMIIBO_LOAD | `flags:u8` (bit0 = also place it on the reader), `data:u8[532..572]` | `ACK` (BAD_LENGTH, BAD_ARGUMENT) |
| 0x21 | AMIIBO_PRESENT | `present:u8` (1 = on the reader, 0 = lifted off) | `ACK` (NOT_FOUND if none loaded) |
| 0x22 | AMIIBO_CLEAR | empty | `ACK`; also erases it from flash |
| 0x23 | AMIIBO_READ | empty | `AMIIBO_DATA`, or `ACK` NOT_FOUND |
| 0x30 | PAIR | empty | `ACK`; forgets the console and enters pairing mode |
| 0x31 | SET_TYPE | `type:u8` (1 = Joy-Con L, 2 = Joy-Con R, 3 = Pro) | `ACK`, reboots after about 300 ms; the new type must be paired again |
| 0x32 | REBOOT | empty | `ACK`, reboots after about 300 ms |
| 0x33 | FACTORY_RESET | empty | `ACK`; erases pairing, type, amiibo, Wi-Fi and colors, then reboots |
| 0x34 | SET_WIFI | `enabled:u8` | `ACK`; saved, and applied right away |
| 0x35 | SET_COLORS | `flags:u8` (bit0 = custom, 0 = defaults), `body:u32`, `buttons:u32`, `left_grip:u32`, `right_grip:u32` (0x00RRGGBB) | `ACK` (UNSUPPORTED if not built in); takes effect at the next connection |
| 0x36 | GET_COLORS | empty | `COLORS` |
| 0x37 | SET_LINK | `on:u8` (0 = disconnect and stay off, 1 = connect again) | `ACK`; not saved: a restart connects again. `PAIR` also turns the link on. Firmware 1.0.2+ (capability bit6) |
| 0x38 | SET_LICENCE | `data:u8[0..1024]`: the licence envelope JSON (docs/LICENSING.md); empty erases it | `ACK` (BAD_LENGTH over 1024, INTERNAL if flash fails). Kept by `FACTORY_RESET`. Firmware 1.0.4+ (capability bit7) |
| 0x39 | GET_LICENCE | empty | `LICENCE`. Firmware 1.0.4+ (capability bit7) |

### SET_INPUT payload (17, 23 or 29 bytes)

```
buttons:u32            JC_BTN_* bitmask (table below)
lx:s16 ly:s16          left stick,  -32767..32767, +x = right, +y = up, 0 = centre
rx:s16 ry:s16          right stick, same
reserved:u8[4]         send 0 (room for triggers or a timestamp without a new message)
flags:u8               bit0 = gyro follows, bit1 = accel follows (offset 16)
[gyro_x:s16 gyro_y:s16 gyro_z:s16]     if bit0: angular rate in units of 0.1 °/s
[accel_x:s16 accel_y:s16 accel_z:s16]  if bit1: acceleration in units of 1 mg
```

- The fields follow in that order, gyro first.
- Motion axes use the controller frame of `jc_motion_t` in `components/joycon/include/joycon.h`, with the controller lying flat:
  - +X points out of the top (the shoulder buttons);
  - +Y points to the left;
  - +Z points up, out of the face.

  At rest, accel reads (0, 0, +1000) mg. The firmware writes these axes unchanged into the raw IMU fields of the input report (`jc_imu.c`), so this is the controller's own sensor frame.
- Gyro without accel is allowed: the firmware fills in accel at rest.
- With neither, the firmware sends no motion: all gyro and accel values are zero, the same as without a host.
- A `SET_INPUT` whose length doesn't match its flags is dropped, without a response.
- Host buttons are OR-ed with the board's GPIO and console buttons. A host stick that isn't centred overrides the board's own sticks.
- **Wake button.** Any non-zero `buttons` while the Switch is disconnected counts as a button press for reconnecting. It ends the 30-second pause after the Switch goes to sleep (`bt_hid_button_pressed`).

### Button bits (`buttons`)

| Bit | Button | Bit | Button |
|---|---|---|---|
| 0 | Y | 12 | Home |
| 1 | X | 13 | Capture |
| 2 | B | 16 | D-pad down |
| 3 | A | 17 | D-pad up |
| 4 | SR (right Joy-Con) | 18 | D-pad right |
| 5 | SL (right Joy-Con) | 19 | D-pad left |
| 6 | R | 20 | SR (left Joy-Con) |
| 7 | ZR | 21 | SL (left Joy-Con) |
| 8 | Minus | 22 | L |
| 9 | Plus | 23 | ZL |
| 10 | Right stick press | | |
| 11 | Left stick press | | |

Bits 14, 15 and 24–31 are reserved; send them as 0.

## Device → host

| Type | Name | Payload |
|---|---|---|
| 0x80 | ACK | `cmd:u8` (the type being answered), `status:u8` |
| 0x81 | HELLO_RESP | see below |
| 0x82 | PONG | `uptime_ms:u32` |
| 0x90 | STATUS | see below |
| 0x91 | RUMBLE | `amplitude:u8` (0..255); sent on change, at most every 10 ms |
| 0x92 | AMIIBO_WRITTEN | `data:u8[540]`: the console wrote the tag (game save data); the whole image after the write |
| 0x9F | LOG | `level:u8` (1 E, 2 W, 3 I, 4 D, 5 V), `text:u8[0..256]` (UTF-8, no trailing newline, ANSI colour codes stripped). The text is the whole formatted log line, for example `I (1234) bt_hid: connected to …` |
| 0xA3 | AMIIBO_DATA | `data:u8[540]` |
| 0xB6 | COLORS | same layout as the `SET_COLORS` payload |
| 0xB9 | LICENCE | `data:u8[0..1024]`: the stored licence, as `SET_LICENCE` wrote it; empty when there is none |

### HELLO_RESP

```
proto:u8                 PROTOCOL_VERSION of the firmware (1)
fw_version:str8          u8 length + bytes, e.g. "1.0.0" (esp_app_desc_t.version)
build_id:str8            first 8 bytes of the app ELF SHA-256 as 16 hex digits
idf_version:str8         e.g. "v5.5.7"
bt_addr:u8[6]            the board's Bluetooth address, most significant byte first
controller_type:u8       1 = Joy-Con L, 2 = Joy-Con R, 3 = Pro
capabilities:u32         bit0 amiibo, bit1 motion input, bit2 Wi-Fi, bit3 custom colors,
                         bit4 amiibo read-back, bit5 factory reset, bit6 SET_LINK (disconnect/connect),
                         bit7 licence storage (SET_LICENCE / GET_LICENCE)
max_payload:u16          1200
input_timeout_ms:u16     500
chip_id:u8[6]            firmware 1.0.4+: the factory MAC from eFuse (esp_efuse_mac_get_default),
                         most significant byte first. Unlike bt_addr it doesn't change with the
                         controller type, so it identifies the board. All zeros: couldn't be read.
```

The host must ignore extra bytes after these fields, so later versions can add to the end.

### STATUS (34 bytes)

```
bt_state:u8          0 starting, 1 pairing (discoverable), 2 reconnecting (paging the paired console),
                     3 connected, 4 off (SET_LINK 0: neither connecting nor connectable)
controller_type:u8
player_lights:u8     low nibble = LEDs on, high nibble = flashing
input_mode:u8        0x3F simple, 0x30 full, 0x31 NFC/IR, 0 = not chosen yet
flags:u16            bit0 rumble enabled by the console
                     bit1 amiibo loaded
                     bit2 amiibo on the reader
                     bit3 the game is scanning for an amiibo (console in NFC mode)
                     bit4 Wi-Fi on
                     bit5 a console is paired
                     bit6 reconnect paused (the console went to sleep; any button resumes)
                     bit7 custom colors active
                     bit8 host input currently applied (within input_timeout_ms)
host_addr:u8[6]      paired console's address, most significant byte first; zeros if none
uptime_ms:u32
reports_sent:u32
reports_failed:u32
free_heap:u32
rumble:u8            current amplitude 0..255
reserved:u8[5]       zero
```

The host must ignore extra bytes at the end.

## Example

Host `PING` with seq 5, so the body is `02 05`. Its CRC-16/CCITT-FALSE is 0x2BC8, stored little-endian as `C8 2B`. That makes the body `02 05 C8 2B`, and its COBS encoding is `05 02 05 C8 2B`. On the wire: `00 05 02 05 C8 2B 00`.

The unit tests on both sides check this vector.

## Detecting boards that don't run this firmware

- **No answer to `HELLO` within about 2 s, but text arriving:**
  - text containing `JoyConESP console ready` → legacy JoyConESP firmware from before the protocol existed;
  - any other text → some other firmware.
- **No answer at all:** reset the board into the ROM bootloader (`docs/FLASHING.md`). If the ESP serial bootloader answers there, read the chip type: only the original ESP32 has Bluetooth Classic and is compatible.
