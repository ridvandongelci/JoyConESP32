/* bt_hid.h - Bluetooth Classic HID device transport (ESP-IDF Bluedroid). */
#pragma once

#include <stdbool.h>
#include <stdint.h>

#include "joycon.h"

typedef enum {
    BT_HID_STATE_STARTING,
    BT_HID_STATE_PAIRING,       /* discoverable, waiting for a console */
    BT_HID_STATE_RECONNECTING,  /* paging the last console */
    BT_HID_STATE_CONNECTED,
    BT_HID_STATE_OFF,           /* disconnected on request: no connections until bt_hid_set_link(true) */
} bt_hid_state_t;

/* All callbacks run in the Bluedroid task: copy what you need and return. */
typedef struct {
    void (*connected)(void);
    void (*disconnected)(void);
    /* Output report from the console. `data` excludes the report id and is
     * only valid during the call. */
    void (*output)(uint8_t report_id, const uint8_t *data, uint16_t len);
    void (*state_changed)(bt_hid_state_t state); /* optional */
    /* Late delivery result of a report bt_hid_send() accepted. Optional. */
    void (*report_result)(uint8_t report_id, bool ok);
} bt_hid_callbacks_t;

/* Brings up the controller + Bluedroid and registers the HID device.
 * Must be called once, before anything else in this module. */
void bt_hid_init(jc_type_t type, const bt_hid_callbacks_t *cb);

/* Bluetooth address used by the device (big endian, as printed).
 * Valid after bt_hid_init(). */
void bt_hid_get_address(uint8_t mac[6]);

/* Sends an input report on the interrupt channel. Periodic reports are
 * dropped (returns false) while the link is congested; subcommand
 * replies (0x21) are always queued. */
bool bt_hid_send(uint8_t report_id, const uint8_t *data, uint16_t len);

/* Forgets the paired console and becomes discoverable, so the controller
 * can be paired from "Controllers > Change Grip/Order". */
void bt_hid_start_pairing(void);

bt_hid_state_t bt_hid_get_state(void);

/* false: drops the link to the console (if any) and stays disconnected,
 * neither paging the console nor accepting it, until called with true or
 * the board restarts. true: connects again (pages the paired console, or
 * becomes discoverable if none is paired). Pairing also turns the link on.
 * Thread safe. */
void bt_hid_set_link(bool on);

/* False while the link is off on request (bt_hid_set_link(false)). */
bool bt_hid_link_on(void);

/* Paired console's address (big endian, as printed). Returns false and
 * zeros if none is paired. Thread safe. */
bool bt_hid_get_host(uint8_t addr[6]);

/* True while reconnecting waits because the console went to sleep (the
 * 30 s pause that a button press ends). */
bool bt_hid_reconnect_paused(void);

/* Call when a button is pressed while not connected: ends the pause after
 * the console went to sleep and reconnects at once. */
void bt_hid_button_pressed(void);

/* Asks the console, once, for a link schedule with more airtime (sniff
 * 6.25..11.25 ms, 4 slots per anchor) after delay_ms. Used while it reads
 * amiibo: its own game schedule is too slow for the large NFC reports. */
void bt_hid_request_fast_link(uint32_t delay_ms);

/* Report counters since boot, for debugging. */
typedef struct {
    uint32_t sent;      /* handed to Bluedroid */
    uint32_t confirmed; /* sent over the air */
    uint32_t failed;    /* Bluedroid refused or reported failure */
    uint32_t congested; /* periodic reports skipped while the link was busy */
    uint32_t outputs;   /* output reports received from the console */
} bt_hid_stats_t;
void bt_hid_get_stats(bt_hid_stats_t *out);
