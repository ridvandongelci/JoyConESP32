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
#include "freertos/semphr.h"
#include "freertos/task.h"
#include "sdkconfig.h"

#include "bt_hid.h"
#include "companion.h"
#include "input.h"
#include "outputs.h"
#include "storage.h"
#include "web.h"

static const char *TAG = "controller";

#define OUTPUT_MAX 64
#define QUEUE_LEN 32
#define AMIIBO_KEY "amiibo"
#define COLORS_KEY "colors" /* 4 x u32 LE 0x00RRGGBB: body, buttons, grips */
#define LOAD_OFF_READER 0x01 /* MSG_AMIIBO_LOAD report_id flag */

typedef enum {
    MSG_CONNECTED,
    MSG_DISCONNECTED,
    MSG_OUTPUT,
    MSG_AMIIBO_LOAD,
    MSG_AMIIBO_PRESENT,
    MSG_AMIIBO_CLEAR,
    MSG_REPORT_RESULT,
    MSG_SET_COLORS,
} msg_type_t;

typedef struct {
    uint8_t type;
    uint8_t report_id; /* MSG_AMIIBO_LOAD: LOAD_OFF_READER */
    uint16_t len;
    uint32_t token; /* non-zero: a caller waits for the result (post_sync) */
    uint8_t *ptr; /* MSG_AMIIBO_LOAD: heap copy, freed by the task */
    uint8_t data[OUTPUT_MAX];
} msg_t;

static jc_ctx_t s_ctx;
static jc_type_t s_type;
static QueueHandle_t s_queue;
static volatile uint32_t s_dropped;

/* Waiting callers: one at a time; the task answers token << 1 | ok. */
static SemaphoreHandle_t s_sync_lock;
static QueueHandle_t s_done;
static uint32_t s_token;

/* Copies of core state that other tasks read: the amiibo image (540 bytes,
 * too large to read field by field) and the active colors. Written on the
 * controller task only. */
static portMUX_TYPE s_mirror_lock = portMUX_INITIALIZER_UNLOCKED;
static uint8_t s_amiibo_mirror[JC_AMIIBO_SIZE];
static bool s_amiibo_mirror_valid;
static jc_colors_t s_colors;
static bool s_colors_custom;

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

/* Controller task: refresh the copies after the core changed them. */
static void mirror_amiibo(void)
{
    portENTER_CRITICAL(&s_mirror_lock);
    s_amiibo_mirror_valid = s_ctx.nfc.amiibo_loaded;
    memcpy(s_amiibo_mirror, s_ctx.nfc.amiibo, JC_AMIIBO_SIZE);
    portEXIT_CRITICAL(&s_mirror_lock);
}

static void mirror_colors(bool custom)
{
    jc_colors_t c;
    jc_get_colors(&s_ctx, &c);
    portENTER_CRITICAL(&s_mirror_lock);
    s_colors = c;
    s_colors_custom = custom;
    portEXIT_CRITICAL(&s_mirror_lock);
}

/* Colors from menuconfig; false if the build keeps the reference colors. */
static bool build_colors(jc_colors_t *out)
{
#if CONFIG_JC_CUSTOM_COLORS
    out->body = CONFIG_JC_COLOR_BODY;
    out->buttons = CONFIG_JC_COLOR_BUTTONS;
    out->left_grip = CONFIG_JC_COLOR_LEFT_GRIP;
    out->right_grip = CONFIG_JC_COLOR_RIGHT_GRIP;
    return true;
#else
    (void)out;
    return false;
#endif
}

static uint32_t get_le32(const uint8_t *p)
{
    return (uint32_t)p[0] | (uint32_t)p[1] << 8 | (uint32_t)p[2] << 16 | (uint32_t)p[3] << 24;
}

static void put_le32(uint8_t *p, uint32_t v)
{
    p[0] = (uint8_t)v;
    p[1] = (uint8_t)(v >> 8);
    p[2] = (uint8_t)(v >> 16);
    p[3] = (uint8_t)(v >> 24);
}

static void colors_to_bytes(const jc_colors_t *c, uint8_t out[16])
{
    put_le32(&out[0], c->body);
    put_le32(&out[4], c->buttons);
    put_le32(&out[8], c->left_grip);
    put_le32(&out[12], c->right_grip);
}

static void colors_from_bytes(const uint8_t in[16], jc_colors_t *c)
{
    c->body = get_le32(&in[0]) & 0xFFFFFF;
    c->buttons = get_le32(&in[4]) & 0xFFFFFF;
    c->left_grip = get_le32(&in[8]) & 0xFFFFFF;
    c->right_grip = get_le32(&in[12]) & 0xFFFFFF;
}

/* Colors saved at runtime (companion app) win over menuconfig. */
static bool load_colors(jc_colors_t *out)
{
    uint8_t b[16];
    if (storage_get_blob(COLORS_KEY, b, sizeof(b)) == sizeof(b)) {
        colors_from_bytes(b, out);
        return true;
    }
    return build_colors(out);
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
    companion_on_rumble(amp);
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
    mirror_amiibo();
    companion_on_amiibo_written(data, len);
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

/* Returns the result reported to a waiting caller. */
static bool handle(const msg_t *m)
{
    bool ok = true;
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
        ok = m->ptr && jc_amiibo_load(&s_ctx, m->ptr, m->len);
        if (ok) {
            bool on_reader = !(m->report_id & LOAD_OFF_READER);
            jc_amiibo_set_present(&s_ctx, on_reader);
            storage_set_blob(AMIIBO_KEY, s_ctx.nfc.amiibo, JC_AMIIBO_SIZE);
            mirror_amiibo();
            ESP_LOGI(TAG, "amiibo loaded%s", on_reader ? " and placed on the reader" : "");
        }
        free(m->ptr);
        break;
    case MSG_AMIIBO_PRESENT:
        jc_amiibo_set_present(&s_ctx, m->len != 0);
        if (m->len && !s_ctx.nfc.amiibo_loaded) {
            ESP_LOGW(TAG, "no amiibo loaded (use: amiibo load <hex>)");
            ok = false;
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
        mirror_amiibo();
        ESP_LOGI(TAG, "amiibo cleared");
        break;
    case MSG_SET_COLORS: {
        jc_colors_t c;
        bool custom = m->len == 16;
        if (custom) {
            colors_from_bytes(m->data, &c);
        } else {
            custom = build_colors(&c);
        }
        jc_set_colors(&s_ctx, custom ? &c : NULL);
        mirror_colors(custom);
        ESP_LOGI(TAG, "controller colors %s (the console reads them when it connects)",
                 custom ? "set" : "back to the defaults");
        break;
    }
    }
    return ok;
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
            bool ok = handle(&m);
            if (m.token) {
                uint32_t r = m.token << 1 | (ok ? 1u : 0u);
                xQueueOverwrite(s_done, &r);
            }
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
    s_done = xQueueCreate(1, sizeof(uint32_t));
    s_sync_lock = xSemaphoreCreateMutex();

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
    jc_colors_t colors;
    bool custom_colors = load_colors(&colors);
    jc_init(&s_ctx, type, mac, custom_colors ? &colors : NULL, &cb);
    mirror_colors(custom_colors);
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
    mirror_amiibo();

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

/* Posts a request and waits until the controller task has handled it. */
static ctrl_result_t post_sync(msg_t *m, uint32_t timeout_ms)
{
    if (!s_queue || !s_sync_lock) {
        free(m->ptr);
        return CTRL_BUSY;
    }
    xSemaphoreTake(s_sync_lock, portMAX_DELAY);
    uint32_t r;
    while (xQueueReceive(s_done, &r, 0) == pdTRUE) {
        /* result of an earlier request whose caller gave up waiting */
    }
    s_token = (s_token + 1) & 0x7FFFFFFFu;
    if (s_token == 0) {
        s_token = 1;
    }
    m->token = s_token;
    ctrl_result_t res = CTRL_BUSY;
    if (xQueueSend(s_queue, m, pdMS_TO_TICKS(100)) != pdTRUE) {
        free(m->ptr);
    } else {
        TickType_t start = xTaskGetTickCount();
        TickType_t limit = pdMS_TO_TICKS(timeout_ms);
        for (;;) {
            TickType_t elapsed = xTaskGetTickCount() - start;
            if (elapsed >= limit || xQueueReceive(s_done, &r, limit - elapsed) != pdTRUE) {
                break; /* still queued: the task frees m->ptr when it gets to it */
            }
            if (r >> 1 == m->token) {
                res = (r & 1) ? CTRL_OK : CTRL_FAILED;
                break;
            }
        }
    }
    xSemaphoreGive(s_sync_lock);
    return res;
}

ctrl_result_t controller_amiibo_load_sync(const uint8_t *data, size_t len, bool on_reader)
{
    if (len > UINT16_MAX) {
        return CTRL_FAILED;
    }
    msg_t m = {.type = MSG_AMIIBO_LOAD,
               .report_id = on_reader ? 0 : LOAD_OFF_READER,
               .len = (uint16_t)len};
    m.ptr = malloc(len);
    if (!m.ptr) {
        return CTRL_BUSY;
    }
    memcpy(m.ptr, data, len);
    return post_sync(&m, 1000); /* includes a flash write */
}

ctrl_result_t controller_amiibo_present_sync(bool present)
{
    msg_t m = {.type = MSG_AMIIBO_PRESENT, .len = present ? 1 : 0};
    return post_sync(&m, 300);
}

ctrl_result_t controller_amiibo_clear_sync(void)
{
    msg_t m = {.type = MSG_AMIIBO_CLEAR};
    return post_sync(&m, 1000);
}

bool controller_amiibo_read(uint8_t out[JC_AMIIBO_SIZE])
{
    portENTER_CRITICAL(&s_mirror_lock);
    bool valid = s_amiibo_mirror_valid;
    if (valid) {
        memcpy(out, s_amiibo_mirror, JC_AMIIBO_SIZE);
    }
    portEXIT_CRITICAL(&s_mirror_lock);
    return valid;
}

amiibo_check_t controller_amiibo_check(const uint8_t *data, size_t len)
{
    if (len < 532 || len > 572) {
        return AMIIBO_CHECK_BAD_SIZE;
    }
    /* Page 3 of an amiibo is its capability container, F1 10 FF EE (at
     * byte 12 of a raw dump). amiitool's decrypted layout moves it to
     * byte 4; the Switch decrypts amiibo itself and can't use those. */
    static const uint8_t cc[4] = {0xF1, 0x10, 0xFF, 0xEE};
    if (memcmp(&data[12], cc, 4) != 0 && memcmp(&data[4], cc, 4) == 0) {
        return AMIIBO_CHECK_DECRYPTED;
    }
    if (memcmp(&data[12], cc, 4) != 0) {
        ESP_LOGW(TAG, "amiibo dump has no NTAG215 header, loading it anyway");
    }
    return AMIIBO_CHECK_OK;
}

ctrl_result_t controller_set_colors(const jc_colors_t *colors)
{
    msg_t m = {.type = MSG_SET_COLORS};
    if (colors) {
        colors_to_bytes(colors, m.data);
        m.len = 16;
        storage_set_blob(COLORS_KEY, m.data, 16);
    } else {
        storage_erase(COLORS_KEY);
    }
    return post_sync(&m, 300);
}

void controller_get_colors(jc_colors_t *out, bool *custom)
{
    portENTER_CRITICAL(&s_mirror_lock);
    *out = s_colors;
    *custom = s_colors_custom;
    portEXIT_CRITICAL(&s_mirror_lock);
}

void controller_print_status(void)
{
    static const char *states[] = {"starting", "pairing", "reconnecting", "connected", "off"};
    bt_hid_state_t st = bt_hid_get_state();
    printf("type:        %s\n", jc_type_name(s_type));
    printf("bluetooth:   %s\n", st <= BT_HID_STATE_OFF ? states[st] : "?");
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
    /* The game is waiting for a tag while it has the MCU in NFC mode and
     * asked it to discover or poll; it stops polling (action NONE) or leaves
     * the 0x31 report mode when the scan ends. */
    jc_nfc_action_t action = s_ctx.nfc.action;
    out->nfc_scanning = s_ctx.connected && s_ctx.input_mode == JC_IN_NFC_IR &&
                        (action == JC_NFC_START_POLLING || action == JC_NFC_START_DISCOVERY ||
                         action == JC_NFC_DISCOVERY_AUTO_MOVE);
    portENTER_CRITICAL(&s_mirror_lock);
    out->colors_custom = s_colors_custom;
    portEXIT_CRITICAL(&s_mirror_lock);
}
