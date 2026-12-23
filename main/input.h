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

/* USB companion app state, thread safe. Kept apart from the web page's
 * remote state so the two can't overwrite or release each other; merged the
 * same way (buttons OR-ed, an off-center stick wins, this one before the web
 * page's) and with the same INPUT_REMOTE_TIMEOUT_MS expiry. Axes are LX, LY,
 * RX, RY already in the 12-bit stick range. motion NULL keeps the default
 * (all zero); otherwise it replaces the motion data while the state is
 * fresh. */
void input_set_host(uint32_t buttons, const uint16_t axes[4], const jc_motion_t *motion);
void input_clear_host(void);
bool input_host_active(void); /* set and not expired */
