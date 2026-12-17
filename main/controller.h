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

void controller_print_status(void);

typedef struct {
    uint8_t player_lights; /* low nibble on, high nibble flashing */
    bool vibration;        /* the console enabled rumble */
    uint8_t input_mode;    /* 0x3F simple, 0x30 full, 0x31 NFC/IR */
    bool amiibo_loaded;
    bool amiibo_present;   /* on the reader */
} controller_info_t;

/* Snapshot for status displays (fields are read without locking). */
void controller_get_info(controller_info_t *out);
