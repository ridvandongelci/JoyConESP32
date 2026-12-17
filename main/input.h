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

/* Remote controller (web page) state, thread safe. Buttons are OR-ed with the
 * other sources; a remote stick that is off center wins over a GPIO stick.
 * Axes are LX, LY, RX, RY in -1000..1000 (right / up positive). The state
 * expires unless refreshed within INPUT_REMOTE_TIMEOUT_MS, so a phone that
 * drops off Wi-Fi can't leave buttons held. */
#define INPUT_REMOTE_TIMEOUT_MS 500
void input_set_remote(uint32_t buttons, const int16_t axes[4]);
void input_clear_remote(void);
