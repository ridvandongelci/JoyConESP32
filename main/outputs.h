/* outputs.h - Status LED, player LEDs and rumble motor. */
#pragma once

#include <stdint.h>

#include "bt_hid.h"

void outputs_init(void);
void outputs_set_status(bt_hid_state_t state);
/* Low nibble: LEDs on, high nibble: LEDs flashing (subcommand 0x30 format). */
void outputs_set_player_lights(uint8_t lights);
void outputs_set_rumble(float amplitude);
