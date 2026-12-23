/* input.c - GPIO buttons, ADC sticks, pairing / amiibo buttons, console overrides,
 * web page and USB companion app input. */
#include "input.h"

#include <string.h>

#include "driver/gpio.h"
#include "esp_adc/adc_oneshot.h"
#include "esp_log.h"
#include "esp_timer.h"
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"

#include "board_config.h"
#include "bt_hid.h"
#include "controller.h"

static const char *TAG = "input";

#define SCAN_PERIOD_MS   4
#define PAIR_HOLD_US     (3 * 1000 * 1000)
#define MAX_PULSES       8

typedef struct {
    int gpio;
    bool invert;
    adc_channel_t channel;
    bool ok;
    int rest;
} stick_axis_t;

static portMUX_TYPE s_lock = portMUX_INITIALIZER_UNLOCKED;

static uint32_t s_gpio_buttons;
static uint16_t s_gpio_axes[4] = {JC_STICK_CENTER, JC_STICK_CENTER, JC_STICK_CENTER, JC_STICK_CENTER};

static uint32_t s_held;
static struct {
    uint32_t buttons;
    int64_t release_at_us;
} s_pulses[MAX_PULSES];
static bool s_stick_override[2];
static uint16_t s_override_axes[4];

static uint32_t s_remote_buttons;
static uint16_t s_remote_axes[4];
static int64_t s_remote_until_us;

static uint32_t s_host_buttons;
static uint16_t s_host_axes[4];
static bool s_host_has_motion;
static jc_motion_t s_host_motion;
static int64_t s_host_until_us;

static adc_oneshot_unit_handle_t s_adc;
static stick_axis_t s_axes[4] = {
    {.gpio = BOARD_STICK_LX_GPIO, .invert = BOARD_STICK_INVERT_LX},
    {.gpio = BOARD_STICK_LY_GPIO, .invert = BOARD_STICK_INVERT_LY},
    {.gpio = BOARD_STICK_RX_GPIO, .invert = BOARD_STICK_INVERT_RX},
    {.gpio = BOARD_STICK_RY_GPIO, .invert = BOARD_STICK_INVERT_RY},
};

/* ------------------------------------------------------------------------ */

static void setup_input_pin(int gpio)
{
    if (gpio < 0) {
        return;
    }
    gpio_config_t cfg = {
        .pin_bit_mask = 1ULL << gpio,
        .mode = GPIO_MODE_INPUT,
        .pull_up_en = GPIO_PULLUP_ENABLE,
        .pull_down_en = GPIO_PULLDOWN_DISABLE,
        .intr_type = GPIO_INTR_DISABLE,
    };
    gpio_config(&cfg);
}

static bool pressed(int gpio)
{
    return gpio >= 0 && gpio_get_level(gpio) == 0;
}

static int read_raw(stick_axis_t *a)
{
    int v = 0;
    if (!a->ok || adc_oneshot_read(s_adc, a->channel, &v) != ESP_OK) {
        return -1;
    }
    return v;
}

static void setup_sticks(void)
{
    bool any = false;
    for (int i = 0; i < 4; i++) {
        any |= s_axes[i].gpio >= 0;
    }
    if (!any) {
        return;
    }
    adc_oneshot_unit_init_cfg_t unit_cfg = {.unit_id = ADC_UNIT_1};
    if (adc_oneshot_new_unit(&unit_cfg, &s_adc) != ESP_OK) {
        ESP_LOGE(TAG, "ADC1 init failed");
        return;
    }
    adc_oneshot_chan_cfg_t ch_cfg = {.atten = ADC_ATTEN_DB_12, .bitwidth = ADC_BITWIDTH_12};
    for (int i = 0; i < 4; i++) {
        stick_axis_t *a = &s_axes[i];
        adc_unit_t unit;
        if (a->gpio < 0) {
            continue;
        }
        if (adc_oneshot_io_to_channel(a->gpio, &unit, &a->channel) != ESP_OK || unit != ADC_UNIT_1) {
            ESP_LOGE(TAG, "GPIO%d is not an ADC1 pin, stick axis %d disabled", a->gpio, i);
            continue;
        }
        if (adc_oneshot_config_channel(s_adc, a->channel, &ch_cfg) != ESP_OK) {
            continue;
        }
        a->ok = true;
        int sum = 0;
        for (int n = 0; n < 32; n++) {
            sum += read_raw(a);
        }
        a->rest = sum / 32;
        ESP_LOGI(TAG, "stick axis %d on GPIO%d, rest %d", i, a->gpio, a->rest);
    }
}

/* Raw ADC (0..4095, rest at a->rest) to the 12-bit stick range centered at 2048. */
static uint16_t map_axis(const stick_axis_t *a, int raw)
{
    if (raw < 0) {
        return JC_STICK_CENTER;
    }
    int d = raw - a->rest;
    if (d > -BOARD_STICK_DEADZONE && d < BOARD_STICK_DEADZONE) {
        return JC_STICK_CENTER;
    }
    int out;
    if (d > 0) {
        int span = 4095 - a->rest;
        out = JC_STICK_CENTER + (span > 0 ? d * (JC_STICK_MAX - JC_STICK_CENTER) / span : 0);
    } else {
        int span = a->rest;
        out = JC_STICK_CENTER + (span > 0 ? d * JC_STICK_CENTER / span : 0);
    }
    if (a->invert) {
        out = JC_STICK_MAX - out + 1;
    }
    if (out < JC_STICK_MIN) {
        out = JC_STICK_MIN;
    }
    if (out > JC_STICK_MAX) {
        out = JC_STICK_MAX;
    }
    return (uint16_t)out;
}

static void input_task(void *arg)
{
    (void)arg;
    int64_t pair_down_since = 0;
    bool pair_fired = false;
    bool tap_was_down = false;

    for (;;) {
        uint32_t buttons = 0;
        for (size_t i = 0; i < sizeof(BOARD_BUTTONS) / sizeof(BOARD_BUTTONS[0]); i++) {
            if (pressed(BOARD_BUTTONS[i].gpio)) {
                buttons |= BOARD_BUTTONS[i].button;
            }
        }
        uint16_t axes[4];
        for (int i = 0; i < 4; i++) {
            axes[i] = map_axis(&s_axes[i], read_raw(&s_axes[i]));
        }

        portENTER_CRITICAL(&s_lock);
        s_gpio_buttons = buttons;
        memcpy(s_gpio_axes, axes, sizeof(axes));
        portEXIT_CRITICAL(&s_lock);

        /* Pairing button: hold 3 s. */
        if (pressed(BOARD_PAIR_BUTTON_GPIO)) {
            int64_t now = esp_timer_get_time();
            if (pair_down_since == 0) {
                pair_down_since = now;
            } else if (!pair_fired && now - pair_down_since > PAIR_HOLD_US) {
                pair_fired = true;
                ESP_LOGI(TAG, "pair button held: entering pairing mode");
                bt_hid_start_pairing();
            }
        } else {
            pair_down_since = 0;
            pair_fired = false;
        }

        /* Amiibo tap button: rising edge. */
        bool tap = pressed(BOARD_AMIIBO_TAP_GPIO);
        if (tap && !tap_was_down) {
            controller_amiibo_present(true);
        }
        tap_was_down = tap;

        vTaskDelay(pdMS_TO_TICKS(SCAN_PERIOD_MS));
    }
}

void input_init(void)
{
    for (size_t i = 0; i < sizeof(BOARD_BUTTONS) / sizeof(BOARD_BUTTONS[0]); i++) {
        setup_input_pin(BOARD_BUTTONS[i].gpio);
    }
    setup_input_pin(BOARD_PAIR_BUTTON_GPIO);
    setup_input_pin(BOARD_AMIIBO_TAP_GPIO);
    setup_sticks();
    xTaskCreate(input_task, "input", 3072, NULL, 5, NULL);
}

/* ------------------------------------------------------------------------ */

void input_get(jc_input_t *out)
{
    int64_t now = esp_timer_get_time();
    memset(out, 0, sizeof(*out));
    out->battery = 4;

    portENTER_CRITICAL(&s_lock);
    uint32_t b = s_gpio_buttons | s_held;
    for (int i = 0; i < MAX_PULSES; i++) {
        if (s_pulses[i].buttons && now < s_pulses[i].release_at_us) {
            b |= s_pulses[i].buttons;
        } else {
            s_pulses[i].buttons = 0;
        }
    }
    bool remote = now < s_remote_until_us;
    if (remote) {
        b |= s_remote_buttons;
    }
    bool host = now < s_host_until_us;
    if (host) {
        b |= s_host_buttons;
    }
    out->buttons = b;
    const uint16_t *l = &s_gpio_axes[0];
    const uint16_t *r = &s_gpio_axes[2];
    if (remote && (s_remote_axes[0] != JC_STICK_CENTER || s_remote_axes[1] != JC_STICK_CENTER)) {
        l = &s_remote_axes[0];
    }
    if (remote && (s_remote_axes[2] != JC_STICK_CENTER || s_remote_axes[3] != JC_STICK_CENTER)) {
        r = &s_remote_axes[2];
    }
    if (host && (s_host_axes[0] != JC_STICK_CENTER || s_host_axes[1] != JC_STICK_CENTER)) {
        l = &s_host_axes[0];
    }
    if (host && (s_host_axes[2] != JC_STICK_CENTER || s_host_axes[3] != JC_STICK_CENTER)) {
        r = &s_host_axes[2];
    }
    if (host && s_host_has_motion) {
        out->motion = s_host_motion;
    }
    if (s_stick_override[0]) {
        l = &s_override_axes[0];
    }
    if (s_stick_override[1]) {
        r = &s_override_axes[2];
    }
    out->lx = l[0];
    out->ly = l[1];
    out->rx = r[0];
    out->ry = r[1];
    portEXIT_CRITICAL(&s_lock);
}

void input_press(uint32_t buttons, uint32_t duration_ms)
{
    int64_t release = esp_timer_get_time() + (int64_t)duration_ms * 1000;
    portENTER_CRITICAL(&s_lock);
    int slot = 0;
    for (int i = 0; i < MAX_PULSES; i++) {
        if (s_pulses[i].buttons == 0) {
            slot = i;
            break;
        }
        if (s_pulses[i].release_at_us < s_pulses[slot].release_at_us) {
            slot = i; /* all busy: replace the one ending first */
        }
    }
    s_pulses[slot].buttons = buttons;
    s_pulses[slot].release_at_us = release;
    portEXIT_CRITICAL(&s_lock);
}

void input_hold(uint32_t buttons)
{
    portENTER_CRITICAL(&s_lock);
    s_held |= buttons;
    portEXIT_CRITICAL(&s_lock);
}

void input_release(uint32_t buttons)
{
    portENTER_CRITICAL(&s_lock);
    s_held &= ~buttons;
    for (int i = 0; i < MAX_PULSES; i++) {
        s_pulses[i].buttons &= ~buttons;
    }
    portEXIT_CRITICAL(&s_lock);
}

/* v in -scale..scale to the 12-bit stick range. */
static uint16_t scale_to_axis(int v, int scale)
{
    if (v > scale) {
        v = scale;
    }
    if (v < -scale) {
        v = -scale;
    }
    return (uint16_t)(JC_STICK_CENTER + (v >= 0 ? v * (JC_STICK_MAX - JC_STICK_CENTER) / scale
                                                : v * JC_STICK_CENTER / scale));
}

void input_set_remote(uint32_t buttons, const int16_t axes[4])
{
    uint16_t a[4];
    for (int i = 0; i < 4; i++) {
        a[i] = scale_to_axis(axes[i], 1000);
    }
    int64_t until = esp_timer_get_time() + (int64_t)INPUT_REMOTE_TIMEOUT_MS * 1000;
    portENTER_CRITICAL(&s_lock);
    s_remote_buttons = buttons;
    memcpy(s_remote_axes, a, sizeof(a));
    s_remote_until_us = until;
    portEXIT_CRITICAL(&s_lock);
}

void input_clear_remote(void)
{
    portENTER_CRITICAL(&s_lock);
    s_remote_until_us = 0;
    portEXIT_CRITICAL(&s_lock);
}

void input_set_host(uint32_t buttons, const uint16_t axes[4], const jc_motion_t *motion)
{
    int64_t until = esp_timer_get_time() + (int64_t)INPUT_REMOTE_TIMEOUT_MS * 1000;
    portENTER_CRITICAL(&s_lock);
    s_host_buttons = buttons;
    memcpy(s_host_axes, axes, sizeof(s_host_axes));
    s_host_has_motion = motion != NULL;
    if (motion) {
        s_host_motion = *motion;
    }
    s_host_until_us = until;
    portEXIT_CRITICAL(&s_lock);
}

void input_clear_host(void)
{
    portENTER_CRITICAL(&s_lock);
    s_host_until_us = 0;
    portEXIT_CRITICAL(&s_lock);
}

bool input_host_active(void)
{
    int64_t now = esp_timer_get_time();
    portENTER_CRITICAL(&s_lock);
    bool active = now < s_host_until_us;
    portEXIT_CRITICAL(&s_lock);
    return active;
}

void input_set_stick(bool left, int x, int y)
{
    int i = left ? 0 : 1;
    portENTER_CRITICAL(&s_lock);
    s_override_axes[i * 2] = scale_to_axis(x, 100);
    s_override_axes[i * 2 + 1] = scale_to_axis(y, 100);
    s_stick_override[i] = true;
    portEXIT_CRITICAL(&s_lock);
}

void input_clear_sticks(void)
{
    portENTER_CRITICAL(&s_lock);
    s_stick_override[0] = s_stick_override[1] = false;
    portEXIT_CRITICAL(&s_lock);
}
