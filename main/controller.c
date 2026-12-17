/*
 * controller.c - Glue between the Bluetooth transport and the joycon core.
 *
 * All jc_* calls happen on one task. Bluetooth events and console requests
 * are posted to it through a queue; between messages the task sleeps until
 * the next input report is due.
 */
#include "controller.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "esp_log.h"
#include "esp_timer.h"
#include "freertos/FreeRTOS.h"
#include "freertos/queue.h"
#include "freertos/task.h"
#include "sdkconfig.h"

#include "bt_hid.h"
#include "input.h"
#include "outputs.h"
#include "storage.h"
#include "web.h"

static const char *TAG = "controller";

#define OUTPUT_MAX 64
#define QUEUE_LEN 32
#define AMIIBO_KEY "amiibo"

typedef enum {
    MSG_CONNECTED,
    MSG_DISCONNECTED,
    MSG_OUTPUT,
    MSG_AMIIBO_LOAD,
    MSG_AMIIBO_PRESENT,
    MSG_AMIIBO_CLEAR,
    MSG_REPORT_RESULT,
} msg_type_t;

typedef struct {
    uint8_t type;
    uint8_t report_id;
    uint16_t len;
    uint8_t *ptr; /* MSG_AMIIBO_LOAD: heap copy, freed by the task */
    uint8_t data[OUTPUT_MAX];
} msg_t;

static jc_ctx_t s_ctx;
static jc_type_t s_type;
static QueueHandle_t s_queue;
static volatile uint32_t s_dropped;

static uint32_t now_ms(void)
{
    return (uint32_t)(esp_timer_get_time() / 1000);
}

static void post(const msg_t *m)
{
    if (!s_queue || xQueueSend(s_queue, m, 0) != pdTRUE) {
        s_dropped++;
    }
}

static const char *user_spi_key(void)
{
    static char key[8];
    snprintf(key, sizeof(key), "spi%u", (unsigned)s_type);
    return key;
}

/* ------------------------------------------------------------------------ */
/* Core callbacks (controller task)                                         */

static bool cb_send(void *user, uint8_t id, const uint8_t *data, uint16_t len)
{
    (void)user;
    return bt_hid_send(id, data, len);
}

static void cb_get_input(void *user, jc_input_t *out)
{
    (void)user;
    input_get(out);
}

static void cb_lights(void *user, uint8_t lights)
{
    (void)user;
    outputs_set_player_lights(lights);
}

static void cb_rumble(void *user, float amp)
{
    (void)user;
    outputs_set_rumble(amp);
    web_set_rumble(amp);
}

static void cb_spi_written(void *user, uint32_t addr, const uint8_t *data, uint8_t len)
{
    (void)user;
    (void)addr;
    (void)data;
    (void)len;
    storage_set_blob(user_spi_key(), s_ctx.spi_user, JC_SPI_USER_SIZE);
}

static void cb_amiibo_written(void *user, const uint8_t *data, uint16_t len)
{
    (void)user;
    storage_set_blob(AMIIBO_KEY, data, len);
    ESP_LOGI(TAG, "amiibo data written by the console and saved");
}

/* ------------------------------------------------------------------------ */
/* Bluetooth callbacks (Bluedroid task)                                     */

static void bt_connected(void)
{
    msg_t m = {.type = MSG_CONNECTED};
    post(&m);
}

static void bt_disconnected(void)
{
    msg_t m = {.type = MSG_DISCONNECTED};
    post(&m);
}

static void bt_output(uint8_t report_id, const uint8_t *data, uint16_t len)
{
    msg_t m = {.type = MSG_OUTPUT, .report_id = report_id};
    if (len > OUTPUT_MAX) {
        ESP_LOGW(TAG, "output report 0x%02x truncated (%u bytes)", report_id, len);
        len = OUTPUT_MAX;
    }
    m.len = len;
    memcpy(m.data, data, len);
    post(&m);
}

static void bt_report_result(uint8_t report_id, bool ok)
{
    if (report_id != JC_IN_FULL && report_id != JC_IN_NFC_IR) {
        return;
    }
    msg_t m = {.type = MSG_REPORT_RESULT, .report_id = report_id, .len = ok ? 1 : 0};
    post(&m);
}

static void bt_state(bt_hid_state_t state)
{
    outputs_set_status(state);
}

/* ------------------------------------------------------------------------ */

static void handle(const msg_t *m)
{
    switch (m->type) {
    case MSG_CONNECTED:
        jc_on_connected(&s_ctx, now_ms());
        break;
    case MSG_DISCONNECTED:
        jc_on_disconnected(&s_ctx);
        break;
    case MSG_OUTPUT:
        jc_handle_output(&s_ctx, m->report_id, m->data, m->len, now_ms());
        break;
    case MSG_AMIIBO_LOAD:
        if (jc_amiibo_load(&s_ctx, m->ptr, m->len)) {
            storage_set_blob(AMIIBO_KEY, s_ctx.nfc.amiibo, JC_AMIIBO_SIZE);
            ESP_LOGI(TAG, "amiibo loaded and placed on the reader");
        }
        free(m->ptr);
        break;
    case MSG_AMIIBO_PRESENT:
        jc_amiibo_set_present(&s_ctx, m->len != 0);
        if (m->len && !s_ctx.nfc.amiibo_loaded) {
            ESP_LOGW(TAG, "no amiibo loaded (use: amiibo load <hex>)");
        } else {
            ESP_LOGI(TAG, "amiibo %s", m->len ? "on the reader" : "removed");
        }
        break;
    case MSG_REPORT_RESULT:
        jc_on_report_result(&s_ctx, m->report_id, m->len != 0);
        break;
    case MSG_AMIIBO_CLEAR:
        jc_amiibo_clear(&s_ctx);
        storage_erase(AMIIBO_KEY);
        ESP_LOGI(TAG, "amiibo cleared");
        break;
    }
}

static void controller_task(void *arg)
{
    (void)arg;
    msg_t m;
    uint8_t last_mode = 0;
    for (;;) {
        uint32_t wait = jc_poll(&s_ctx, now_ms());
        if (!s_ctx.connected) {
            /* look at the buttons often enough to reconnect on a press */
            if (wait > 100) {
                wait = 100;
            }
            jc_input_t in;
            input_get(&in);
            if (in.buttons) {
                bt_hid_button_pressed();
            }
        }
        if (xQueueReceive(s_queue, &m, pdMS_TO_TICKS(wait)) == pdTRUE) {
            handle(&m);
        }
        if (s_ctx.input_mode != last_mode) {
            last_mode = s_ctx.input_mode;
            if (last_mode == JC_IN_NFC_IR) {
                /* after the console has finished its own link change */
                bt_hid_request_fast_link(300);
            }
        }
    }
}

void controller_start(jc_type_t type)
{
    s_type = type;
    s_queue = xQueueCreate(QUEUE_LEN, sizeof(msg_t));

    bt_hid_callbacks_t bt_cb = {
        .connected = bt_connected,
        .disconnected = bt_disconnected,
        .output = bt_output,
        .state_changed = bt_state,
        .report_result = bt_report_result,
    };
    /* Brings up Bluetooth and fixes our address, which jc_init needs. The
     * callbacks only post to the queue, so events wait for the task. */
    bt_hid_init(type, &bt_cb);

    uint8_t mac[6];
    bt_hid_get_address(mac);

    jc_callbacks_t cb = {
        .send_report = cb_send,
        .get_input = cb_get_input,
        .player_lights = cb_lights,
        .rumble = cb_rumble,
        .spi_written = cb_spi_written,
        .amiibo_written = cb_amiibo_written,
    };
#if CONFIG_JC_CUSTOM_COLORS
    jc_colors_t colors = {
        .body = CONFIG_JC_COLOR_BODY,
        .buttons = CONFIG_JC_COLOR_BUTTONS,
        .left_grip = CONFIG_JC_COLOR_LEFT_GRIP,
        .right_grip = CONFIG_JC_COLOR_RIGHT_GRIP,
    };
    jc_init(&s_ctx, type, mac, &colors, &cb);
#else
    jc_init(&s_ctx, type, mac, NULL, &cb);
#endif
    jc_set_timing(&s_ctx, CONFIG_JC_REPORT_INTERVAL_MS, CONFIG_JC_HANDSHAKE_DELAY_MS);

    uint8_t spi[JC_SPI_USER_SIZE];
    if (storage_get_blob(user_spi_key(), spi, sizeof(spi)) == sizeof(spi)) {
        jc_load_user_spi(&s_ctx, spi, sizeof(spi));
        ESP_LOGI(TAG, "user calibration restored");
    }

    uint8_t *amiibo = malloc(JC_AMIIBO_SIZE);
    if (amiibo && storage_get_blob(AMIIBO_KEY, amiibo, JC_AMIIBO_SIZE) == JC_AMIIBO_SIZE &&
        jc_amiibo_load(&s_ctx, amiibo, JC_AMIIBO_SIZE)) {
        jc_amiibo_set_present(&s_ctx, false); /* tap it when a game asks */
        ESP_LOGI(TAG, "stored amiibo available (amiibo tap)");
    }
    free(amiibo);

    xTaskCreatePinnedToCore(controller_task, "controller", 6144, NULL, 10, NULL, 1);
}

jc_type_t controller_type(void)
{
    return s_type;
}

void controller_amiibo_load(const uint8_t *data, size_t len)
{
    msg_t m = {.type = MSG_AMIIBO_LOAD, .len = (uint16_t)len};
    m.ptr = malloc(len);
    if (!m.ptr) {
        return;
    }
    memcpy(m.ptr, data, len);
    if (!s_queue || xQueueSend(s_queue, &m, pdMS_TO_TICKS(100)) != pdTRUE) {
        free(m.ptr);
    }
}

void controller_amiibo_present(bool present)
{
    msg_t m = {.type = MSG_AMIIBO_PRESENT, .len = present ? 1 : 0};
    post(&m);
}

void controller_amiibo_clear(void)
{
    msg_t m = {.type = MSG_AMIIBO_CLEAR};
    post(&m);
}

void controller_print_status(void)
{
    static const char *states[] = {"starting", "pairing", "reconnecting", "connected"};
    bt_hid_state_t st = bt_hid_get_state();
    printf("type:        %s\n", jc_type_name(s_type));
    printf("bluetooth:   %s\n", st <= BT_HID_STATE_CONNECTED ? states[st] : "?");
    printf("report mode: 0x%02x\n", s_ctx.input_mode);
    printf("player LEDs: 0x%02x\n", s_ctx.player_lights);
    printf("pacing:      every %lu ms%s\n",
           (unsigned long)(s_ctx.report_interval_ms + s_ctx.pace_extra_ms),
           s_ctx.pace_extra_ms ? " (slowed down: link congested)" : "");
    printf("IMU mode:    %d, vibration: %s\n", (int)s_ctx.imu_mode,
           s_ctx.vibration_enabled ? "on" : "off");
    printf("amiibo:      %s%s\n", s_ctx.nfc.amiibo_loaded ? "loaded" : "none",
           s_ctx.nfc.amiibo_present ? ", on the reader" : "");
    printf("dropped msgs: %lu\n", (unsigned long)s_dropped);

    bt_hid_stats_t bs;
    bt_hid_get_stats(&bs);
    printf("reports:     sent %lu, confirmed %lu, failed %lu, skipped (busy) %lu; "
           "from Switch %lu\n",
           (unsigned long)bs.sent, (unsigned long)bs.confirmed, (unsigned long)bs.failed,
           (unsigned long)bs.congested, (unsigned long)bs.outputs);
    jc_input_t in;
    input_get(&in);
    printf("input now:   buttons 0x%06lx, L %u/%u, R %u/%u\n", (unsigned long)in.buttons, in.lx,
           in.ly, in.rx, in.ry);
    printf("NFC:         MCU state %d, action %d\n", (int)s_ctx.nfc.mcu_state,
           (int)s_ctx.nfc.action);
}

void controller_get_info(controller_info_t *out)
{
    out->player_lights = s_ctx.player_lights;
    out->vibration = s_ctx.vibration_enabled;
    out->input_mode = s_ctx.input_mode;
    out->amiibo_loaded = s_ctx.nfc.amiibo_loaded;
    out->amiibo_present = s_ctx.nfc.amiibo_present;
}
