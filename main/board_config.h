/*
 * board_config.h - Pin assignments. Edit to match your wiring.
 *
 * Buttons: momentary switch between the GPIO and GND (internal pull-up is
 * enabled, pressed = LOW). Use -1 for buttons you don't wire.
 * Avoid GPIO 6-11 (flash) and 34-39 for buttons (no internal pull-ups).
 *
 * Sticks: potentiometer wiper to an ADC1 pin (GPIO 32-39), ends to 3V3/GND.
 * Leave at -1 when not wired, otherwise a floating pin makes the stick drift.
 * The rest position is sampled at boot: don't touch the sticks while booting.
 */
#pragma once

#include "joycon.h"

typedef struct {
    int gpio;
    uint32_t button; /* JC_BTN_* */
} board_button_t;

static const board_button_t BOARD_BUTTONS[] __attribute__((unused)) = {
    {27, JC_BTN_A},
    {14, JC_BTN_B},
    {4, JC_BTN_X},
    {16, JC_BTN_Y},
    {32, JC_BTN_UP},
    {33, JC_BTN_DOWN},
    {25, JC_BTN_LEFT},
    {26, JC_BTN_RIGHT},
    {17, JC_BTN_L},
    {18, JC_BTN_R},
    {19, JC_BTN_ZL},
    {21, JC_BTN_ZR},
    {22, JC_BTN_MINUS},
    {23, JC_BTN_PLUS},
    {13, JC_BTN_HOME},
    {-1, JC_BTN_CAPTURE},
    {-1, JC_BTN_LSTICK},
    {-1, JC_BTN_RSTICK},
    {-1, JC_BTN_L_SL},  /* Joy-Con (L) side buttons */
    {-1, JC_BTN_L_SR},
    {-1, JC_BTN_R_SL},  /* Joy-Con (R) side buttons */
    {-1, JC_BTN_R_SR},
};

/* Analog sticks (ADC1 GPIOs, e.g. 36, 39, 34, 35), -1 = not wired. */
#define BOARD_STICK_LX_GPIO -1
#define BOARD_STICK_LY_GPIO -1
#define BOARD_STICK_RX_GPIO -1
#define BOARD_STICK_RY_GPIO -1
#define BOARD_STICK_INVERT_LX 0
#define BOARD_STICK_INVERT_LY 0 /* set to 1 if pushing up lowers the reading */
#define BOARD_STICK_INVERT_RX 0
#define BOARD_STICK_INVERT_RY 0
#define BOARD_STICK_DEADZONE  80 /* 12-bit units around the rest position */

/* Hold for 3 s to forget the paired console and enter pairing mode.
 * GPIO0 is the BOOT button on most ESP32 dev boards. */
#define BOARD_PAIR_BUTTON_GPIO 0

/* Press to put the loaded amiibo on the "reader" (-1 = console only). */
#define BOARD_AMIIBO_TAP_GPIO -1

/* Outputs, -1 = not used. */
#define BOARD_STATUS_LED_GPIO 2 /* blinks fast: pairing, slow: reconnecting, on: connected */
#define BOARD_STATUS_LED_ACTIVE_HIGH 1
#define BOARD_PLAYER_LED1_GPIO -1 /* player LEDs, left to right */
#define BOARD_PLAYER_LED2_GPIO -1
#define BOARD_PLAYER_LED3_GPIO -1
#define BOARD_PLAYER_LED4_GPIO -1
#define BOARD_RUMBLE_GPIO -1 /* PWM to a motor driver / transistor, never drive a motor directly */
