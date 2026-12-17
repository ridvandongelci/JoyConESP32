/* outputs.c - Status LED, player LEDs and rumble motor (LEDC PWM). */
#include "outputs.h"

#include "driver/gpio.h"
#include "driver/ledc.h"
#include "freertos/FreeRTOS.h"
#include "freertos/timers.h"

#include "board_config.h"

#define TICK_MS 100
#define RUMBLE_FREQ_HZ 20000
#define RUMBLE_RES LEDC_TIMER_10_BIT

static const int k_player_leds[4] = {BOARD_PLAYER_LED1_GPIO, BOARD_PLAYER_LED2_GPIO,
                                     BOARD_PLAYER_LED3_GPIO, BOARD_PLAYER_LED4_GPIO};

static volatile bt_hid_state_t s_status = BT_HID_STATE_STARTING;
static volatile uint8_t s_lights;
static bool s_rumble_ok;
static uint32_t s_tick;

static void setup_output_pin(int gpio)
{
    if (gpio < 0) {
        return;
    }
    gpio_config_t cfg = {
        .pin_bit_mask = 1ULL << gpio,
        .mode = GPIO_MODE_OUTPUT,
        .pull_up_en = GPIO_PULLUP_DISABLE,
        .pull_down_en = GPIO_PULLDOWN_DISABLE,
        .intr_type = GPIO_INTR_DISABLE,
    };
    gpio_config(&cfg);
    gpio_set_level(gpio, 0);
}

static void set_pin(int gpio, bool on)
{
    if (gpio >= 0) {
        gpio_set_level(gpio, on ? 1 : 0);
    }
}

static void tick_cb(TimerHandle_t t)
{
    (void)t;
    s_tick++;

    bool led;
    switch (s_status) {
    case BT_HID_STATE_PAIRING:
        led = s_tick & 1; /* 5 Hz */
        break;
    case BT_HID_STATE_RECONNECTING:
        led = (s_tick % 10) == 0; /* short blink every second */
        break;
    case BT_HID_STATE_CONNECTED:
        led = true;
        break;
    default:
        led = false;
        break;
    }
    set_pin(BOARD_STATUS_LED_GPIO, BOARD_STATUS_LED_ACTIVE_HIGH ? led : !led);

    bool flash_on = (s_tick / 3) & 1;
    uint8_t lights = s_lights;
    for (int i = 0; i < 4; i++) {
        bool on = (lights >> i) & 1;
        bool flash = (lights >> (i + 4)) & 1;
        set_pin(k_player_leds[i], on || (flash && flash_on));
    }
}

void outputs_init(void)
{
    setup_output_pin(BOARD_STATUS_LED_GPIO);
    for (int i = 0; i < 4; i++) {
        setup_output_pin(k_player_leds[i]);
    }

    if (BOARD_RUMBLE_GPIO >= 0) {
        ledc_timer_config_t timer = {
            .speed_mode = LEDC_LOW_SPEED_MODE,
            .duty_resolution = RUMBLE_RES,
            .timer_num = LEDC_TIMER_0,
            .freq_hz = RUMBLE_FREQ_HZ,
            .clk_cfg = LEDC_AUTO_CLK,
        };
        ledc_channel_config_t ch = {
            .gpio_num = BOARD_RUMBLE_GPIO,
            .speed_mode = LEDC_LOW_SPEED_MODE,
            .channel = LEDC_CHANNEL_0,
            .timer_sel = LEDC_TIMER_0,
            .duty = 0,
            .hpoint = 0,
        };
        s_rumble_ok = ledc_timer_config(&timer) == ESP_OK && ledc_channel_config(&ch) == ESP_OK;
    }

    TimerHandle_t t = xTimerCreate("leds", pdMS_TO_TICKS(TICK_MS), pdTRUE, NULL, tick_cb);
    xTimerStart(t, 0);
}

void outputs_set_status(bt_hid_state_t state)
{
    s_status = state;
}

void outputs_set_player_lights(uint8_t lights)
{
    s_lights = lights;
}

void outputs_set_rumble(float amplitude)
{
    if (!s_rumble_ok) {
        return;
    }
    if (amplitude < 0.0f) {
        amplitude = 0.0f;
    }
    if (amplitude > 1.0f) {
        amplitude = 1.0f;
    }
    uint32_t duty = (uint32_t)(amplitude * ((1u << RUMBLE_RES) - 1));
    ledc_set_duty(LEDC_LOW_SPEED_MODE, LEDC_CHANNEL_0, duty);
    ledc_update_duty(LEDC_LOW_SPEED_MODE, LEDC_CHANNEL_0);
}
