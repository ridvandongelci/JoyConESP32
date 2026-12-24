/*
 * companion.c - USB serial protocol for the Windows companion app
 * (companion/docs/PROTOCOL.md).
 *
 * Threading:
 *   - The console task reads the UART and feeds every byte to
 *     companion_rx_byte(). Complete frames are decoded and executed right
 *     there, so commands run in order on one task; responses are written
 *     directly (that task may block on the UART).
 *   - The companion task sends everything the device sends on its own:
 *     STATUS, RUMBLE, AMIIBO_WRITTEN and LOG frames, and runs the keepalive
 *     timeout.
 *   - The controller and Bluetooth tasks never touch the UART. Rumble and
 *     amiibo writes are recorded and the companion task is woken; log lines
 *     go through a ring buffer that drops lines when full instead of waiting.
 *   - send_frame() is the only writer in companion mode. Its mutex keeps
 *     frames whole, and since stdout uses the UART driver (console.c),
 *     printf output can only land between frames, not inside one.
 */
#include "companion.h"

#include <stdarg.h>
#include <stdio.h>
#include <string.h>

#include "driver/uart.h"
#include "esp_app_desc.h"
#include "esp_log.h"
#include "esp_mac.h"
#include "esp_system.h"
#include "esp_timer.h"
#include "freertos/FreeRTOS.h"
#include "freertos/ringbuf.h"
#include "freertos/semphr.h"
#include "freertos/task.h"
#include "sdkconfig.h"

#include "bt_hid.h"
#include "controller.h"
#include "input.h"
#include "storage.h"
#include "web.h"

static const char *TAG = "companion";

#define COMPANION_UART UART_NUM_0 /* the console port */

#define MAX_PAYLOAD 1200
#define MAX_BODY (MAX_PAYLOAD + 4)                /* type, seq, payload, crc */
#define MAX_ENCODED (MAX_BODY + MAX_BODY / 254 + 1) /* COBS worst case */

#define KEEPALIVE_TIMEOUT_MS 3000
#define STATUS_PERIOD_MS 500
#define POLL_MS 20 /* status changes go out within this (spec: 50 ms) */
#define RUMBLE_MIN_INTERVAL_MS 10
#define STALE_TEXT_US (100 * 1000)
#define REBOOT_DELAY_US (300 * 1000)
#define LOG_TEXT_MAX 256
#define LOG_RING_SIZE 4096
#define LOGS_PER_POLL 16
#define STATUS_LEN 34
#define STATUS_KEY_LEN 12 /* bytes compared for "changed": up to host_addr */

/* Host -> device */
#define CMD_HELLO 0x01
#define CMD_PING 0x02
#define CMD_GET_STATUS 0x03
#define CMD_BYE 0x04
#define CMD_SET_INPUT 0x10
#define CMD_CLEAR_INPUT 0x11
#define CMD_AMIIBO_LOAD 0x20
#define CMD_AMIIBO_PRESENT 0x21
#define CMD_AMIIBO_CLEAR 0x22
#define CMD_AMIIBO_READ 0x23
#define CMD_PAIR 0x30
#define CMD_SET_TYPE 0x31
#define CMD_REBOOT 0x32
#define CMD_FACTORY_RESET 0x33
#define CMD_SET_WIFI 0x34
#define CMD_SET_COLORS 0x35
#define CMD_GET_COLORS 0x36
#define CMD_SET_LINK 0x37
#define CMD_SET_LICENCE 0x38
#define CMD_GET_LICENCE 0x39

/* Device -> host */
#define RSP_ACK 0x80
#define RSP_HELLO 0x81
#define RSP_PONG 0x82
#define EVT_STATUS 0x90
#define EVT_RUMBLE 0x91
#define EVT_AMIIBO_WRITTEN 0x92
#define EVT_LOG 0x9F
#define RSP_AMIIBO_DATA 0xA3
#define RSP_COLORS 0xB6
#define RSP_LICENCE 0xB9

#define LICENCE_MAX 1024 /* bytes of the app's licence blob stored on the board */

/* ACK status codes */
#define ST_OK 0
#define ST_BAD_LENGTH 1
#define ST_BAD_ARGUMENT 2
#define ST_BUSY 3
#define ST_NOT_FOUND 4
#define ST_UNSUPPORTED 5
#define ST_INTERNAL 6
#define ST_BAD_STATE 7

/* HELLO_RESP capability bits */
#define CAP_AMIIBO (1u << 0)
#define CAP_MOTION (1u << 1)
#define CAP_WIFI (1u << 2)
#define CAP_COLORS (1u << 3)
#define CAP_AMIIBO_READ (1u << 4)
#define CAP_FACTORY_RESET (1u << 5)
#define CAP_LINK_CONTROL (1u << 6)
#define CAP_LICENCE (1u << 7) /* SET_LICENCE / GET_LICENCE; HELLO_RESP ends with the chip id */

/* SET_INPUT */
#define INPUT_BASE_LEN 17
#define INPUT_GYRO 0x01
#define INPUT_ACCEL 0x02

/* Companion task wake-up reasons (task notification bits) */
#define WAKE_RUMBLE (1u << 0)
#define WAKE_WRITTEN (1u << 1)
#define WAKE_LOG (1u << 2)
#define WAKE_STATUS (1u << 3)

static TaskHandle_t s_task;
static SemaphoreHandle_t s_tx_lock;
static SemaphoreHandle_t s_mode_lock;
static RingbufHandle_t s_logs;

static volatile bool s_active;
static volatile uint32_t s_last_rx_ms;
static vprintf_like_t s_prev_vprintf;
static volatile TaskHandle_t s_writer; /* task inside send_frame() */
static volatile bool s_force_status;

/* Counters (written by one task each, read for the status line) */
static volatile uint32_t s_frames_ok;
static volatile uint32_t s_crc_errors;
static volatile uint32_t s_bad_frames;
static volatile uint32_t s_logs_dropped;

/* Receive side, console task only */
static uint8_t s_rx_buf[MAX_ENCODED];
static size_t s_rx_len;
static bool s_rx_collecting;
static bool s_rx_overflow;
static int64_t s_rx_last_us;
static uint8_t s_rx_body[MAX_BODY];
static uint8_t s_rsp[MAX_PAYLOAD]; /* response payloads */

/* Send side, under s_tx_lock */
static uint8_t s_tx_body[MAX_BODY];
static uint8_t s_tx_wire[MAX_ENCODED + 2];

/* Events from the controller task */
static portMUX_TYPE s_evt_lock = portMUX_INITIALIZER_UNLOCKED;
static volatile uint8_t s_rumble;
static uint8_t s_written[JC_AMIIBO_SIZE];
static bool s_written_pending;

/* Companion task only */
static uint8_t s_evt[JC_AMIIBO_SIZE];

static uint32_t now_ms(void)
{
    return (uint32_t)(esp_timer_get_time() / 1000);
}

static void put_le16(uint8_t *p, uint16_t v)
{
    p[0] = (uint8_t)v;
    p[1] = (uint8_t)(v >> 8);
}

static void put_le32(uint8_t *p, uint32_t v)
{
    p[0] = (uint8_t)v;
    p[1] = (uint8_t)(v >> 8);
    p[2] = (uint8_t)(v >> 16);
    p[3] = (uint8_t)(v >> 24);
}

static uint16_t get_le16(const uint8_t *p)
{
    return (uint16_t)(p[0] | p[1] << 8);
}

static uint32_t get_le32(const uint8_t *p)
{
    return (uint32_t)p[0] | (uint32_t)p[1] << 8 | (uint32_t)p[2] << 16 | (uint32_t)p[3] << 24;
}

/* ------------------------------------------------------------------------ */
/* CRC and COBS                                                             */

/* CRC-16/CCITT-FALSE: poly 0x1021, init 0xFFFF, not reflected. */
static uint16_t crc16(const uint8_t *data, size_t len)
{
    uint16_t crc = 0xFFFF;
    for (size_t i = 0; i < len; i++) {
        crc ^= (uint16_t)data[i] << 8;
        for (int b = 0; b < 8; b++) {
            crc = (crc & 0x8000) ? (uint16_t)(crc << 1 ^ 0x1021) : (uint16_t)(crc << 1);
        }
    }
    return crc;
}

/* Standard COBS without a trailing zero. A block that fills up (254 data
 * bytes) at the very end of the input does not get an empty block after it.
 * out must hold len + len / 254 + 1 bytes. */
static size_t cobs_encode(const uint8_t *in, size_t len, uint8_t *out)
{
    size_t code_at = 0;
    size_t o = 1;
    uint8_t code = 1;
    for (size_t i = 0; i < len; i++) {
        if (in[i] == 0) {
            out[code_at] = code;
            code_at = o++;
            code = 1;
            continue;
        }
        out[o++] = in[i];
        if (++code == 0xFF && i + 1 < len) {
            out[code_at] = code;
            code_at = o++;
            code = 1;
        }
    }
    out[code_at] = code;
    return o;
}

/* Returns the decoded length, or SIZE_MAX if the input is not valid COBS or
 * does not fit in max bytes. */
static size_t cobs_decode(const uint8_t *in, size_t len, uint8_t *out, size_t max)
{
    size_t i = 0;
    size_t o = 0;
    while (i < len) {
        uint8_t code = in[i++];
        if (code == 0) {
            return SIZE_MAX;
        }
        for (uint8_t k = 1; k < code; k++) {
            if (i >= len || in[i] == 0 || o >= max) {
                return SIZE_MAX;
            }
            out[o++] = in[i++];
        }
        if (code != 0xFF && i < len) {
            if (o >= max) {
                return SIZE_MAX;
            }
            out[o++] = 0;
        }
    }
    return o;
}

bool companion_selftest(void)
{
    /* Runs before the task starts, so the frame buffers are free scratch. */
    bool ok = true;
    if (crc16((const uint8_t *)"123456789", 9) != 0x29B1) {
        ESP_LOGE(TAG, "self-test: CRC check value wrong");
        ok = false;
    }

    /* PING, seq 5 -> 00 05 02 05 C8 2B 00 */
    static const uint8_t ping_wire[] = {0x05, 0x02, 0x05, 0xC8, 0x2B};
    uint8_t body[4] = {CMD_PING, 5, 0, 0};
    put_le16(&body[2], crc16(body, 2));
    size_t n = cobs_encode(body, sizeof(body), s_tx_wire);
    if (n != sizeof(ping_wire) || memcmp(s_tx_wire, ping_wire, n) != 0) {
        ESP_LOGE(TAG, "self-test: PING frame encodes wrong");
        ok = false;
    }
    if (cobs_decode(ping_wire, sizeof(ping_wire), s_rx_body, sizeof(s_rx_body)) != 4 ||
        memcmp(s_rx_body, body, 4) != 0) {
        ESP_LOGE(TAG, "self-test: PING frame decodes wrong");
        ok = false;
    }

    /* Round trip over block boundaries: 600 bytes with zeros in places. */
    for (size_t i = 0; i < 600; i++) {
        s_tx_body[i] = (i % 97 == 0 || i == 254 || i == 509) ? 0 : (uint8_t)(i * 7 + 1);
    }
    for (size_t len = 250; len <= 600; len += 1) {
        n = cobs_encode(s_tx_body, len, s_tx_wire);
        bool zero = memchr(s_tx_wire, 0, n) != NULL;
        size_t d = cobs_decode(s_tx_wire, n, s_rx_body, sizeof(s_rx_body));
        if (zero || n > len + len / 254 + 1 || d != len || memcmp(s_rx_body, s_tx_body, len) != 0) {
            ESP_LOGE(TAG, "self-test: COBS round trip failed at %u bytes", (unsigned)len);
            ok = false;
            break;
        }
    }
    if (ok) {
        ESP_LOGD(TAG, "self-test passed");
    }
    return ok;
}

/* ------------------------------------------------------------------------ */
/* Sending                                                                  */

static void send_frame(uint8_t type, uint8_t seq, const uint8_t *payload, size_t len)
{
    if (len > MAX_PAYLOAD || !s_tx_lock) {
        return;
    }
    xSemaphoreTake(s_tx_lock, portMAX_DELAY);
    s_writer = xTaskGetCurrentTaskHandle();
    s_tx_body[0] = type;
    s_tx_body[1] = seq;
    if (len) {
        memcpy(&s_tx_body[2], payload, len);
    }
    put_le16(&s_tx_body[2 + len], crc16(s_tx_body, 2 + len));
    s_tx_wire[0] = 0;
    size_t n = cobs_encode(s_tx_body, len + 4, &s_tx_wire[1]);
    s_tx_wire[1 + n] = 0;
    /* Copies into the driver's TX buffer; waits only while that is full. */
    uart_write_bytes(COMPANION_UART, s_tx_wire, n + 2);
    s_writer = NULL;
    xSemaphoreGive(s_tx_lock);
}

static void send_ack(uint8_t cmd, uint8_t seq, uint8_t status)
{
    uint8_t p[2] = {cmd, status};
    send_frame(RSP_ACK, seq, p, sizeof(p));
}

static size_t build_status(uint8_t *o)
{
    controller_info_t info;
    controller_get_info(&info);
    bt_hid_stats_t bs;
    bt_hid_get_stats(&bs);
    uint8_t host[6];
    bool paired = bt_hid_get_host(host);

    uint16_t flags = 0;
    flags |= info.vibration ? 1u << 0 : 0;
    flags |= info.amiibo_loaded ? 1u << 1 : 0;
    flags |= info.amiibo_present ? 1u << 2 : 0;
    flags |= info.nfc_scanning ? 1u << 3 : 0;
    flags |= web_is_on() ? 1u << 4 : 0;
    flags |= paired ? 1u << 5 : 0;
    flags |= bt_hid_reconnect_paused() ? 1u << 6 : 0;
    flags |= info.colors_custom ? 1u << 7 : 0;
    flags |= input_host_active() ? 1u << 8 : 0;

    memset(o, 0, STATUS_LEN);
    o[0] = (uint8_t)bt_hid_get_state();
    o[1] = (uint8_t)controller_type();
    o[2] = info.player_lights;
    o[3] = info.input_mode;
    put_le16(&o[4], flags);
    memcpy(&o[6], host, 6);
    put_le32(&o[12], now_ms());
    put_le32(&o[16], bs.sent);
    put_le32(&o[20], bs.failed);
    put_le32(&o[24], esp_get_free_heap_size());
    o[28] = s_rumble;
    /* 29..33 reserved, zero */
    return STATUS_LEN;
}

/* ------------------------------------------------------------------------ */
/* Log redirection                                                          */

/* Removes ANSI escape sequences (ESC [ ... final byte) in place. */
static size_t strip_ansi(char *s, size_t len)
{
    size_t o = 0;
    for (size_t i = 0; i < len; i++) {
        if (s[i] == '\x1b' && i + 1 < len && s[i + 1] == '[') {
            i += 2;
            while (i < len && !((unsigned char)s[i] >= 0x40 && (unsigned char)s[i] <= 0x7E)) {
                i++;
            }
            continue;
        }
        s[o++] = s[i];
    }
    return o;
}

static uint8_t log_level(const char *s, size_t len)
{
    if (len >= 2 && s[1] == ' ') {
        switch (s[0]) {
        case 'E':
            return 1;
        case 'W':
            return 2;
        case 'I':
            return 3;
        case 'D':
            return 4;
        case 'V':
            return 5;
        default:
            break;
        }
    }
    return 3;
}

/* esp_log output while in companion mode. Runs on whatever task logs, so it
 * must not block: the line is queued for the companion task, or dropped. */
static int log_vprintf(const char *fmt, va_list ap)
{
    if (!s_active || !s_logs) {
        vprintf_like_t prev = s_prev_vprintf;
        return prev ? prev(fmt, ap) : vprintf(fmt, ap);
    }
    if (s_writer != NULL && s_writer == xTaskGetCurrentTaskHandle()) {
        return 0; /* logged from inside send_frame(): would recurse */
    }
    char line[1 + LOG_TEXT_MAX + 32]; /* level byte + text, room for escapes */
    int n = vsnprintf(&line[1], sizeof(line) - 1, fmt, ap);
    if (n <= 0) {
        return n;
    }
    size_t len = (size_t)n < sizeof(line) - 2 ? (size_t)n : sizeof(line) - 2;
    len = strip_ansi(&line[1], len);
    while (len > 0 && (line[len] == '\n' || line[len] == '\r')) {
        len--;
    }
    if (len == 0) {
        return n;
    }
    if (len > LOG_TEXT_MAX) {
        len = LOG_TEXT_MAX;
    }
    line[0] = (char)log_level(&line[1], len);
    if (xRingbufferSend(s_logs, line, len + 1, 0) != pdTRUE) {
        s_logs_dropped++;
    } else if (s_task) {
        xTaskNotify(s_task, WAKE_LOG, eSetBits);
    }
    return n;
}

/* ------------------------------------------------------------------------ */
/* Modes                                                                    */

static void enter_companion(void)
{
    xSemaphoreTake(s_mode_lock, portMAX_DELAY);
    if (!s_active) {
        s_last_rx_ms = now_ms();
        s_prev_vprintf = esp_log_set_vprintf(log_vprintf);
        s_active = true;
        s_force_status = true;
        xTaskNotify(s_task, WAKE_STATUS, eSetBits);
        ESP_LOGI(TAG, "companion mode on");
    }
    xSemaphoreGive(s_mode_lock);
}

static void leave_companion(const char *why)
{
    xSemaphoreTake(s_mode_lock, portMAX_DELAY);
    bool was = s_active;
    if (was) {
        s_active = false;
        esp_log_set_vprintf(s_prev_vprintf ? s_prev_vprintf : vprintf);
        input_clear_host(); /* no buttons left held by a vanished app */
    }
    xSemaphoreGive(s_mode_lock);
    if (was) {
        ESP_LOGI(TAG, "back to text mode (%s)", why);
    }
}

bool companion_active(void)
{
    return s_active;
}

static void reboot_cb(void *arg)
{
    (void)arg;
    uart_wait_tx_done(COMPANION_UART, pdMS_TO_TICKS(200)); /* let the ACK out */
    esp_restart();
}

static void reboot_soon(void)
{
    static esp_timer_handle_t t;
    if (!t) {
        esp_timer_create_args_t a = {.callback = reboot_cb, .name = "comp_reboot"};
        if (esp_timer_create(&a, &t) != ESP_OK) {
            esp_restart();
        }
    }
    esp_timer_stop(t);
    esp_timer_start_once(t, REBOOT_DELAY_US);
}

/* ------------------------------------------------------------------------ */
/* Commands (console task)                                                  */

/* u8 length + bytes; s need not be terminated within max. */
static size_t put_str8(uint8_t *o, const char *s, size_t max)
{
    size_t n = strnlen(s, max < 255 ? max : 255);
    o[0] = (uint8_t)n;
    memcpy(&o[1], s, n);
    return n + 1;
}

static uint32_t capabilities(void)
{
    uint32_t caps = CAP_AMIIBO | CAP_MOTION | CAP_COLORS | CAP_AMIIBO_READ | CAP_FACTORY_RESET |
                    CAP_LINK_CONTROL | CAP_LICENCE;
#if CONFIG_JC_WEB_ENABLED
    caps |= CAP_WIFI;
#endif
    return caps;
}

static void send_hello_resp(uint8_t seq)
{
    const esp_app_desc_t *app = esp_app_get_description();
    char build_id[17];
    for (int i = 0; i < 8; i++) {
        snprintf(&build_id[i * 2], 3, "%02x", app->app_elf_sha256[i]);
    }

    uint8_t *o = s_rsp;
    size_t n = 0;
    o[n++] = COMPANION_PROTOCOL_VERSION;
    n += put_str8(&o[n], app->version, sizeof(app->version));
    n += put_str8(&o[n], build_id, 16);
    n += put_str8(&o[n], app->idf_ver, sizeof(app->idf_ver));
    bt_hid_get_address(&o[n]); /* most significant byte first */
    n += 6;
    o[n++] = (uint8_t)controller_type();
    put_le32(&o[n], capabilities());
    n += 4;
    put_le16(&o[n], MAX_PAYLOAD);
    n += 2;
    put_le16(&o[n], INPUT_REMOTE_TIMEOUT_MS);
    n += 2;
    /* Chip id: the factory MAC from eFuse, most significant byte first. Unlike the
     * Bluetooth address it doesn't change with the controller type. */
    if (esp_efuse_mac_get_default(&o[n]) != ESP_OK) {
        memset(&o[n], 0, 6);
    }
    n += 6;
    send_frame(RSP_HELLO, seq, o, n);
}

static void cmd_hello(uint8_t seq, const uint8_t *p, size_t len)
{
    if (len < 5) {
        send_ack(CMD_HELLO, seq, ST_BAD_LENGTH);
        return;
    }
    /* Only our protocol version switches modes, but every HELLO gets an
     * answer, so a newer app can still read the firmware version (and offer
     * an update). */
    if (p[0] == COMPANION_PROTOCOL_VERSION) {
        enter_companion();
    }
    send_hello_resp(seq);
}

/* s16 -32767..32767 to the 12-bit stick range, larger = right / up (the
 * same orientation as the web page's -1000..1000 axes). */
static uint16_t stick_axis(int16_t v)
{
    int32_t x = v < -32767 ? -32767 : v;
    int32_t out = JC_STICK_CENTER + (x >= 0 ? x * (JC_STICK_MAX - JC_STICK_CENTER) / 32767
                                            : x * JC_STICK_CENTER / 32767);
    return (uint16_t)out;
}

static void cmd_set_input(const uint8_t *p, size_t len)
{
    if (len < INPUT_BASE_LEN) {
        s_bad_frames++;
        return;
    }
    uint8_t flags = p[16];
    size_t want = INPUT_BASE_LEN + ((flags & INPUT_GYRO) ? 6 : 0) + ((flags & INPUT_ACCEL) ? 6 : 0);
    if (len != want) {
        s_bad_frames++; /* no response to SET_INPUT, even when it is wrong */
        return;
    }
    uint32_t buttons = get_le32(&p[0]);
    uint16_t axes[4];
    for (int i = 0; i < 4; i++) {
        axes[i] = stick_axis((int16_t)get_le16(&p[4 + i * 2]));
    }

    jc_motion_t motion;
    jc_motion_t *m = NULL;
    if (flags & (INPUT_GYRO | INPUT_ACCEL)) {
        memset(&motion, 0, sizeof(motion));
        motion.accel_g[2] = 1.0f; /* at rest, lying flat (spec frame) */
        size_t at = INPUT_BASE_LEN;
        if (flags & INPUT_GYRO) {
            for (int i = 0; i < 3; i++) {
                motion.gyro_dps[i] = (int16_t)get_le16(&p[at + i * 2]) / 10.0f;
            }
            at += 6;
        }
        if (flags & INPUT_ACCEL) {
            for (int i = 0; i < 3; i++) {
                motion.accel_g[i] = (int16_t)get_le16(&p[at + i * 2]) / 1000.0f;
            }
        }
        m = &motion;
    }
    input_set_host(buttons, axes, m);
    if (buttons && bt_hid_get_state() != BT_HID_STATE_CONNECTED) {
        /* a tap shorter than the controller task's 100 ms look still wakes */
        bt_hid_button_pressed();
    }
}

static uint8_t ctrl_status(ctrl_result_t r, uint8_t failed)
{
    return r == CTRL_OK ? ST_OK : r == CTRL_BUSY ? ST_BUSY : failed;
}

static void handle_command(uint8_t type, uint8_t seq, const uint8_t *p, size_t len)
{
    /* Commands with a fixed payload size */
    int fixed = -1;
    switch (type) {
    case CMD_PING:
    case CMD_GET_STATUS:
    case CMD_BYE:
    case CMD_CLEAR_INPUT:
    case CMD_AMIIBO_CLEAR:
    case CMD_AMIIBO_READ:
    case CMD_PAIR:
    case CMD_REBOOT:
    case CMD_FACTORY_RESET:
    case CMD_GET_COLORS:
    case CMD_GET_LICENCE:
        fixed = 0;
        break;
    case CMD_AMIIBO_PRESENT:
    case CMD_SET_TYPE:
    case CMD_SET_WIFI:
    case CMD_SET_LINK:
        fixed = 1;
        break;
    case CMD_SET_COLORS:
        fixed = 17;
        break;
    default:
        break;
    }
    if (fixed >= 0 && len != (size_t)fixed) {
        send_ack(type, seq, ST_BAD_LENGTH);
        return;
    }

    switch (type) {
    case CMD_HELLO:
        cmd_hello(seq, p, len);
        break;

    case CMD_PING: {
        uint8_t o[4];
        put_le32(o, now_ms());
        send_frame(RSP_PONG, seq, o, sizeof(o));
        break;
    }

    case CMD_GET_STATUS:
        send_frame(EVT_STATUS, seq, s_rsp, build_status(s_rsp));
        break;

    case CMD_BYE:
        send_ack(type, seq, ST_OK);
        leave_companion("bye");
        break;

    case CMD_SET_INPUT:
        cmd_set_input(p, len);
        break;

    case CMD_CLEAR_INPUT:
        input_clear_host();
        send_ack(type, seq, ST_OK);
        break;

    case CMD_AMIIBO_LOAD: {
        if (len < 1 + 532 || len > 1 + 572) {
            send_ack(type, seq, ST_BAD_LENGTH);
            break;
        }
        if (controller_amiibo_check(&p[1], len - 1) != AMIIBO_CHECK_OK) {
            ESP_LOGW(TAG, "refused a decrypted amiibo dump; use the raw dump");
            send_ack(type, seq, ST_BAD_ARGUMENT);
            break;
        }
        ctrl_result_t r = controller_amiibo_load_sync(&p[1], len - 1, (p[0] & 0x01) != 0);
        send_ack(type, seq, ctrl_status(r, ST_BAD_ARGUMENT));
        break;
    }

    case CMD_AMIIBO_PRESENT:
        if (p[0] > 1) {
            send_ack(type, seq, ST_BAD_ARGUMENT);
            break;
        }
        send_ack(type, seq, ctrl_status(controller_amiibo_present_sync(p[0] == 1), ST_NOT_FOUND));
        break;

    case CMD_AMIIBO_CLEAR:
        send_ack(type, seq, ctrl_status(controller_amiibo_clear_sync(), ST_INTERNAL));
        break;

    case CMD_AMIIBO_READ:
        if (controller_amiibo_read(s_rsp)) {
            send_frame(RSP_AMIIBO_DATA, seq, s_rsp, JC_AMIIBO_SIZE);
        } else {
            send_ack(type, seq, ST_NOT_FOUND);
        }
        break;

    case CMD_PAIR:
        bt_hid_start_pairing();
        send_ack(type, seq, ST_OK);
        break;

    case CMD_SET_TYPE: {
        jc_type_t t = (jc_type_t)p[0];
        if (t != JC_TYPE_LEFT_JOYCON && t != JC_TYPE_RIGHT_JOYCON && t != JC_TYPE_PRO) {
            send_ack(type, seq, ST_BAD_ARGUMENT);
            break;
        }
        storage_set_type(t);
        storage_clear_host(); /* the new type has to be paired again */
        ESP_LOGI(TAG, "type set to %s, rebooting", jc_type_name(t));
        send_ack(type, seq, ST_OK);
        reboot_soon();
        break;
    }

    case CMD_SET_LINK:
        if (p[0] > 1) {
            send_ack(type, seq, ST_BAD_ARGUMENT);
            break;
        }
        bt_hid_set_link(p[0] == 1);
        send_ack(type, seq, ST_OK);
        break;

    case CMD_REBOOT:
        ESP_LOGI(TAG, "rebooting");
        send_ack(type, seq, ST_OK);
        reboot_soon();
        break;

    case CMD_FACTORY_RESET:
        ESP_LOGW(TAG, "factory reset");
        bt_hid_start_pairing(); /* also removes Bluedroid's bonds */
        if (!storage_erase_all()) {
            send_ack(type, seq, ST_INTERNAL);
            break;
        }
        send_ack(type, seq, ST_OK);
        reboot_soon();
        break;

    case CMD_SET_WIFI:
#if CONFIG_JC_WEB_ENABLED
        if (p[0] > 1) {
            send_ack(type, seq, ST_BAD_ARGUMENT);
            break;
        }
        send_ack(type, seq, web_set_enabled(p[0] == 1) ? ST_OK : ST_INTERNAL);
#else
        send_ack(type, seq, ST_UNSUPPORTED);
#endif
        break;

    case CMD_SET_COLORS: {
        jc_colors_t c = {
            .body = get_le32(&p[1]),
            .buttons = get_le32(&p[5]),
            .left_grip = get_le32(&p[9]),
            .right_grip = get_le32(&p[13]),
        };
        if ((c.body | c.buttons | c.left_grip | c.right_grip) > 0xFFFFFF) {
            send_ack(type, seq, ST_BAD_ARGUMENT);
            break;
        }
        ctrl_result_t r = controller_set_colors((p[0] & 0x01) ? &c : NULL);
        send_ack(type, seq, ctrl_status(r, ST_INTERNAL));
        break;
    }

    case CMD_GET_COLORS: {
        jc_colors_t c;
        bool custom;
        controller_get_colors(&c, &custom);
        uint8_t o[17];
        o[0] = custom ? 0x01 : 0x00;
        put_le32(&o[1], c.body);
        put_le32(&o[5], c.buttons);
        put_le32(&o[9], c.left_grip);
        put_le32(&o[13], c.right_grip);
        send_frame(RSP_COLORS, seq, o, sizeof(o));
        break;
    }

    case CMD_SET_LICENCE:
        if (len > LICENCE_MAX) {
            send_ack(type, seq, ST_BAD_LENGTH);
            break;
        }
        send_ack(type, seq, storage_set_licence(p, len) ? ST_OK : ST_INTERNAL);
        break;

    case CMD_GET_LICENCE:
        send_frame(RSP_LICENCE, seq, s_rsp, storage_get_licence(s_rsp, LICENCE_MAX));
        break;

    default:
        send_ack(type, seq, ST_UNSUPPORTED);
        break;
    }
}

/* ------------------------------------------------------------------------ */
/* Receiving (console task)                                                 */

static void process_frame(const uint8_t *enc, size_t n)
{
    size_t len = cobs_decode(enc, n, s_rx_body, sizeof(s_rx_body));
    if (len == SIZE_MAX || len < 4) {
        s_bad_frames++;
        return;
    }
    if (crc16(s_rx_body, len - 2) != get_le16(&s_rx_body[len - 2])) {
        s_crc_errors++;
        return;
    }
    s_frames_ok++;
    uint8_t type = s_rx_body[0];
    uint8_t seq = s_rx_body[1];
    const uint8_t *payload = &s_rx_body[2];
    size_t plen = len - 4;

    if (!s_active) {
        /* Text mode: only HELLO counts (e.g. frames from an app that has not
         * noticed a reboot yet are ignored until it says HELLO again). */
        if (type == CMD_HELLO) {
            cmd_hello(seq, payload, plen);
        }
        return;
    }
    s_last_rx_ms = now_ms();
    handle_command(type, seq, payload, plen);
    s_last_rx_ms = now_ms(); /* a slow command (flash, Wi-Fi) is no silence */
}

bool companion_rx_byte(uint8_t b)
{
    if (!s_task) {
        return false; /* protocol not running: everything is console text */
    }
    int64_t now = esp_timer_get_time();
    if (b == 0) {
        if (s_rx_collecting && s_rx_len > 0) {
            if (s_rx_overflow) {
                s_bad_frames++;
            } else {
                process_frame(s_rx_buf, s_rx_len);
            }
        }
        /* every 0x00 ends one frame and may start the next */
        s_rx_collecting = true;
        s_rx_len = 0;
        s_rx_overflow = false;
        s_rx_last_us = now;
        return true;
    }
    if (!s_rx_collecting) {
        if (!s_active) {
            return false; /* plain console text */
        }
        s_rx_collecting = true; /* junk before a frame: dropped at the 0x00 */
        s_rx_len = 0;
        s_rx_overflow = false;
    }
    if (s_rx_len < sizeof(s_rx_buf)) {
        s_rx_buf[s_rx_len++] = b;
    } else {
        s_rx_overflow = true;
    }
    s_rx_last_us = now;
    return true;
}

size_t companion_rx_stale(const uint8_t **data)
{
    if (s_active || !s_rx_collecting || esp_timer_get_time() - s_rx_last_us < STALE_TEXT_US) {
        return 0;
    }
    /* A stray 0x00 (line noise, Ctrl+@) in text mode: give the text back. */
    s_rx_collecting = false;
    size_t n = s_rx_len;
    s_rx_len = 0;
    s_rx_overflow = false;
    *data = s_rx_buf;
    return n;
}

/* ------------------------------------------------------------------------ */
/* Events from the controller task                                          */

void companion_on_rumble(float amplitude)
{
    if (amplitude < 0.0f) {
        amplitude = 0.0f;
    }
    if (amplitude > 1.0f) {
        amplitude = 1.0f;
    }
    uint8_t v = (uint8_t)(amplitude * 255.0f + 0.5f);
    if (v != s_rumble) {
        s_rumble = v;
        if (s_active && s_task) {
            xTaskNotify(s_task, WAKE_RUMBLE, eSetBits);
        }
    }
}

void companion_on_amiibo_written(const uint8_t *data, size_t len)
{
    if (!s_active || !s_task) {
        return;
    }
    if (len > JC_AMIIBO_SIZE) {
        len = JC_AMIIBO_SIZE;
    }
    portENTER_CRITICAL(&s_evt_lock);
    memset(s_written, 0, sizeof(s_written));
    memcpy(s_written, data, len);
    s_written_pending = true;
    portEXIT_CRITICAL(&s_evt_lock);
    xTaskNotify(s_task, WAKE_WRITTEN, eSetBits);
}

/* ------------------------------------------------------------------------ */
/* Companion task: everything the device sends on its own                   */

static void drop_queued(void)
{
    size_t size;
    void *item;
    while ((item = xRingbufferReceive(s_logs, &size, 0)) != NULL) {
        vRingbufferReturnItem(s_logs, item);
    }
    portENTER_CRITICAL(&s_evt_lock);
    s_written_pending = false;
    portEXIT_CRITICAL(&s_evt_lock);
}

static void companion_task(void *arg)
{
    (void)arg;
    uint8_t seq = 0;
    uint8_t status[STATUS_LEN];
    uint8_t last_key[STATUS_KEY_LEN] = {0};
    uint32_t last_status_ms = 0;
    uint8_t rumble_sent = 0;
    uint32_t rumble_at_ms = 0;
    bool rumble_waiting = false;

    for (;;) {
        uint32_t bits = 0;
        xTaskNotifyWait(0, UINT32_MAX, &bits,
                        pdMS_TO_TICKS(rumble_waiting ? RUMBLE_MIN_INTERVAL_MS : POLL_MS));
        if (!s_active) {
            drop_queued();
            rumble_sent = s_rumble;
            rumble_waiting = false;
            continue;
        }
        uint32_t now = now_ms();

        /* signed: the console task may have stamped a frame after "now" */
        if ((int32_t)(now - s_last_rx_ms) > KEEPALIVE_TIMEOUT_MS) {
            leave_companion("no frame from the host for 3 s");
            continue;
        }

        for (int i = 0; i < LOGS_PER_POLL; i++) {
            size_t size;
            uint8_t *item = xRingbufferReceive(s_logs, &size, 0);
            if (!item) {
                break;
            }
            send_frame(EVT_LOG, seq++, item, size);
            vRingbufferReturnItem(s_logs, item);
        }

        /* Latest amplitude only, at most every 10 ms. */
        uint8_t r = s_rumble;
        rumble_waiting = false;
        if (r != rumble_sent) {
            if (now - rumble_at_ms >= RUMBLE_MIN_INTERVAL_MS) {
                send_frame(EVT_RUMBLE, seq++, &r, 1);
                rumble_sent = r;
                rumble_at_ms = now;
            } else {
                rumble_waiting = true;
            }
        }

        bool written = false;
        portENTER_CRITICAL(&s_evt_lock);
        if (s_written_pending) {
            memcpy(s_evt, s_written, JC_AMIIBO_SIZE);
            s_written_pending = false;
            written = true;
        }
        portEXIT_CRITICAL(&s_evt_lock);
        if (written) {
            send_frame(EVT_AMIIBO_WRITTEN, seq++, s_evt, JC_AMIIBO_SIZE);
        }

        build_status(status);
        if (s_force_status || memcmp(status, last_key, STATUS_KEY_LEN) != 0 ||
            now - last_status_ms >= STATUS_PERIOD_MS) {
            s_force_status = false;
            memcpy(last_key, status, STATUS_KEY_LEN);
            last_status_ms = now;
            send_frame(EVT_STATUS, seq++, status, STATUS_LEN);
        }
        (void)bits;
    }
}

void companion_start(void)
{
    s_tx_lock = xSemaphoreCreateMutex();
    s_mode_lock = xSemaphoreCreateMutex();
    s_logs = xRingbufferCreate(LOG_RING_SIZE, RINGBUF_TYPE_NOSPLIT);
    if (!s_tx_lock || !s_mode_lock || !s_logs) {
        ESP_LOGE(TAG, "out of memory, companion protocol disabled");
        return;
    }
    companion_selftest();
    if (xTaskCreate(companion_task, "companion", 4096, NULL, 4, &s_task) != pdPASS) {
        ESP_LOGE(TAG, "task creation failed, companion protocol disabled");
        s_task = NULL;
    }
}

void companion_print_status(void)
{
    printf("companion:   %s mode, frames ok %lu, CRC errors %lu, bad frames %lu, "
           "logs dropped %lu\n",
           s_active ? "companion" : "text", (unsigned long)s_frames_ok,
           (unsigned long)s_crc_errors, (unsigned long)s_bad_frames,
           (unsigned long)s_logs_dropped);
}
