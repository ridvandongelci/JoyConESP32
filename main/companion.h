/*
 * companion.h - USB serial protocol for the Windows companion app.
 *
 * Framed binary protocol on the console UART (COBS + CRC-16/CCITT-FALSE),
 * specified in companion/docs/PROTOCOL.md. The text console stays the
 * default; a valid HELLO frame switches the port to companion mode until BYE
 * or 3 s without a valid frame.
 */
#pragma once

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#define COMPANION_PROTOCOL_VERSION 1

/* Creates the sender task. Call once, after the console UART driver is
 * installed. Runs companion_selftest(). */
void companion_start(void);

/* Checks CRC and COBS against the vectors in the spec; logs and returns
 * false on a mismatch. */
bool companion_selftest(void);

/* Console reader (console task only). Returns true if the byte belongs to
 * the protocol; false means it is plain console text. */
bool companion_rx_byte(uint8_t b);

/* Text mode: bytes collected after a stray 0x00 that never became a frame
 * (no byte for 100 ms). The console treats them as typed text. Returns how
 * many; *data stays valid until the next companion_rx_byte() call. */
size_t companion_rx_stale(const uint8_t **data);

/* Companion mode is on (the text console ignores the port). */
bool companion_active(void);

/* Events from the controller task. Never block: they only record the value
 * and wake the sender task. */
void companion_on_rumble(float amplitude);
void companion_on_amiibo_written(const uint8_t *data, size_t len);

/* One "companion:" line for the console status command. */
void companion_print_status(void);
