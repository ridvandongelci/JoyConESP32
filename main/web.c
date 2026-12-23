/*
 * web.c - Wi-Fi access point (+ optional home network), captive DNS, mDNS and
 * an HTTP/WebSocket server for the touch controller page (web/index.html).
 *
 * Threading: the client table and everything that sends frames run on the
 * HTTP server task (handlers, close callback, httpd_queue_work jobs). Other
 * tasks only set flags / values and queue work.
 */
#include "web.h"

#include <stdio.h>
#include <string.h>

#include "sdkconfig.h"

#if CONFIG_JC_WEB_ENABLED

#include "esp_event.h"
#include "esp_http_server.h"
#include "esp_log.h"
#include "esp_mac.h"
#include "esp_netif.h"
#include "esp_system.h"
#include "esp_timer.h"
#include "esp_wifi.h"
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"
#include "lwip/sockets.h"
#include "mdns.h"

#include "bt_hid.h"
#include "console.h"
#include "controller.h"
#include "input.h"
#include "storage.h"

static const char *TAG = "web";

#define MAX_CLIENTS 4
#define STATUS_PERIOD_US (500 * 1000)
#define RECONNECT_MIN_MS 2000
#define RECONNECT_MAX_MS 10000
#define KEY_HOME_SSID "wifi_ssid"
#define KEY_HOME_PASS "wifi_pass"
#define KEY_WIFI_ON "wifi_on" /* Wi-Fi is off unless this is set */

#define MSG_INPUT 0x01
#define MSG_RUMBLE 0x10
#define INPUT_FRAME_LEN 13
#define AMIIBO_MIN 532
#define AMIIBO_MAX 572

extern const char index_html_start[] asm("_binary_index_html_start");
extern const char index_html_end[] asm("_binary_index_html_end");

typedef struct {
    int fd; /* -1: free */
    uint32_t buttons;
    int16_t axes[4];
    int64_t updated_us;
} client_t;

static httpd_handle_t s_server;
static client_t s_clients[MAX_CLIENTS];

static esp_netif_t *s_ap_netif;
static esp_netif_t *s_sta_netif;
static char s_ap_ssid[33];
static char s_ap_ip[16] = "192.168.4.1";
static uint32_t s_ap_ip_addr;
static char s_home_ssid[33];
static char s_home_ip[16];
static volatile bool s_home_connected;
static volatile bool s_ap_on = true;
static bool s_inited;           /* netif, Wi-Fi driver, servers set up (once) */
static volatile bool s_running; /* Wi-Fi started */
static uint32_t s_reconnect_ms = RECONNECT_MIN_MS;
static esp_timer_handle_t s_reconnect_timer;

static uint32_t s_input_frames;
static int64_t s_last_input_us;
static volatile uint8_t s_rumble;
static volatile bool s_rumble_pending;

/* ------------------------------------------------------------------------ */
/* Helpers                                                                  */

static void restart_cb(void *arg)
{
    (void)arg;
    esp_restart();
}

static void restart_soon(void)
{
    static esp_timer_handle_t t;
    if (!t) {
        esp_timer_create_args_t a = {.callback = restart_cb, .name = "restart"};
        esp_timer_create(&a, &t);
    }
    esp_timer_start_once(t, 800 * 1000);
}

/* Appends a JSON string literal (with quotes) to buf. */
static size_t json_str(char *buf, size_t pos, size_t size, const char *s)
{
    if (pos < size) {
        buf[pos++] = '"';
    }
    for (; *s && pos + 7 < size; s++) {
        unsigned char ch = (unsigned char)*s;
        if (ch == '"' || ch == '\\') {
            buf[pos++] = '\\';
            buf[pos++] = (char)ch;
        } else if (ch < 0x20) {
            pos += (size_t)snprintf(&buf[pos], size - pos, "\\u%04x", ch);
        } else {
            buf[pos++] = (char)ch;
        }
    }
    if (pos < size) {
        buf[pos++] = '"';
    }
    if (pos < size) {
        buf[pos] = '\0';
    }
    return pos;
}

static const char *type_key(jc_type_t t)
{
    switch (t) {
    case JC_TYPE_LEFT_JOYCON:
        return "left";
    case JC_TYPE_RIGHT_JOYCON:
        return "right";
    default:
        return "pro";
    }
}

/* ------------------------------------------------------------------------ */
/* WebSocket clients (HTTP server task only)                                */

static client_t *find_client(int fd)
{
    for (int i = 0; i < MAX_CLIENTS; i++) {
        if (s_clients[i].fd == fd) {
            return &s_clients[i];
        }
    }
    return NULL;
}

static client_t *add_client(int fd)
{
    client_t *c = find_client(fd);
    if (!c) {
        c = find_client(-1);
    }
    if (c) {
        memset(c, 0, sizeof(*c));
        c->fd = fd;
    }
    return c;
}

/* Combines all pages that are still sending (two phones, or a phone with the
 * login pop-up and Chrome both open) into the remote input. */
static void merge_inputs(void)
{
    int64_t now = esp_timer_get_time();
    uint32_t buttons = 0;
    int16_t axes[4] = {0};
    int64_t left_at = 0, right_at = 0;
    bool any = false;

    for (int i = 0; i < MAX_CLIENTS; i++) {
        client_t *c = &s_clients[i];
        if (c->fd < 0 || now - c->updated_us > INPUT_REMOTE_TIMEOUT_MS * 1000LL) {
            continue;
        }
        any = true;
        buttons |= c->buttons;
        if ((c->axes[0] || c->axes[1]) && c->updated_us > left_at) {
            axes[0] = c->axes[0];
            axes[1] = c->axes[1];
            left_at = c->updated_us;
        }
        if ((c->axes[2] || c->axes[3]) && c->updated_us > right_at) {
            axes[2] = c->axes[2];
            axes[3] = c->axes[3];
            right_at = c->updated_us;
        }
    }
    if (any) {
        input_set_remote(buttons, axes);
    } else {
        input_clear_remote();
    }
}

static void send_frame(int fd, httpd_ws_type_t type, const void *data, size_t len)
{
    if (httpd_ws_get_fd_info(s_server, fd) != HTTPD_WS_CLIENT_WEBSOCKET) {
        return;
    }
    httpd_ws_frame_t f = {
        .final = true,
        .type = type,
        .payload = (uint8_t *)data,
        .len = len,
    };
    httpd_ws_send_frame_async(s_server, fd, &f);
}

static void send_all(httpd_ws_type_t type, const void *data, size_t len)
{
    for (int i = 0; i < MAX_CLIENTS; i++) {
        if (s_clients[i].fd >= 0) {
            send_frame(s_clients[i].fd, type, data, len);
        }
    }
}

static void send_text(int fd, const char *kind, const char *text)
{
    char buf[200];
    size_t n = (size_t)snprintf(buf, sizeof(buf), "{\"t\":\"%s\",\"text\":", kind);
    n = json_str(buf, n, sizeof(buf) - 2, text);
    buf[n++] = '}';
    buf[n] = '\0';
    send_frame(fd, HTTPD_WS_TYPE_TEXT, buf, n);
}

static size_t build_status(char *buf, size_t size)
{
    static const char *states[] = {"starting", "pairing", "reconnecting", "connected", "off"};
    controller_info_t info;
    controller_get_info(&info);
    bt_hid_state_t st = bt_hid_get_state();
    jc_type_t type = controller_type();

    size_t n = (size_t)snprintf(
        buf, size, "{\"t\":\"status\",\"bt\":\"%s\",\"type\":\"%s\",\"typeName\":\"%s\","
                   "\"lights\":%u,\"vib\":%s,\"mode\":%u,\"amiibo\":\"%s\",\"heap\":%lu,\"ap\":",
        st <= BT_HID_STATE_OFF ? states[st] : "?", type_key(type), jc_type_name(type),
        info.player_lights, info.vibration ? "true" : "false", info.input_mode,
        !info.amiibo_loaded ? "none" : info.amiibo_present ? "present" : "loaded",
        (unsigned long)esp_get_free_heap_size());
    n = json_str(buf, n, size, s_ap_ssid);
    n += (size_t)snprintf(&buf[n], size - n,
                          ",\"apOn\":%s,\"apIp\":\"%s\",\"host\":\"%s.local\",\"home\":",
                          s_ap_on ? "true" : "false", s_ap_ip, CONFIG_JC_WEB_HOSTNAME);
    n = json_str(buf, n, size, s_home_ssid);
    n += (size_t)snprintf(&buf[n], size - n, ",\"homeIp\":\"%s\"}",
                          s_home_connected ? s_home_ip : "");
    return n < size ? n : size - 1;
}

static void status_work(void *arg)
{
    (void)arg;
    char buf[400];
    size_t n = build_status(buf, sizeof(buf));
    send_all(HTTPD_WS_TYPE_TEXT, buf, n);
}

static void rumble_work(void *arg)
{
    (void)arg;
    s_rumble_pending = false;
    uint8_t msg[2] = {MSG_RUMBLE, s_rumble};
    send_all(HTTPD_WS_TYPE_BINARY, msg, sizeof(msg));
}

static void status_timer_cb(void *arg)
{
    (void)arg;
    if (s_server) {
        httpd_queue_work(s_server, status_work, NULL);
    }
}

void web_set_rumble(float amplitude)
{
    if (amplitude < 0.0f) {
        amplitude = 0.0f;
    }
    if (amplitude > 1.0f) {
        amplitude = 1.0f;
    }
    s_rumble = (uint8_t)(amplitude * 255.0f + 0.5f);
    if (s_server && !s_rumble_pending) {
        s_rumble_pending = true;
        if (httpd_queue_work(s_server, rumble_work, NULL) != ESP_OK) {
            s_rumble_pending = false;
        }
    }
}

static void handle_text(httpd_req_t *req, char *text)
{
    int fd = httpd_req_to_sockfd(req);
    if (!strncmp(text, "wifi\x1f", 5)) {
        char *ssid = text + 5;
        char *pass = strchr(ssid, '\x1f');
        if (pass) {
            *pass++ = '\0';
        }
        if (*ssid && strlen(ssid) > 32) {
            send_text(fd, "msg", "Network name is too long (max 32 characters).");
        } else if (*ssid && pass && *pass && (strlen(pass) < 8 || strlen(pass) > 63)) {
            send_text(fd, "msg", "Wi-Fi passwords are 8 to 63 characters.");
        } else {
            send_text(fd, "msg", *ssid ? "Saved. Restarting to join the network..."
                                       : "Home network forgotten. Restarting...");
            web_set_home_wifi(*ssid ? ssid : NULL, pass);
        }
        return;
    }
    ESP_LOGI(TAG, "page command: %s", text);
    console_execute(text);
    send_text(fd, "ack", text);
}

/* Registers a page on its first frame: ESP-IDF 5.x completes the WebSocket
 * handshake itself and does not call the handler for it. */
static client_t *client_for(int fd)
{
    client_t *c = find_client(fd);
    if (c) {
        return c;
    }
    c = add_client(fd);
    if (c) {
        ESP_LOGI(TAG, "controller page connected");
        httpd_queue_work(s_server, status_work, NULL);
    } else {
        ESP_LOGW(TAG, "too many pages open, ignoring one");
    }
    return c;
}

static esp_err_t ws_handler(httpd_req_t *req)
{
    int fd = httpd_req_to_sockfd(req);
    if (req->method == HTTP_GET) {
        return ESP_OK; /* handshake (only called by older ESP-IDF versions) */
    }

    uint8_t buf[160];
    httpd_ws_frame_t f = {.payload = buf};
    esp_err_t err = httpd_ws_recv_frame(req, &f, 0);
    if (err != ESP_OK) {
        return err;
    }
    if (f.len >= sizeof(buf)) {
        return ESP_ERR_INVALID_SIZE; /* closes the socket */
    }
    err = httpd_ws_recv_frame(req, &f, f.len);
    if (err != ESP_OK) {
        return err;
    }

    client_t *c = client_for(fd);
    if (f.type == HTTPD_WS_TYPE_BINARY && f.len == INPUT_FRAME_LEN && buf[0] == MSG_INPUT) {
        if (c) {
            c->buttons = (uint32_t)buf[1] | (uint32_t)buf[2] << 8 | (uint32_t)buf[3] << 16 |
                         (uint32_t)buf[4] << 24;
            for (int i = 0; i < 4; i++) {
                c->axes[i] = (int16_t)(buf[5 + i * 2] | buf[6 + i * 2] << 8);
            }
            c->updated_us = esp_timer_get_time();
            s_input_frames++;
            s_last_input_us = c->updated_us;
            merge_inputs();
        }
    } else if (f.type == HTTPD_WS_TYPE_TEXT) {
        buf[f.len] = '\0';
        handle_text(req, (char *)buf);
    }
    return ESP_OK;
}

static void on_close(httpd_handle_t hd, int fd)
{
    (void)hd;
    client_t *c = find_client(fd);
    if (c) {
        c->fd = -1;
        ESP_LOGI(TAG, "controller page disconnected");
        merge_inputs();
    }
    close(fd);
}

/* ------------------------------------------------------------------------ */
/* HTTP                                                                     */

/* True when the request arrived on our own network (not the home network). */
static bool via_ap(httpd_req_t *req)
{
    struct sockaddr_storage addr;
    socklen_t len = sizeof(addr);
    if (getsockname(httpd_req_to_sockfd(req), (struct sockaddr *)&addr, &len) != 0 ||
        addr.ss_family != AF_INET) {
        return false;
    }
    return ((struct sockaddr_in *)&addr)->sin_addr.s_addr == s_ap_ip_addr;
}

static esp_err_t redirect_to_page(httpd_req_t *req)
{
    char url[32];
    snprintf(url, sizeof(url), "http://%s/", s_ap_ip);
    httpd_resp_set_status(req, "302 Found");
    httpd_resp_set_hdr(req, "Location", url);
    httpd_resp_set_hdr(req, "Cache-Control", "no-store");
    return httpd_resp_send(req, "", 0);
}

static esp_err_t index_handler(httpd_req_t *req)
{
    /* Phones checking for internet ask for other hosts; send them to the
     * address the page should be bookmarked under. */
    char host[64] = "";
    httpd_req_get_hdr_value_str(req, "Host", host, sizeof(host));
    if (via_ap(req) && strcmp(host, s_ap_ip) != 0) {
        return redirect_to_page(req);
    }
    httpd_resp_set_type(req, "text/html; charset=utf-8");
    httpd_resp_set_hdr(req, "Cache-Control", "no-cache");
    return httpd_resp_send(req, index_html_start, index_html_end - index_html_start - 1);
}

/* POST /amiibo: raw NTAG215 dump (532..572 bytes, as dumped from the tag). */
static esp_err_t amiibo_handler(httpd_req_t *req)
{
    static uint8_t buf[AMIIBO_MAX];
    const char *error = NULL;
    size_t len = req->content_len;

    if (len < AMIIBO_MIN || len > AMIIBO_MAX) {
        error = "This isn't an amiibo dump: the file should be 540 bytes (532 to 572).";
    } else {
        size_t got = 0;
        while (got < len) {
            int r = httpd_req_recv(req, (char *)&buf[got], len - got);
            if (r == HTTPD_SOCK_ERR_TIMEOUT) {
                continue;
            }
            if (r <= 0) {
                return ESP_FAIL; /* connection lost */
            }
            got += (size_t)r;
        }
        ESP_LOG_BUFFER_HEX_LEVEL(TAG, buf, 20, ESP_LOG_INFO);
        if (controller_amiibo_check(buf, len) == AMIIBO_CHECK_DECRYPTED) {
            error = "This is a decrypted amiibo dump. Use the raw (encrypted) dump as read "
                    "from the figure.";
        }
    }

    httpd_resp_set_type(req, "application/json");
    if (error) {
        char out[240];
        size_t n = (size_t)snprintf(out, sizeof(out), "{\"ok\":false,\"msg\":");
        n = json_str(out, n, sizeof(out) - 2, error);
        out[n++] = '}';
        httpd_resp_set_status(req, "400 Bad Request");
        return httpd_resp_send(req, out, n);
    }
    controller_amiibo_load(buf, len); /* copied; also saved to flash */
    ESP_LOGI(TAG, "amiibo uploaded from the page (%u bytes)", (unsigned)len);
    httpd_queue_work(s_server, status_work, NULL);
    return httpd_resp_sendstr(req, "{\"ok\":true}");
}

static esp_err_t not_found(httpd_req_t *req, httpd_err_code_t err)
{
    (void)err;
    if (via_ap(req)) {
        return redirect_to_page(req); /* captive portal checks land here */
    }
    httpd_resp_send_err(req, HTTPD_404_NOT_FOUND, "Not found");
    return ESP_FAIL;
}

static void start_http(void)
{
    for (int i = 0; i < MAX_CLIENTS; i++) {
        s_clients[i].fd = -1;
    }
    httpd_config_t cfg = HTTPD_DEFAULT_CONFIG();
    cfg.stack_size = 8192; /* console commands run on this task */
    cfg.lru_purge_enable = true;
    cfg.close_fn = on_close;
    if (httpd_start(&s_server, &cfg) != ESP_OK) {
        ESP_LOGE(TAG, "HTTP server failed to start");
        s_server = NULL;
        return;
    }
    static const httpd_uri_t index_uri = {.uri = "/", .method = HTTP_GET, .handler = index_handler};
    static const httpd_uri_t ws_uri = {
        .uri = "/ws", .method = HTTP_GET, .handler = ws_handler, .is_websocket = true};
    httpd_register_uri_handler(s_server, &index_uri);
    static const httpd_uri_t amiibo_uri = {
        .uri = "/amiibo", .method = HTTP_POST, .handler = amiibo_handler};
    httpd_register_uri_handler(s_server, &ws_uri);
    httpd_register_uri_handler(s_server, &amiibo_uri);
    httpd_register_err_handler(s_server, HTTPD_404_NOT_FOUND, not_found);

    esp_timer_handle_t t;
    esp_timer_create_args_t a = {.callback = status_timer_cb, .name = "web_status"};
    esp_timer_create(&a, &t);
    esp_timer_start_periodic(t, STATUS_PERIOD_US);
}

/* ------------------------------------------------------------------------ */
/* Captive DNS: answer every A query on our network with our own address.   */

static void dns_task(void *arg)
{
    (void)arg;
    int sock = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    struct sockaddr_in addr = {
        .sin_family = AF_INET,
        .sin_port = htons(53),
        .sin_addr.s_addr = s_ap_ip_addr,
    };
    if (sock < 0 || bind(sock, (struct sockaddr *)&addr, sizeof(addr)) != 0) {
        ESP_LOGE(TAG, "DNS server failed to start");
        if (sock >= 0) {
            close(sock);
        }
        vTaskDelete(NULL);
        return;
    }

    uint8_t pkt[512];
    for (;;) {
        struct sockaddr_in from;
        socklen_t from_len = sizeof(from);
        int n = recvfrom(sock, pkt, sizeof(pkt) - 16, 0, (struct sockaddr *)&from, &from_len);
        if (n < 12) {
            continue;
        }
        uint16_t qdcount = (uint16_t)(pkt[4] << 8 | pkt[5]);
        if ((pkt[2] & 0x80) || qdcount != 1) {
            continue; /* not a simple query */
        }
        /* Walk the question name. */
        int p = 12;
        while (p < n && pkt[p] != 0) {
            p += pkt[p] + 1;
        }
        if (p + 5 > n) {
            continue;
        }
        uint16_t qtype = (uint16_t)(pkt[p + 1] << 8 | pkt[p + 2]);
        uint16_t qclass = (uint16_t)(pkt[p + 3] << 8 | pkt[p + 4]);
        int end = p + 5;
        bool answer = qtype == 1 && qclass == 1;

        pkt[2] = 0x84 | (pkt[2] & 0x01); /* response, authoritative, keep RD */
        pkt[3] = 0x80;                   /* recursion available, no error */
        pkt[6] = 0;
        pkt[7] = answer ? 1 : 0; /* ANCOUNT */
        memset(&pkt[8], 0, 4);   /* NSCOUNT, ARCOUNT */
        if (answer) {
            const uint8_t rr[] = {0xC0, 0x0C, 0, 1, 0, 1, 0, 0, 0, 30, 0, 4};
            memcpy(&pkt[end], rr, sizeof(rr));
            memcpy(&pkt[end + sizeof(rr)], &s_ap_ip_addr, 4);
            end += sizeof(rr) + 4;
        }
        sendto(sock, pkt, end, 0, (struct sockaddr *)&from, from_len);
    }
}

/* ------------------------------------------------------------------------ */
/* Wi-Fi                                                                    */

static void reconnect_cb(void *arg)
{
    (void)arg;
    esp_wifi_connect();
}

static void wifi_event(void *arg, esp_event_base_t base, int32_t id, void *data)
{
    (void)arg;
    if (base == WIFI_EVENT && id == WIFI_EVENT_STA_START) {
        esp_wifi_connect();
    } else if (base == WIFI_EVENT && id == WIFI_EVENT_STA_DISCONNECTED) {
        wifi_event_sta_disconnected_t *e = data;
        if (!s_running) {
            s_home_connected = false; /* Wi-Fi turned off: don't retry */
            return;
        }
        if (s_home_connected) {
            ESP_LOGW(TAG, "lost home network \"%s\" (reason %d)", s_home_ssid, e->reason);
        } else {
            ESP_LOGW(TAG, "could not join \"%s\" (reason %d), retrying in %lu s", s_home_ssid,
                     e->reason, (unsigned long)(s_reconnect_ms / 1000));
        }
        s_home_connected = false;
        if (!s_ap_on) {
            esp_wifi_set_mode(WIFI_MODE_APSTA); /* page reachable again at our own address */
            s_ap_on = true;
            ESP_LOGI(TAG, "own network \"%s\" back on", s_ap_ssid);
        }
        /* Back off: every scan takes radio time away from Bluetooth. */
        esp_timer_start_once(s_reconnect_timer, (uint64_t)s_reconnect_ms * 1000);
        s_reconnect_ms = s_reconnect_ms * 2 > RECONNECT_MAX_MS ? RECONNECT_MAX_MS
                                                                : s_reconnect_ms * 2;
    } else if (base == IP_EVENT && id == IP_EVENT_STA_GOT_IP) {
        ip_event_got_ip_t *e = data;
        snprintf(s_home_ip, sizeof(s_home_ip), IPSTR, IP2STR(&e->ip_info.ip));
        s_home_connected = true;
        s_reconnect_ms = RECONNECT_MIN_MS;
        ESP_LOGI(TAG, "joined \"%s\": controller page at http://%s/ or http://%s.local/",
                 s_home_ssid, s_home_ip, CONFIG_JC_WEB_HOSTNAME);
#if CONFIG_JC_WIFI_AP_OFF_ON_HOME
        if (s_ap_on && esp_wifi_set_mode(WIFI_MODE_STA) == ESP_OK) {
            s_ap_on = false; /* leave the radio to Bluetooth */
            ESP_LOGI(TAG, "own network off while on the home network");
        }
#endif
    } else if (base == WIFI_EVENT && id == WIFI_EVENT_AP_STACONNECTED) {
        ESP_LOGI(TAG, "phone joined %s", s_ap_ssid);
    }
}

static bool load_string(const char *key, char *buf, size_t size)
{
    size_t n = storage_get_blob(key, buf, size - 1);
    buf[n] = '\0';
    return n > 0 && buf[0] != '\0';
}

/* Sets up and starts Wi-Fi. Errors are returned, not fatal: Wi-Fi can be
 * turned on at runtime and a failure must not reboot the board. */
#define TRY(x)                                                                 \
    do {                                                                       \
        esp_err_t err_ = (x);                                                  \
        if (err_ != ESP_OK) {                                                  \
            ESP_LOGE(TAG, "%s failed: %s", #x, esp_err_to_name(err_));         \
            return false;                                                      \
        }                                                                      \
    } while (0)

static bool start_wifi(void)
{
    char home_pass[65] = "";
    bool home = load_string(KEY_HOME_SSID, s_home_ssid, sizeof(s_home_ssid));
    if (home) {
        load_string(KEY_HOME_PASS, home_pass, sizeof(home_pass));
    }

    TRY(esp_netif_init());
    esp_err_t err = esp_event_loop_create_default();
    if (err != ESP_OK && err != ESP_ERR_INVALID_STATE) {
        TRY(err);
    }
    s_ap_netif = esp_netif_create_default_wifi_ap();
    if (home) {
        s_sta_netif = esp_netif_create_default_wifi_sta();
    }
    if (!s_ap_netif || (home && !s_sta_netif)) {
        ESP_LOGE(TAG, "network interface setup failed");
        return false;
    }

    wifi_init_config_t init = WIFI_INIT_CONFIG_DEFAULT();
    TRY(esp_wifi_init(&init));
    esp_wifi_set_storage(WIFI_STORAGE_RAM);

    esp_event_handler_register(WIFI_EVENT, ESP_EVENT_ANY_ID, wifi_event, NULL);
    esp_event_handler_register(IP_EVENT, IP_EVENT_STA_GOT_IP, wifi_event, NULL);
    esp_timer_create_args_t ta = {.callback = reconnect_cb, .name = "wifi_retry"};
    esp_timer_create(&ta, &s_reconnect_timer);

    /* Our own network. */
    uint8_t mac[6];
    esp_read_mac(mac, ESP_MAC_WIFI_SOFTAP);
#if CONFIG_JC_WIFI_AP_SUFFIX
    snprintf(s_ap_ssid, sizeof(s_ap_ssid), "%.26s-%02X%02X", CONFIG_JC_WIFI_AP_SSID, mac[4], mac[5]);
#else
    snprintf(s_ap_ssid, sizeof(s_ap_ssid), "%s", CONFIG_JC_WIFI_AP_SSID);
#endif
    wifi_config_t ap = {
        .ap = {
            .channel = CONFIG_JC_WIFI_AP_CHANNEL,
            .max_connection = MAX_CLIENTS,
            .authmode = WIFI_AUTH_WPA2_PSK,
            .pmf_cfg = {.required = false},
        },
    };
    strlcpy((char *)ap.ap.ssid, s_ap_ssid, sizeof(ap.ap.ssid));
    ap.ap.ssid_len = (uint8_t)strlen(s_ap_ssid);
    strlcpy((char *)ap.ap.password, CONFIG_JC_WIFI_AP_PASSWORD, sizeof(ap.ap.password));
    if (strlen(CONFIG_JC_WIFI_AP_PASSWORD) < 8) {
        ESP_LOGW(TAG, "Wi-Fi password shorter than 8 characters: network is open");
        ap.ap.authmode = WIFI_AUTH_OPEN;
        ap.ap.password[0] = '\0';
    }

    TRY(esp_wifi_set_mode(home ? WIFI_MODE_APSTA : WIFI_MODE_AP));
    TRY(esp_wifi_set_config(WIFI_IF_AP, &ap));
    if (home) {
        wifi_config_t sta = {
            .sta = {
                .threshold.authmode = WIFI_AUTH_OPEN,
                .listen_interval = 1,
            },
        };
        strlcpy((char *)sta.sta.ssid, s_home_ssid, sizeof(sta.sta.ssid));
        strlcpy((char *)sta.sta.password, home_pass, sizeof(sta.sta.password));
        TRY(esp_wifi_set_config(WIFI_IF_STA, &sta));
    }

    /* Make phones on our network use our DNS (for the captive portal) and
     * tell newer phones where the "sign in" page is (DHCP option 114). */
    esp_netif_ip_info_t ip;
    esp_netif_get_ip_info(s_ap_netif, &ip);
    s_ap_ip_addr = ip.ip.addr;
    snprintf(s_ap_ip, sizeof(s_ap_ip), IPSTR, IP2STR(&ip.ip));
    static char portal_uri[32];
    snprintf(portal_uri, sizeof(portal_uri), "http://%s/", s_ap_ip);
    esp_netif_dns_info_t dns = {0};
    dns.ip.type = ESP_IPADDR_TYPE_V4;
    dns.ip.u_addr.ip4.addr = ip.ip.addr;
    uint8_t offer_dns = 0x02; /* OFFER_DNS */
    esp_netif_dhcps_stop(s_ap_netif);
    esp_netif_set_dns_info(s_ap_netif, ESP_NETIF_DNS_MAIN, &dns);
    esp_netif_dhcps_option(s_ap_netif, ESP_NETIF_OP_SET, ESP_NETIF_DOMAIN_NAME_SERVER, &offer_dns,
                           sizeof(offer_dns));
    esp_netif_dhcps_option(s_ap_netif, ESP_NETIF_OP_SET, ESP_NETIF_CAPTIVEPORTAL_URI, portal_uri,
                           strlen(portal_uri));
    esp_netif_dhcps_start(s_ap_netif);

    s_running = true; /* before the start events arrive */
    err = esp_wifi_start();
    if (err != ESP_OK) {
        s_running = false;
        TRY(err);
    }
    return true;
}

static void start_mdns(void)
{
    if (mdns_init() != ESP_OK) {
        ESP_LOGW(TAG, "mDNS failed to start");
        return;
    }
    mdns_hostname_set(CONFIG_JC_WEB_HOSTNAME);
    mdns_instance_name_set("JoyConESP controller");
    mdns_service_add(NULL, "_http", "_tcp", 80, NULL, 0);
}

/* ------------------------------------------------------------------------ */

/* Brings Wi-Fi and the servers up: the first time everything, later just
 * the radio. */
static bool wifi_up(void)
{
    if (s_running) {
        return true;
    }
    if (s_inited) {
        s_running = true;
        esp_err_t err = esp_wifi_start();
        if (err != ESP_OK) {
            s_running = false;
            ESP_LOGE(TAG, "Wi-Fi start failed: %s", esp_err_to_name(err));
            return false;
        }
        ESP_LOGI(TAG, "Wi-Fi on: network \"%s\", controller page http://%s/", s_ap_ssid, s_ap_ip);
        return true;
    }
    if (!start_wifi()) {
        /* The driver may be half set up; stay off until the next boot
         * rather than trying again on top of it. */
        s_inited = true;
        return false;
    }
    s_inited = true;
    start_mdns();
    start_http();
    xTaskCreate(dns_task, "dns", 3072, NULL, 4, NULL);
    ESP_LOGI(TAG, "Wi-Fi on: network \"%s\", controller page http://%s/", s_ap_ssid, s_ap_ip);
    return true;
}

static void wifi_down(void)
{
    if (!s_running) {
        return;
    }
    s_running = false;
    if (s_reconnect_timer) {
        esp_timer_stop(s_reconnect_timer);
    }
    if (!s_ap_on && esp_wifi_set_mode(WIFI_MODE_APSTA) == ESP_OK) {
        s_ap_on = true; /* own network back for the next start */
    }
    esp_err_t err = esp_wifi_stop();
    s_home_connected = false;
    input_clear_remote(); /* pages can't send any more */
    ESP_LOGI(TAG, "Wi-Fi off%s", err == ESP_OK ? "" : " (stop failed)");
}

void web_start(void)
{
    if (!storage_get_flag(KEY_WIFI_ON, false)) {
        ESP_LOGI(TAG, "Wi-Fi off (turn it on with 'wifi on' or the companion app)");
        return;
    }
    if (wifi_up()) {
        web_print_status();
    }
}

bool web_set_enabled(bool on)
{
    storage_set_flag(KEY_WIFI_ON, on);
    if (!on) {
        wifi_down();
        return true;
    }
    return wifi_up();
}

bool web_is_on(void)
{
    return s_running;
}

void web_set_home_wifi(const char *ssid, const char *password)
{
    if (ssid && *ssid) {
        storage_set_blob(KEY_HOME_SSID, ssid, strlen(ssid) + 1);
        storage_set_blob(KEY_HOME_PASS, password ? password : "",
                         password ? strlen(password) + 1 : 1);
        storage_set_flag(KEY_WIFI_ON, true); /* joining a network implies Wi-Fi on */
        ESP_LOGI(TAG, "home network set to \"%s\", restarting", ssid);
    } else {
        storage_erase(KEY_HOME_SSID);
        storage_erase(KEY_HOME_PASS);
        ESP_LOGI(TAG, "home network forgotten, restarting");
    }
    restart_soon();
}

void web_print_status(void)
{
    if (!s_running) {
        printf("wifi:        off (turn it on with 'wifi on')\n");
        if (s_home_ssid[0] || load_string(KEY_HOME_SSID, s_home_ssid, sizeof(s_home_ssid))) {
            printf("home wifi:   \"%s\" (joined while Wi-Fi is on)\n", s_home_ssid);
        }
        return;
    }
    printf("wifi:        network \"%s\", password \"%s\"%s\n", s_ap_ssid,
           strlen(CONFIG_JC_WIFI_AP_PASSWORD) >= 8 ? CONFIG_JC_WIFI_AP_PASSWORD : "",
           s_ap_on ? "" : " (off while on the home network)");
    printf("             controller page: http://%s/\n", s_ap_ip);
    if (s_home_ssid[0]) {
        if (s_home_connected) {
            printf("home wifi:   \"%s\", page at http://%s/ or http://%s.local/\n", s_home_ssid,
                   s_home_ip, CONFIG_JC_WEB_HOSTNAME);
        } else {
            printf("home wifi:   \"%s\", not connected\n", s_home_ssid);
        }
    } else {
        printf("home wifi:   not set (wifi <ssid> <password>)\n");
    }
    int pages = 0;
    for (int i = 0; i < MAX_CLIENTS; i++) {
        pages += s_clients[i].fd >= 0;
    }
    printf("page input:  %d page(s) open, %lu frames, last %lld ms ago\n", pages,
           (unsigned long)s_input_frames,
           s_last_input_us ? (long long)((esp_timer_get_time() - s_last_input_us) / 1000) : -1LL);
}

#else /* !CONFIG_JC_WEB_ENABLED */

void web_start(void) {}
void web_set_rumble(float amplitude) { (void)amplitude; }
void web_set_home_wifi(const char *ssid, const char *password)
{
    (void)ssid;
    (void)password;
    printf("web controller disabled in menuconfig\n");
}
void web_print_status(void) {}
bool web_set_enabled(bool on)
{
    if (on) {
        printf("web controller disabled in menuconfig\n");
    }
    return !on;
}
bool web_is_on(void) { return false; }

#endif
