/* input.h - Physical inputs (GPIO buttons, ADC sticks) merged with console overrides. */
#pragma once

#include <stdbool.h>
#include <stdint.h>

#include "joycon.h"

/* Starts the scanning task. Samples stick rest positions, so call at boot. */
void input_init(void);

/* Current state for the next input report (thread safe). */
void input_get(jc_input_t *out);

/* Console overrides (thread safe). */
void input_press(uint32_t buttons, uint32_t duration_ms); /* press, auto release */
void input_hold(uint32_t buttons);
void input_release(uint32_t buttons);
/* x, y in -100..100 (right / up positive). */
void input_set_stick(bool left, int x, int y);
void input_clear_sticks(void);
