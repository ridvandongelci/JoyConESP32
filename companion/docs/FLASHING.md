# How the companion app flashes the dongle

The app writes firmware to the ESP32 itself; no esptool, Python or Arduino IDE needed. The code is
`JoyConEsp.Companion.Firmware/Flashing` (`EspRomFlasher`). It speaks the Espressif serial bootloader
protocol natively, doing the same steps as `esptool.py --chip esp32 --no-stub write_flash` (uncompressed; see
[Why the app doesn't write compressed data](#why-the-app-doesnt-write-compressed-data)).

## You can't brick the board

The first-stage bootloader is in the ESP32's **mask ROM**. Flashing can't erase or overwrite it.
If a flash fails or is cancelled halfway, if the cable comes out, or if the PC crashes, the board
may not start its firmware, but the ROM bootloader still answers. Plug it back in and click
**Install** again.

## What happens during an install

| Step | Stage shown in the app | What the app does |
|---|---|---|
| 1 | Preparing | Splits each image into 1 KiB blocks and computes its MD5. The package was already verified (signature + SHA-256, `docs/FIRMWARE-PACKAGE.md`). |
| 2 | Restarting the board into its bootloader | Closes the companion connection (`IDongleManager.RunWithPortAsync`), opens the port at 115200 baud and toggles DTR/RTS (below). |
| 3 | Waiting for the bootloader | Sends SYNC up to 7 times per reset attempt, trying several reset timings, two rounds. |
| 4 | Checking the chip | Reads the chip-detect register and eFuses. Refuses anything but an original ESP32 (only it has Bluetooth Classic) and ESP32s with Bluetooth fused off. Reads the flash chip's JEDEC id and refuses flash smaller than the package's (4 MB). |
| 5 | Switching to high-speed transfer | CHANGE_BAUDRATE to 460800, then checks the link. If the board doesn't answer, it resets and continues at 115200. |
| 6 | Erasing / Writing / Verifying | For each image (bootloader 0x1000, partition table 0x8000, app 0x10000): FLASH_BEGIN (erases the image's sectors), FLASH_DATA in 1 KiB packets (the last one padded with 0xFF), then SPI_FLASH_MD5. The chip's MD5 must equal the image's MD5. |
| 7 | Restarting the board | Hard reset (EN pulsed low through RTS, IO0 high), so the new firmware starts. |
| 8 | Waiting for the new firmware | The dongle manager reconnects; the app waits up to 20 s for HELLO to report the new version. |

If anything fails after step 5 at 460800 baud (timeout, corrupted packet, MD5 mismatch), the app
redoes the whole install once at 115200. The CH9102 bridge on many ESP32 boards is unreliable at
high rates; 115200 is slower (about 2 minutes instead of 35 seconds for a 1.3 MB app) but always works.

## Why the app doesn't write compressed data

The ESP32 ROM also has compressed write commands (FLASH_DEFL_*), and the first version of the flasher
used them. On real hardware (ESP32-D0WDQ6, 4 MB flash) this damaged data the install was meant to leave
alone. After the bootloader (0x1000) and the partition table (0x8000) were written in one session, flash
from 0x9000 to 0xFFFF held another copy of the bootloader. That range is the NVS partition, where the
firmware keeps the Switch pairing and stored amiibo, and the phy_init partition.

Every image still passed its MD5 check, because the damage was outside it. esptool shows the same
behaviour with `--no-stub --compress`. A single compressed image, or uncompressed writes, leave the rest of
the flash untouched. esptool's own default without its stub is uncompressed, so the app does the same. The
ROM's erase and write speed is the bottleneck, so this barely slows the install: about 35 s at 460800 baud
either way.

`FlasherTests.FlashPreservesDataOutsideTheImages` guards against this. The fake ROM reproduces the bug, so the
test fails if compressed writes are ever reintroduced.

## Auto-reset: how DTR and RTS reach the chip

Most ESP32 dev boards have two transistors between the USB-serial bridge and the chip:
**RTS → EN** (reset) and **DTR → IO0** (boot mode). "Asserted" pulls the pin low.
The ESP32 enters the serial bootloader when IO0 is low as EN rises.

Classic sequence (esptool's `ClassicReset`):

```
DTR=off RTS=on    EN low: chip held in reset, IO0 high
wait 100 ms
DTR=on  RTS=off   EN rises while IO0 is low → download mode
wait 50 ms        (second attempt: 550 ms, for slow boards / ESP32 rev 0)
DTR=off           IO0 released
```

A third sequence is tried for boards using Espressif's built-in USB-JTAG-serial (VID 0x303A);
it has no effect on the original ESP32 but is harmless. Hard reset after flashing: RTS on for
100 ms, then off, with DTR off.

On Windows, some drivers only apply an RTS change together with a DTR change, so every RTS change
re-sends the current DTR state (as esptool does).

## When the board won't enter the bootloader

The app shows: *"Couldn't put the board into flashing mode…"* This happens when the board has no
auto-reset circuit, the circuit is too slow, or another program holds the port. Fix:

1. Close other programs that use the port (Arduino IDE serial monitor, PuTTY, another JoyConESP window).
2. **Hold down BOOT** (sometimes labelled IO0 or FLASH).
3. While holding it, press and release **EN** (or RST/RESET), or unplug and replug the board.
4. Keep holding BOOT and click **Retry**. You can let go once writing starts.
5. Still failing? Try a different USB cable (many are charge-only) and a USB port directly on the PC.

When the board is already in the bootloader, the reset pulses do no harm.

## USB drivers

Windows 10 and 11 install most drivers automatically through Windows Update. If the board shows up
in Device Manager with a yellow warning sign, or no COM port appears:

| Bridge chip (Device Manager name) | Driver |
|---|---|
| CH9102 / CH343 ("USB-Enhanced-SERIAL CH9102") | WCH CH343SER driver (wch-ic.com) |
| CH340 / CH341 ("USB-SERIAL CH340") | WCH CH341SER driver (wch-ic.com) |
| CP2102 / CP2104 ("Silicon Labs CP210x") | Silicon Labs CP210x VCP driver (silabs.com) |
| FTDI FT232 | FTDI VCP driver (ftdichip.com) |

The app's device list shows the bridge type and flags driver problems reported by Windows.

## Protocol details (for maintainers)

- **Framing:** SLIP. 0xC0 delimits; 0xC0 → `DB DC`, 0xDB → `DB DD`.
- **Request:** `00 op len:u16 checksum:u32 data`. The checksum is 0xEF XOR every data byte, used for
  FLASH_DATA; it's 0 otherwise.
- **Response:** `01 op len:u16 value:u32 data`. The ESP32 ROM ends `data` with **4 status bytes**.
  Status byte ≠ 0 means failure, and the next byte is the error code (0x05 invalid message, 0x06
  failed, 0x07 bad checksum, 0x08 flash write error, 0x09 flash read error, 0x0B inflate error).
- **Commands used:** SYNC 0x08, READ_REG 0x0A, WRITE_REG 0x09, SPI_ATTACH 0x0D (8 zero bytes for the
  ROM), SPI_SET_PARAMS 0x0B (id 0, size, 64 KiB, 4 KiB, 256, 0xFFFF), CHANGE_BAUDRATE 0x0F
  (new, 0), FLASH_BEGIN 0x02 (exactly 16 bytes for the ESP32 ROM: image size, packet count,
  0x400, offset; the ROM erases whole sectors), FLASH_DATA 0x03 (len, seq, 0, 0 + 1 KiB of data),
  SPI_FLASH_MD5 0x13 (addr, size, 0, 0 → 32 hex chars),
  GET_SECURITY_INFO 0x14 (only to identify unknown newer chips).
- **Timeouts** (as esptool): 3 s minimum per command; erase 30 s/MB; each data packet 40 s/MB (that is,
  the 3 s minimum); MD5 8 s/MB.
- **FLASH_END:** not sent. esptool doesn't send it to the ROM loader either, and the ESP32 ROM answers it with
  an error. Every image has already been verified, and a hard reset follows.
- **Chip detection:** magic register 0x40001000 (ESP32 = 0x00F01D83). The description and MAC come
  from eFuse block 0 (0x3FF5A000) and APB_CTRL_DATE, decoded like esptool's `ESP32ROM`.
  An example description is "ESP32-D0WD-V3 (revision v3.1)".
- **Tests:** `tests/JoyConEsp.Companion.Firmware.Tests/Fakes/FakeEspRom.cs` simulates the ROM side.
  It parses SLIP, models the reset circuit and baud rate, writes into a simulated 4 MB NOR flash (bits only go 1 → 0 until erased),
  reproduces the ROM's compressed-write bug described above,
  computes MD5, and can inject failures: no sync, flaky high baud, status errors, wrong MD5,
  silence, wrong chip.

## Must still be checked on real hardware

The flasher follows esptool's protocol, but until it has run on the boards we support, check:

- CH9102 at 460800, and the automatic fallback to 115200.
- The reset timing on the CH9102, CP2102 and CH340 boards we support.
- The flash JEDEC-id read through SPI registers. It's best-effort: if it fails, the size check is skipped.
- The board reconnects after the hard reset.
