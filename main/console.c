/*
 * console.c - Serial console on the USB/UART port (115200 baud).
 *
 *   press a+b [ms]       press buttons, release after ms (default 100)
 *   hold zl / release zl / release all
 *   stick l 0 100        left stick fully up (-100..100), "stick off" to release
 *   amiibo load <hex>    load a 540 byte amiibo dump (hex, 1080 chars)
 *   amiibo tap|remove|clear
 *   pair                 forget the console, enter pairing mode
 *   type pro|left|right  change the emulated controller (reboots)
 *   wifi                 show Wi-Fi details and the controller page address
 *   wifi on|off          turn Wi-Fi and the controller page on / off (saved;
 *                        off by default)
 *   wifi <ssid> [pass]   also join a home network (no spaces; turns Wi-Fi on,
 *                        reboots)
 *   wifi forget          stop joining the home network (reboots)
 *   status, reboot, help
 *
 * The same port carries the companion app's binary protocol (companion.c):
 * a 0x00 byte starts a frame, and a valid HELLO switches the port over until
 * the app says BYE or goes quiet.
 */
#include "console.h"

#include <ctype.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>

#include "driver/uart.h"
#include "driver/uart_vfs.h"
#include "esp_log.h"
#include "esp_system.h"
#include "freertos/FreeRTOS.h"
#include "freertos/semphr.h"
#include "freertos/task.h"

#include "bt_hid.h"
#include "companion.h"
#include "controller.h"
#include "input.h"
#include "storage.h"
#include "web.h"

#define CONSOLE_UART UART_NUM_0
#define CONSOLE_LINE_MAX 1300 /* fits "amiibo load " + 572 bytes of hex */
/* Companion frames are up to ~1.2 kB and arrive while a command (flash
 * write, Wi-Fi start) may still run; logs and frames go out through the
 * TX buffer instead of busy-waiting on the FIFO. */
#define CONSOLE_RX_BUF 4096
#define CONSOLE_TX_BUF 4096
#define CONSOLE_READ_CHUNK 128

typedef struct {
    const char *name;
    uint32_t bit;
} button_name_t;

static const button_name_t k_buttons[] = {
    {"a", JC_BTN_A},          {"b", JC_BTN_B},          {"x", JC_BTN_X},
    {"y", JC_BTN_Y},          {"l", JC_BTN_L},          {"r", JC_BTN_R},
    {"zl", JC_BTN_ZL},        {"zr", JC_BTN_ZR},        {"minus", JC_BTN_MINUS},
    {"plus", JC_BTN_PLUS},    {"home", JC_BTN_HOME},    {"capture", JC_BTN_CAPTURE},
    {"lstick", JC_BTN_LSTICK}, {"rstick", JC_BTN_RSTICK}, {"up", JC_BTN_UP},
    {"down", JC_BTN_DOWN},    {"left", JC_BTN_LEFT},    {"right", JC_BTN_RIGHT},
    {"lsl", JC_BTN_L_SL},     {"lsr", JC_BTN_L_SR},     {"rsl", JC_BTN_R_SL},
    {"rsr", JC_BTN_R_SR},
};

static void help(void)
{
    printf("commands:\n"
           "  press <btn>[+<btn>...] [ms]   e.g. press a, press l+r 500\n"
           "  hold <btns> | release <btns> | release all\n"
           "  stick <l|r> <x> <y>           -100..100, up/right positive; stick off\n"
           "  amiibo load <hex> | amiibo tap | amiibo remove | amiibo clear\n"
           "  pair                          forget console, enter pairing mode\n"
           "  disconnect | connect          drop the Switch link and stay off / connect again\n"
           "  type <pro|left|right>         change controller type (reboots, re-pair)\n"
           "  wifi | wifi on | wifi off     Wi-Fi + phone page (saved, off by default)\n"
           "  wifi <ssid> [password] | wifi forget   home network (reboots)\n"
           "  status | reboot | help\n"
           "buttons: a b x y l r zl zr minus plus home capture lstick rstick\n"
           "         up down left right sl sr (lsl lsr rsl rsr)\n");
}

/* Parses "a+b,zl" into a button mask. Returns false on an unknown name. */
static bool parse_buttons(char *s, uint32_t *out)
{
    *out = 0;
    jc_type_t type = controller_type();
    char *save = NULL;
    for (char *tok = strtok_r(s, "+,", &save); tok; tok = strtok_r(NULL, "+,", &save)) {
        bool found = false;
        if (!strcasecmp(tok, "sl") || !strcasecmp(tok, "sr")) {
            bool sl = !strcasecmp(tok, "sl");
            if (type == JC_TYPE_RIGHT_JOYCON) {
                *out |= sl ? JC_BTN_R_SL : JC_BTN_R_SR;
            } else {
                *out |= sl ? JC_BTN_L_SL : JC_BTN_L_SR;
            }
            continue;
        }
        for (size_t i = 0; i < sizeof(k_buttons) / sizeof(k_buttons[0]); i++) {
            if (!strcasecmp(tok, k_buttons[i].name)) {
                *out |= k_buttons[i].bit;
                found = true;
                break;
            }
        }
        if (!found) {
            printf("unknown button '%s'\n", tok);
            return false;
        }
    }
    return *out != 0;
}

static int hexval(char c)
{
    if (c >= '0' && c <= '9') {
        return c - '0';
    }
    c = (char)tolower((unsigned char)c);
    return (c >= 'a' && c <= 'f') ? c - 'a' + 10 : -1;
}

static void cmd_amiibo(char *arg, char *rest)
{
    if (!arg) {
        printf("usage: amiibo load <hex> | tap | remove | clear\n");
    } else if (!strcasecmp(arg, "tap")) {
        controller_amiibo_present(true);
    } else if (!strcasecmp(arg, "remove")) {
        controller_amiibo_present(false);
    } else if (!strcasecmp(arg, "clear")) {
        controller_amiibo_clear();
    } else if (!strcasecmp(arg, "load") && rest) {
        static uint8_t buf[572];
        size_t n = 0;
        int hi = -1;
        for (char *p = rest; *p; p++) {
            int v = hexval(*p);
            if (v < 0) {
                continue; /* skip spaces / separators */
            }
            if (hi < 0) {
                hi = v;
            } else {
                if (n >= sizeof(buf)) {
                    printf("amiibo too large\n");
                    return;
                }
                buf[n++] = (uint8_t)((hi << 4) | v);
                hi = -1;
            }
        }
        if (n < 532) {
            printf("got %u bytes, an amiibo dump has 540\n", (unsigned)n);
            return;
        }
        if (controller_amiibo_check(buf, n) == AMIIBO_CHECK_DECRYPTED) {
            printf("this is a decrypted amiibo dump; use the raw dump read from the figure\n");
            return;
        }
        controller_amiibo_load(buf, n);
    } else {
        printf("usage: amiibo load <hex> | tap | remove | clear\n");
    }
}

static void execute(char *line)
{
    char *save = NULL;
    char *cmd = strtok_r(line, " \t", &save);
    if (!cmd) {
        return;
    }
    char *a1 = strtok_r(NULL, " \t", &save);

    if (!strcasecmp(cmd, "help") || !strcmp(cmd, "?")) {
        help();
    } else if (!strcasecmp(cmd, "press") && a1) {
        uint32_t b;
        char *ms = strtok_r(NULL, " \t", &save);
        if (parse_buttons(a1, &b)) {
            input_press(b, ms ? (uint32_t)atoi(ms) : 100);
        }
    } else if (!strcasecmp(cmd, "hold") && a1) {
        uint32_t b;
        if (parse_buttons(a1, &b)) {
            input_hold(b);
        }
    } else if (!strcasecmp(cmd, "release")) {
        uint32_t b;
        if (!a1 || !strcasecmp(a1, "all")) {
            input_release(0xFFFFFFFFUL);
        } else if (parse_buttons(a1, &b)) {
            input_release(b);
        }
    } else if (!strcasecmp(cmd, "stick") && a1) {
        char *x = strtok_r(NULL, " \t", &save);
        char *y = strtok_r(NULL, " \t", &save);
        if (!strcasecmp(a1, "off")) {
            input_clear_sticks();
        } else if ((!strcasecmp(a1, "l") || !strcasecmp(a1, "r")) && x && y) {
            input_set_stick(!strcasecmp(a1, "l"), atoi(x), atoi(y));
        } else {
            printf("usage: stick <l|r> <x> <y> | stick off\n");
        }
    } else if (!strcasecmp(cmd, "amiibo")) {
        cmd_amiibo(a1, save && *save ? save : NULL);
    } else if (!strcasecmp(cmd, "pair")) {
        bt_hid_start_pairing();
    } else if (!strcasecmp(cmd, "disconnect")) {
        bt_hid_set_link(false);
    } else if (!strcasecmp(cmd, "connect")) {
        bt_hid_set_link(true);
    } else if (!strcasecmp(cmd, "type") && a1) {
        jc_type_t t;
        if (!strcasecmp(a1, "pro")) {
            t = JC_TYPE_PRO;
        } else if (!strcasecmp(a1, "left")) {
            t = JC_TYPE_LEFT_JOYCON;
        } else if (!strcasecmp(a1, "right")) {
            t = JC_TYPE_RIGHT_JOYCON;
        } else {
            printf("usage: type <pro|left|right>\n");
            return;
        }
        storage_set_type(t);
        storage_clear_host(); /* the new type has to be paired again */
        printf("type set to %s, rebooting\n", jc_type_name(t));
        vTaskDelay(pdMS_TO_TICKS(200));
        esp_restart();
    } else if (!strcasecmp(cmd, "wifi")) {
        char *pass = strtok_r(NULL, " \t", &save);
        if (!a1) {
            web_print_status();
        } else if (!strcasecmp(a1, "forget")) {
            web_set_home_wifi(NULL, NULL);
        } else if (!strcasecmp(a1, "off") || !strcasecmp(a1, "on")) {
            bool on = !strcasecmp(a1, "on");
            if (web_set_enabled(on)) {
                printf("wifi %s (saved)\n", on ? "on" : "off");
                if (on) {
                    web_print_status();
                }
            } else {
                printf("wifi could not be started, see the log\n");
            }
        } else {
            web_set_home_wifi(a1, pass);
        }
    } else if (!strcasecmp(cmd, "fastlink")) {
        bt_hid_request_fast_link(0); /* testing: ask for the faster link schedule now */
    } else if (!strcasecmp(cmd, "status")) {
        controller_print_status();
        web_print_status();
        companion_print_status();
    } else if (!strcasecmp(cmd, "reboot")) {
        esp_restart();
    } else {
        printf("unknown command, try 'help'\n");
    }
}

static SemaphoreHandle_t s_exec_lock; /* created in console_start() */

void console_execute(const char *cmd)
{
    static char line[CONSOLE_LINE_MAX];
    if (!s_exec_lock) {
        return;
    }
    xSemaphoreTake(s_exec_lock, portMAX_DELAY);
    strlcpy(line, cmd, sizeof(line));
    execute(line);
    xSemaphoreGive(s_exec_lock);
}

/* One byte of human console input: line editing with echo. */
static void text_byte(uint8_t ch, char *line, size_t *len)
{
    if (ch == '\r' || ch == '\n') {
        if (*len > 0) {
            uart_write_bytes(CONSOLE_UART, "\r\n", 2);
            line[*len] = '\0';
            console_execute(line);
            *len = 0;
        }
    } else if (ch == 0x08 || ch == 0x7F) { /* backspace */
        if (*len > 0) {
            (*len)--;
            uart_write_bytes(CONSOLE_UART, "\b \b", 3);
        }
    } else if (*len < CONSOLE_LINE_MAX - 1 && ch >= 0x20) {
        line[(*len)++] = (char)ch;
        uart_write_bytes(CONSOLE_UART, (const char *)&ch, 1);
    }
}

static void console_task(void *arg)
{
    (void)arg;
    static char line[CONSOLE_LINE_MAX];
    static uint8_t buf[CONSOLE_READ_CHUNK];
    size_t len = 0;
    bool was_companion = false;

    printf("\nJoyConESP console ready, type 'help'\n");
    for (;;) {
        /* Short timeout: a stray 0x00's bytes are handed back as text. */
        int n = uart_read_bytes(CONSOLE_UART, buf, sizeof(buf), pdMS_TO_TICKS(20));
        for (int i = 0; i < n; i++) {
            if (!companion_rx_byte(buf[i])) {
                text_byte(buf[i], line, &len);
            }
        }
        const uint8_t *stale;
        size_t k = companion_rx_stale(&stale);
        for (size_t i = 0; i < k; i++) {
            text_byte(stale[i], line, &len);
        }
        bool companion = companion_active();
        if (companion != was_companion) {
            len = 0; /* drop a half typed line across mode changes */
            was_companion = companion;
        }
    }
}

void console_start(void)
{
    s_exec_lock = xSemaphoreCreateMutex();
    if (uart_driver_install(CONSOLE_UART, CONSOLE_RX_BUF, CONSOLE_TX_BUF, 0, NULL, 0) != ESP_OK) {
        ESP_LOGE("console", "UART driver install failed");
        return;
    }
    /* printf and the text log go through the driver too, so each write is
     * queued whole and can't split a companion frame. */
    uart_vfs_dev_use_driver(CONSOLE_UART);
    companion_start();
    /* commands (companion ones included) can start Wi-Fi on this task */
    xTaskCreate(console_task, "console", 6144, NULL, 3, NULL);
}
