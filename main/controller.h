/* controller.h - Runs the joycon protocol core on its own task. */
#pragma once

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#include "joycon.h"

void controller_start(jc_type_t type);
jc_type_t controller_type(void);

/* Thread safe; executed on the controller task. */
void controller_amiibo_load(const uint8_t *data, size_t len); /* also saves it */
void controller_amiibo_present(bool present);
void controller_amiibo_clear(void);                            /* also erases it */

/* Result of a request the caller waits for (executed on the controller task). */
typedef enum {
    CTRL_OK,
    CTRL_FAILED, /* the request was refused (e.g. no amiibo loaded) */
    CTRL_BUSY,   /* the controller task did not take or finish it in time */
} ctrl_result_t;

/* Same as above, but wait until the controller task has done it, so a
 * following request or status read sees the result. on_reader false loads
 * the amiibo without placing it on the reader. Present fails (CTRL_FAILED)
 * when putting it on the reader with no amiibo loaded. */
ctrl_result_t controller_amiibo_load_sync(const uint8_t *data, size_t len, bool on_reader);
ctrl_result_t controller_amiibo_present_sync(bool present);
ctrl_result_t controller_amiibo_clear_sync(void);

/* Copies the current amiibo image (JC_AMIIBO_SIZE bytes, including what the
 * console wrote). Returns false if none is loaded. Thread safe. */
bool controller_amiibo_read(uint8_t out[JC_AMIIBO_SIZE]);

/* Checks a raw amiibo dump before loading it. */
typedef enum {
    AMIIBO_CHECK_OK,
    AMIIBO_CHECK_BAD_SIZE,  /* not 532..572 bytes */
    AMIIBO_CHECK_DECRYPTED, /* amiitool's decrypted layout; the Switch can't use it */
} amiibo_check_t;
amiibo_check_t controller_amiibo_check(const uint8_t *data, size_t len);

/* Controller colors in the emulated SPI data. colors NULL returns to the
 * build's defaults. Saved to flash; the console reads them when it
 * connects. */
ctrl_result_t controller_set_colors(const jc_colors_t *colors);
/* Active colors; *custom tells whether they differ from the reference
 * controller's (set at runtime or in menuconfig). Thread safe. */
void controller_get_colors(jc_colors_t *out, bool *custom);

void controller_print_status(void);

typedef struct {
    uint8_t player_lights; /* low nibble on, high nibble flashing */
    bool vibration;        /* the console enabled rumble */
    uint8_t input_mode;    /* 0x3F simple, 0x30 full, 0x31 NFC/IR */
    bool amiibo_loaded;
    bool amiibo_present;   /* on the reader */
    bool nfc_scanning;     /* the game waits for an amiibo (NFC mode, tag polling) */
    bool colors_custom;
} controller_info_t;

/* Snapshot for status displays (fields are read without locking). */
void controller_get_info(controller_info_t *out);
