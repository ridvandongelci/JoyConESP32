/*
 * bt_hid.c - Bluetooth Classic HID device transport on ESP-IDF Bluedroid.
 *
 * Presents the ESP32 to the console the way a real controller does:
 *   - device name "Pro Controller" / "Joy-Con (L)" / "Joy-Con (R)"
 *   - class of device 0x002508 (limited discoverable, peripheral, gamepad)
 *   - SDP HID record "Wireless Gamepad" / "Gamepad" / "Nintendo" with the
 *     Nintendo HID report descriptor (same values JoyConDroid registers)
 *
 * After the first pairing the console's address is kept in NVS and the
 * device pages the console to reconnect, like a real controller.
 */
#include "bt_hid.h"

#include <stdlib.h>
#include <string.h>

#include "esp_bt.h"
#include "esp_bt_device.h"
#include "esp_bt_main.h"
#include "esp_gap_bt_api.h"
#include "esp_hidd_api.h"
#include "esp_log.h"
#include "esp_coexist.h"
#include "esp_mac.h"
#include "esp_timer.h"
#include "freertos/FreeRTOS.h"
#include "freertos/timers.h"
#include "sdkconfig.h"
#include "soc/soc_caps.h"

#include "storage.h"

#if !SOC_BT_CLASSIC_SUPPORTED
#error "The Switch needs Bluetooth Classic: build for the original ESP32 (idf.py set-target esp32)"
#endif
#if !CONFIG_BT_HID_DEVICE_ENABLED
#error "Enable CONFIG_BT_HID_DEVICE_ENABLED (see sdkconfig.defaults)"
#endif

static const char *TAG = "bt_hid";

/* Reports handed to Bluedroid that it has not confirmed yet. Above this,
 * periodic reports are dropped instead of piling up (e.g. in sniff mode). */
#define MAX_IN_FLIGHT 6
#define MAX_IN_FLIGHT_NFC 2
#define STALL_RESET_US (500 * 1000)
/* How long one reconnect page waits for the console to answer, in 0.625 ms
 * slots. The default (0x2000, 5.12 s) is about how long an awake Switch takes
 * to answer, so attempts often ran out just before it did. */
#define PAGE_TIMEOUT_SLOTS 0x8000 /* 20.48 s */
#define CONNECT_TIMEOUT_US (30 * 1000 * 1000)
/* Bluedroid reopens the HID channels by itself if a report is sent just after
 * the console closed them. When the console is going to sleep that wakes it
 * again, so a reopen this soon after a drop is closed straight away. */
#define AUTO_REOPEN_WINDOW_US (1500 * 1000)
/* When the console itself closes the link (it is going to sleep), wait this
 * long before paging it again: for a few seconds after going to sleep it
 * still answers, and a new connection wakes it back up. Once it is fully
 * asleep it does not answer at all, so paging is harmless. A button press
 * ends the wait early, like pressing a button on a real controller. */
#define SLEEP_HOLDOFF_US (30 * 1000 * 1000)
/* Reports failing back to back (~1 s at the 15 ms cadence) mean the HID
 * channels died without Bluedroid reporting a disconnect. */
#define FAIL_STREAK_LIMIT 60
#define RECOVER_TIMEOUT_US (2 * 1000 * 1000)
/* An awake Switch starts setting a controller up (subcommands) within about
 * a second of opening the HID channels. Sometimes, after pairing from Change
 * Grip/Order, it opens them and then sends nothing: the board looks connected
 * but the Switch never lists it. Dropping the link and connecting again
 * clears that, so a link this quiet is dropped, a few times at most. */
#define SILENT_LINK_US (6 * 1000 * 1000)
#define SILENT_LINK_RETRIES 3

static bt_hid_callbacks_t s_cb;
static uint8_t s_own_addr[6];

static volatile bt_hid_state_t s_state = BT_HID_STATE_STARTING;
static volatile bool s_registered;
static volatile bool s_connected;
static volatile bool s_connecting;
static volatile int64_t s_connecting_since;
static volatile int s_in_flight;
static portMUX_TYPE s_lock = portMUX_INITIALIZER_UNLOCKED;
static volatile int64_t s_last_confirm_us;
static bt_hid_stats_t s_stats;
static volatile uint32_t s_fail_streak;
static int64_t s_recover_since_us;
static int64_t s_link_down_us;
static volatile bool s_acl_up;
static volatile int64_t s_holdoff_until_us;
static volatile int64_t s_link_up_us;
static volatile bool s_heard_console; /* output report since the link came up */
static volatile uint8_t s_silent_drops;
static volatile bool s_link_off; /* bt_hid_set_link(false): stay disconnected */

static bool s_has_host;
static esp_bd_addr_t s_host;
/* s_host / s_has_host change on the Bluedroid task and in
 * bt_hid_start_pairing(); bt_hid_get_host() reads them from other tasks. */
static portMUX_TYPE s_host_lock = portMUX_INITIALIZER_UNLOCKED;
static TimerHandle_t s_reconnect_timer;

/* ------------------------------------------------------------------------ */
/* Bluedroid internals: there is no public API to request sniff parameters.
 * BTM_* must run on the Bluedroid (BTU) task, so requests go through an OSI
 * alarm, which Bluedroid itself uses to run work on that task. */
typedef struct {
    uint16_t max;
    uint16_t min;
    uint16_t attempt;
    uint16_t timeout;
    uint8_t mode; /* tBTM_PM_MODE */
} btm_pm_pwr_md_t;
extern uint8_t BTM_PmRegister(uint8_t mask, uint8_t *p_pm_id, void *p_cb);
extern uint8_t BTM_SetPowerMode(uint8_t pm_id, uint8_t *remote_bda, btm_pm_pwr_md_t *p_mode);
extern uint8_t HID_DevDisconnect(void);
extern uint8_t btm_remove_acl(uint8_t *bd_addr, uint8_t transport);
#define BT_TRANSPORT_BR_EDR 1
typedef struct alarm_t osi_alarm_t;
typedef struct osi_thread osi_thread_t;
typedef void (*osi_alarm_callback_t)(void *data);
extern osi_thread_t *btu_get_current_thread(void);
extern osi_alarm_t *osi_alarm_new(const char *name, osi_alarm_callback_t cb, void *data,
                                  osi_thread_t *post_task);
extern int osi_alarm_set(osi_alarm_t *alarm, uint64_t timeout_ms);
#define BTM_PM_REG_SET 1
#define BTM_PM_MD_SNIFF 2
/* Sniff every 6.25..11.25 ms with 4 receive slots per anchor: room for the
 * 362-byte NFC reports. With the console's own game settings (15 ms, fewer
 * slots) only ~9 of them get through per second and amiibo scans time out. */
#define FAST_SNIFF_MAX 18
#define FAST_SNIFF_MIN 10
#define FAST_SNIFF_ATTEMPT 4
#define FAST_SNIFF_TIMEOUT 1

static osi_alarm_t *s_pm_alarm;
static uint8_t s_pm_id = 0xFF;
static osi_alarm_t *s_abort_alarm;

/* Bluedroid task: tear down a connect attempt that never finished. A
 * sleeping console can keep the radio link up but leave the HID channel
 * request unanswered; Bluedroid then stays "connecting" and refuses every
 * later attempt as busy. Dropping the link makes it report the attempt as
 * failed, and the next attempt starts from scratch. */
static void abort_alarm_cb(void *arg)
{
    (void)arg;
    if (s_connected) {
        return;
    }
    uint8_t hid = HID_DevDisconnect();
    uint8_t acl = btm_remove_acl(s_host, BT_TRANSPORT_BR_EDR);
    ESP_LOGW(TAG, "dropped stuck connect attempt (hid %u, acl %u)", hid, acl);
}

static void post_abort(void)
{
    if (!s_abort_alarm) {
        s_abort_alarm = osi_alarm_new("jc_abort", abort_alarm_cb, NULL, btu_get_current_thread());
    }
    if (s_abort_alarm) {
        osi_alarm_set(s_abort_alarm, 1);
    }
}

static esp_hidd_app_param_t s_app_param;
static esp_hidd_qos_param_t s_qos;

static char *bda2str(const uint8_t *bda, char *buf, size_t len)
{
    snprintf(buf, len, "%02x:%02x:%02x:%02x:%02x:%02x", bda[0], bda[1], bda[2], bda[3], bda[4],
             bda[5]);
    return buf;
}

static void set_state(bt_hid_state_t state)
{
    if (s_state != state) {
        s_state = state;
        if (s_cb.state_changed) {
            s_cb.state_changed(state);
        }
    }
}

static void set_class_of_device(void)
{
    esp_bt_cod_t cod = {0};
    cod.major = ESP_BT_COD_MAJOR_DEV_PERIPHERAL;
    cod.minor = ESP_BT_COD_MINOR_PERIPHERAL_GAMEPAD;
    cod.service = ESP_BT_COD_SRVC_LMTD_DISCOVER;
    esp_bt_gap_set_cod(cod, ESP_BT_SET_COD_ALL);
}

static void enter_idle_mode(void)
{
    if (s_link_off) {
        /* Neither visible nor connectable: the console can't reopen the link. */
        esp_bt_gap_set_scan_mode(ESP_BT_NON_CONNECTABLE, ESP_BT_NON_DISCOVERABLE);
        set_state(BT_HID_STATE_OFF);
        return;
    }
    if (s_has_host) {
        /* Connectable for the console, but don't show up in its scan. */
        esp_bt_gap_set_scan_mode(ESP_BT_CONNECTABLE, ESP_BT_NON_DISCOVERABLE);
        set_state(BT_HID_STATE_RECONNECTING);
    } else {
        esp_bt_gap_set_scan_mode(ESP_BT_CONNECTABLE, ESP_BT_GENERAL_DISCOVERABLE);
        set_state(BT_HID_STATE_PAIRING);
        ESP_LOGI(TAG, "pairing mode: open Controllers > Change Grip/Order on the Switch");
    }
}

static void try_reconnect(void)
{
    if (!s_registered || s_connected || !s_has_host || s_link_off) {
        return;
    }
    if (esp_timer_get_time() < s_holdoff_until_us) {
        return;
    }
    if (s_connecting) {
        int64_t age = esp_timer_get_time() - s_connecting_since;
        if (age < CONNECT_TIMEOUT_US) {
            return;
        }
        ESP_LOGW(TAG, "connect attempt still pending after %lld s: dropping it", age / 1000000);
        post_abort();
        s_connecting_since = esp_timer_get_time(); /* re-check after another timeout */
        return;
    }
    char buf[18];
    ESP_LOGI(TAG, "reconnecting to %s", bda2str(s_host, buf, sizeof(buf)));
    s_connecting = true;
    s_connecting_since = esp_timer_get_time();
    if (esp_bt_hid_device_connect(s_host) != ESP_OK) {
        s_connecting = false;
    }
}

static void reconnect_timer_cb(TimerHandle_t t)
{
    (void)t;
    try_reconnect();
}

static void remove_all_bonds(void)
{
    int n = esp_bt_gap_get_bond_device_num();
    if (n <= 0) {
        return;
    }
    esp_bd_addr_t *list = calloc((size_t)n, sizeof(esp_bd_addr_t));
    if (!list) {
        return;
    }
    if (esp_bt_gap_get_bond_device_list(&n, list) == ESP_OK) {
        for (int i = 0; i < n; i++) {
            esp_bt_gap_remove_bond_device(list[i]);
        }
    }
    free(list);
}

/* ------------------------------------------------------------------------ */
/* Callbacks                                                                */

static void gap_cb(esp_bt_gap_cb_event_t event, esp_bt_gap_cb_param_t *param)
{
    char buf[18];
    switch (event) {
    case ESP_BT_GAP_AUTH_CMPL_EVT:
        if (param->auth_cmpl.stat == ESP_BT_STATUS_SUCCESS) {
            ESP_LOGI(TAG, "paired with %s (%s)", param->auth_cmpl.device_name,
                     bda2str(param->auth_cmpl.bda, buf, sizeof(buf)));
        } else {
            ESP_LOGE(TAG, "authentication failed, status %d", param->auth_cmpl.stat);
        }
        break;
    case ESP_BT_GAP_CFM_REQ_EVT:
        esp_bt_gap_ssp_confirm_reply(param->cfm_req.bda, true);
        break;
    case ESP_BT_GAP_PIN_REQ_EVT: {
        esp_bt_pin_code_t pin = {0};
        esp_bt_gap_pin_reply(param->pin_req.bda, true, param->pin_req.min_16_digit ? 16 : 4, pin);
        break;
    }
    case ESP_BT_GAP_ACL_CONN_CMPL_STAT_EVT:
        /* Status 0: the console answered the page. Anything else (e.g. page
         * timeout) means it did not respond at all. */
        ESP_LOGI(TAG, "ACL connect: status 0x%x", param->acl_conn_cmpl_stat.stat);
        if (param->acl_conn_cmpl_stat.stat == ESP_BT_STATUS_SUCCESS) {
            s_acl_up = true;
        }
        break;
    case ESP_BT_GAP_ACL_DISCONN_CMPL_STAT_EVT:
        ESP_LOGI(TAG, "ACL disconnect: reason 0x%x", param->acl_disconn_cmpl_stat.reason);
        s_acl_up = false;
        break;
    case ESP_BT_GAP_MODE_CHG_EVT:
        ESP_LOGI(TAG, "link %s, interval %u slots (%lu us)",
                 param->mode_chg.mode == ESP_BT_PM_MD_SNIFF ? "sniff"
                 : param->mode_chg.mode == 0                ? "active"
                                                            : "other",
                 param->mode_chg.interval, (unsigned long)param->mode_chg.interval * 625);
        break;
    default:
        break;
    }
}

static void on_link_up(const uint8_t *bda)
{
    char buf[18];
    ESP_LOGI(TAG, "connected to %s", bda2str(bda, buf, sizeof(buf)));
    s_connected = true;
    s_connecting = false;
    s_in_flight = 0;
    s_fail_streak = 0;
    s_recover_since_us = 0;
    s_heard_console = false;
    s_link_up_us = esp_timer_get_time();
    /* Ask the Wi-Fi/Bluetooth radio scheduler for steady Bluetooth airtime
     * (the same hint audio streaming uses): reports go out every 15 ms. */
    esp_coex_status_bit_set(ESP_COEX_ST_TYPE_BT, ESP_COEX_BT_ST_A2DP_STREAMING);
    if (!s_has_host || memcmp(s_host, bda, sizeof(esp_bd_addr_t)) != 0) {
        portENTER_CRITICAL(&s_host_lock);
        memcpy(s_host, bda, sizeof(esp_bd_addr_t));
        s_has_host = true;
        portEXIT_CRITICAL(&s_host_lock);
        storage_set_host(s_host);
    }
    esp_bt_gap_set_scan_mode(ESP_BT_NON_CONNECTABLE, ESP_BT_NON_DISCOVERABLE);
    set_state(BT_HID_STATE_CONNECTED);
    if (s_cb.connected) {
        s_cb.connected();
    }
}

static void on_link_down(void)
{
    bool was_connected = s_connected;
    bool we_dropped_it = s_recover_since_us != 0; /* dead-link watchdog */
    s_connected = false;
    s_connecting = false;
    s_in_flight = 0;
    s_fail_streak = 0;
    s_recover_since_us = 0;
    esp_coex_status_bit_clear(ESP_COEX_ST_TYPE_BT, ESP_COEX_BT_ST_A2DP_STREAMING);
    if (was_connected) {
        int64_t now = esp_timer_get_time();
        /* Only a known console dropping the link can be it going to sleep.
         * After our own drop, or while pairing, a quick new connection from
         * the console is wanted, so the auto-reopen guard stays off. */
        s_link_down_us = (we_dropped_it || !s_has_host || s_link_off) ? 0 : now;
        if (s_link_off) {
            ESP_LOGI(TAG, "disconnected on request");
        } else if (s_acl_up && !we_dropped_it) {
            /* radio link still up: the console closed the HID channels on
             * purpose, which is what it does when it goes to sleep */
            s_holdoff_until_us = now + SLEEP_HOLDOFF_US;
            ESP_LOGI(TAG, "disconnected by the console: reconnecting in %d s or on a button press",
                     (int)(SLEEP_HOLDOFF_US / 1000000));
        } else {
            ESP_LOGI(TAG, "disconnected");
        }
        if (s_cb.disconnected) {
            s_cb.disconnected();
        }
    }
    enter_idle_mode();
}

static void hidd_cb(esp_hidd_cb_event_t event, esp_hidd_cb_param_t *param)
{
    switch (event) {
    case ESP_HIDD_INIT_EVT:
        if (param->init.status == ESP_HIDD_SUCCESS) {
            esp_bt_hid_device_register_app(&s_app_param, &s_qos, &s_qos);
        } else {
            ESP_LOGE(TAG, "HID device init failed: %d", param->init.status);
        }
        break;

    case ESP_HIDD_REGISTER_APP_EVT:
        if (param->register_app.status != ESP_HIDD_SUCCESS) {
            ESP_LOGE(TAG, "HID app registration failed: %d", param->register_app.status);
            break;
        }
        s_registered = true;
        set_class_of_device();
        if (!s_has_host && param->register_app.in_use) {
            portENTER_CRITICAL(&s_host_lock);
            memcpy(s_host, param->register_app.bd_addr, sizeof(esp_bd_addr_t));
            s_has_host = true;
            portEXIT_CRITICAL(&s_host_lock);
        }
        enter_idle_mode();
        try_reconnect();
        break;

    case ESP_HIDD_OPEN_EVT:
        if (param->open.status == ESP_HIDD_BUSY) {
            /* Bluedroid is still busy with an earlier attempt: keep waiting
             * for it, so the timeout above can clear it if it hangs. */
            ESP_LOGW(TAG, "open refused: an earlier attempt is still pending");
        } else if (param->open.status != ESP_HIDD_SUCCESS) {
            ESP_LOGW(TAG, "open failed: %d", param->open.status);
            s_connecting = false;
        } else if (param->open.conn_status == ESP_HIDD_CONN_STATE_CONNECTING) {
            s_connecting = true;
            s_connecting_since = esp_timer_get_time();
        } else if (param->open.conn_status == ESP_HIDD_CONN_STATE_CONNECTED) {
            if (s_link_off) {
                ESP_LOGI(TAG, "link is off on request: closing the new connection");
                s_connecting = false;
                esp_bt_hid_device_disconnect();
                break;
            }
            if (!s_connecting && s_link_down_us &&
                esp_timer_get_time() - s_link_down_us < AUTO_REOPEN_WINDOW_US) {
                ESP_LOGI(TAG, "console closed the link (sleep?): not reopening it");
                esp_bt_hid_device_disconnect();
                break;
            }
            on_link_up(param->open.bd_addr);
        }
        break;

    case ESP_HIDD_CLOSE_EVT:
        if (param->close.conn_status == ESP_HIDD_CONN_STATE_DISCONNECTED) {
            on_link_down();
        }
        break;

    case ESP_HIDD_VC_UNPLUG_EVT:
        ESP_LOGI(TAG, "virtual cable unplugged");
        if (param->vc_unplug.conn_status == ESP_HIDD_CONN_STATE_DISCONNECTED) {
            on_link_down();
        }
        break;

    case ESP_HIDD_SEND_REPORT_EVT:
        portENTER_CRITICAL(&s_lock);
        if (s_in_flight > 0) {
            s_in_flight--;
        }
        s_last_confirm_us = esp_timer_get_time();
        if (param->send_report.status == ESP_HIDD_SUCCESS) {
            s_stats.confirmed++;
            s_fail_streak = 0;
        } else {
            s_stats.failed++;
            s_fail_streak++;
        }
        portEXIT_CRITICAL(&s_lock);
        if (s_cb.report_result) {
            s_cb.report_result(param->send_report.report_id,
                               param->send_report.status == ESP_HIDD_SUCCESS);
        }
        if (param->send_report.status != ESP_HIDD_SUCCESS && s_stats.failed % 100 == 1) {
            ESP_LOGW(TAG, "report 0x%02x not sent (status %d, reason %d), %lu failed so far",
                     param->send_report.report_id, param->send_report.status,
                     param->send_report.reason, (unsigned long)s_stats.failed);
        }
        break;

    case ESP_HIDD_INTR_DATA_EVT:
        s_stats.outputs++;
        s_heard_console = true;
        s_silent_drops = 0;
        if (s_cb.output) {
            s_cb.output(param->intr_data.report_id, param->intr_data.data, param->intr_data.len);
        }
        break;

    case ESP_HIDD_SET_REPORT_EVT:
        /* Not used by the Switch; treat output reports like interrupt data. */
        esp_bt_hid_device_report_error(ESP_HID_PAR_HANDSHAKE_RSP_SUCCESS);
        s_heard_console = true;
        s_silent_drops = 0;
        if (param->set_report.report_type == ESP_HIDD_REPORT_TYPE_OUTPUT && s_cb.output) {
            s_cb.output(param->set_report.report_id, param->set_report.data, param->set_report.len);
        }
        break;

    case ESP_HIDD_GET_REPORT_EVT:
        ESP_LOGW(TAG, "GET_REPORT 0x%02x not supported", param->get_report.report_id);
        esp_bt_hid_device_report_error(ESP_HID_PAR_HANDSHAKE_RSP_ERR_UNSUPPORTED_REQ);
        break;

    case ESP_HIDD_SET_PROTOCOL_EVT:
        ESP_LOGI(TAG, "SET_PROTOCOL %d", param->set_protocol.protocol_mode);
        break;

    default:
        break;
    }
}

/* ------------------------------------------------------------------------ */
/* Public API                                                               */

static void set_mac_for_type(jc_type_t type)
{
#if CONFIG_JC_UNIQUE_MAC_PER_TYPE
    /* The Switch remembers the controller type per address: give each
     * emulated type its own address so switching types doesn't confuse it. */
    uint8_t base[6];
    if (esp_efuse_mac_get_default(base) == ESP_OK) {
        base[4] ^= (uint8_t)type;
        if (esp_base_mac_addr_set(base) != ESP_OK) {
            ESP_LOGW(TAG, "could not set base MAC");
        }
    }
#else
    (void)type;
#endif
}

void bt_hid_init(jc_type_t type, const bt_hid_callbacks_t *cb)
{
    s_cb = *cb;
    s_has_host = storage_get_host(s_host);

    set_mac_for_type(type);
    ESP_ERROR_CHECK(esp_read_mac(s_own_addr, ESP_MAC_BT));

    ESP_ERROR_CHECK(esp_bt_controller_mem_release(ESP_BT_MODE_BLE));
    esp_bt_controller_config_t bt_cfg = BT_CONTROLLER_INIT_CONFIG_DEFAULT();
    ESP_ERROR_CHECK(esp_bt_controller_init(&bt_cfg));
    ESP_ERROR_CHECK(esp_bt_controller_enable(ESP_BT_MODE_CLASSIC_BT));

    esp_bluedroid_config_t bd_cfg = BT_BLUEDROID_INIT_CONFIG_DEFAULT();
    bd_cfg.ssp_en = true;
    ESP_ERROR_CHECK(esp_bluedroid_init_with_cfg(&bd_cfg));
    ESP_ERROR_CHECK(esp_bluedroid_enable());

    ESP_ERROR_CHECK(esp_bt_gap_register_callback(gap_cb));
    if (esp_bt_gap_set_page_timeout(PAGE_TIMEOUT_SLOTS) != ESP_OK) {
        ESP_LOGW(TAG, "could not set the page timeout");
    }
    esp_bt_gap_set_device_name(jc_type_name(type));
    set_class_of_device();

    esp_bt_io_cap_t iocap = ESP_BT_IO_CAP_NONE;
    esp_bt_gap_set_security_param(ESP_BT_SP_IOCAP_MODE, &iocap, sizeof(iocap));
    esp_bt_pin_code_t pin = {0};
    esp_bt_gap_set_pin(ESP_BT_PIN_TYPE_VARIABLE, 0, pin);

    size_t desc_len = 0;
    const uint8_t *desc = jc_hid_descriptor(&desc_len);
    s_app_param.name = "Wireless Gamepad";
    s_app_param.description = "Gamepad";
    s_app_param.provider = "Nintendo";
    s_app_param.subclass = ESP_HID_CLASS_GPD;
    s_app_param.desc_list = (uint8_t *)desc;
    s_app_param.desc_list_len = (int)desc_len;
    memset(&s_qos, 0, sizeof(s_qos));

    s_reconnect_timer = xTimerCreate("bt_reconn", pdMS_TO_TICKS(CONFIG_JC_RECONNECT_INTERVAL_MS),
                                     pdTRUE, NULL, reconnect_timer_cb);
    xTimerStart(s_reconnect_timer, 0);

    ESP_ERROR_CHECK(esp_bt_hid_device_register_callback(hidd_cb));
    ESP_ERROR_CHECK(esp_bt_hid_device_init());

    char buf[18];
    ESP_LOGI(TAG, "\"%s\" at %s", jc_type_name(type), bda2str(s_own_addr, buf, sizeof(buf)));
}

void bt_hid_get_address(uint8_t mac[6])
{
    memcpy(mac, s_own_addr, 6);
}

bool bt_hid_send(uint8_t report_id, const uint8_t *data, uint16_t len)
{
    if (!s_connected) {
        return false;
    }
    if (!s_heard_console && s_recover_since_us == 0 &&
        esp_timer_get_time() - s_link_up_us > SILENT_LINK_US) {
        if (s_silent_drops < SILENT_LINK_RETRIES) {
            s_silent_drops++;
            ESP_LOGW(TAG, "the console connected but has said nothing for %d s: reconnecting (try %d of %d)",
                     (int)(SILENT_LINK_US / 1000000), (int)s_silent_drops, SILENT_LINK_RETRIES);
            s_recover_since_us = esp_timer_get_time();
            esp_bt_hid_device_disconnect();
            return false;
        }
        if (s_silent_drops == SILENT_LINK_RETRIES) {
            s_silent_drops++; /* log once */
            ESP_LOGW(TAG, "the console still says nothing: staying connected; "
                          "open Change Grip/Order on the Switch or pair again");
        }
    }
    if (s_recover_since_us != 0 && s_fail_streak < FAIL_STREAK_LIMIT) {
        /* waiting for the disconnect asked for above */
        if (esp_timer_get_time() - s_recover_since_us > RECOVER_TIMEOUT_US) {
            ESP_LOGW(TAG, "no disconnect confirmation, dropping the link");
            on_link_down();
        }
        return false;
    }
    if (s_fail_streak >= FAIL_STREAK_LIMIT) {
        int64_t t = esp_timer_get_time();
        if (s_recover_since_us == 0) {
            ESP_LOGW(TAG, "%lu reports failed in a row: link is dead, reconnecting",
                     (unsigned long)s_fail_streak);
            s_recover_since_us = t;
            esp_bt_hid_device_disconnect();
        } else if (t - s_recover_since_us > RECOVER_TIMEOUT_US) {
            ESP_LOGW(TAG, "no disconnect confirmation, dropping the link");
            on_link_down(); /* resets the streak, the reconnect timer takes over */
        }
        return false;
    }
    /* Count before handing over: the confirmation can arrive before
     * esp_bt_hid_device_send_report() returns. */
    int64_t now = esp_timer_get_time();
    portENTER_CRITICAL(&s_lock);
    if (s_in_flight > 0 && now - s_last_confirm_us > STALL_RESET_US) {
        s_in_flight = 0; /* a confirmation got lost; don't throttle forever */
    }
    if (s_in_flight == 0) {
        s_last_confirm_us = now;
    }
    /* 0x31 reports are 362 bytes; in the Switch's 15 ms sniff interval only a
     * couple fit, and queueing more just makes L2CAP fail them. */
    bool congested = s_in_flight >= (report_id == JC_IN_NFC_IR ? MAX_IN_FLIGHT_NFC : MAX_IN_FLIGHT);
    if (!congested || report_id == JC_IN_SUBCMD_REPLY) {
        s_in_flight++;
        s_stats.sent++;
    } else {
        s_stats.congested++;
    }
    portEXIT_CRITICAL(&s_lock);
    if (congested && report_id != JC_IN_SUBCMD_REPLY) {
        return false;
    }
    if (esp_bt_hid_device_send_report(ESP_HIDD_REPORT_TYPE_INTRDATA, report_id, len,
                                      (uint8_t *)data) != ESP_OK) {
        portENTER_CRITICAL(&s_lock);
        if (s_in_flight > 0) {
            s_in_flight--;
        }
        s_stats.failed++;
        s_fail_streak++;
        portEXIT_CRITICAL(&s_lock);
        return false;
    }
    return true;
}

static void pm_alarm_cb(void *arg) /* Bluedroid (BTU) task */
{
    (void)arg;
    if (!s_connected) {
        return;
    }
    if (s_pm_id == 0xFF && BTM_PmRegister(BTM_PM_REG_SET, &s_pm_id, NULL) != 0) {
        ESP_LOGW(TAG, "power manager registration failed");
        s_pm_id = 0xFF;
        return;
    }
    btm_pm_pwr_md_t md = {
        .max = FAST_SNIFF_MAX,
        .min = FAST_SNIFF_MIN,
        .attempt = FAST_SNIFF_ATTEMPT,
        .timeout = FAST_SNIFF_TIMEOUT,
        .mode = BTM_PM_MD_SNIFF,
    };
    uint8_t st = BTM_SetPowerMode(s_pm_id, s_host, &md);
    ESP_LOGI(TAG, "requested fast sniff (%u..%u slots, %u attempts): status %u", FAST_SNIFF_MIN,
             FAST_SNIFF_MAX, FAST_SNIFF_ATTEMPT, st);
}

static void wake_pending_cb(void *arg, uint32_t unused) /* timer task */
{
    (void)arg;
    (void)unused;
    try_reconnect();
}

void bt_hid_button_pressed(void)
{
    if (s_holdoff_until_us == 0 || s_connected) {
        return;
    }
    s_holdoff_until_us = 0;
    ESP_LOGI(TAG, "button pressed: reconnecting now");
    xTimerPendFunctionCall(wake_pending_cb, NULL, 0, 0);
}

void bt_hid_request_fast_link(uint32_t delay_ms)
{
    if (!s_pm_alarm) {
        s_pm_alarm = osi_alarm_new("jc_pm", pm_alarm_cb, NULL, btu_get_current_thread());
    }
    if (s_pm_alarm) {
        osi_alarm_set(s_pm_alarm, delay_ms ? delay_ms : 1);
    }
}

void bt_hid_get_stats(bt_hid_stats_t *out)
{
    portENTER_CRITICAL(&s_lock);
    *out = s_stats;
    portEXIT_CRITICAL(&s_lock);
}

void bt_hid_start_pairing(void)
{
    if (esp_bluedroid_get_status() != ESP_BLUEDROID_STATUS_ENABLED) {
        return;
    }
    ESP_LOGI(TAG, "forgetting paired console");
    portENTER_CRITICAL(&s_host_lock);
    s_has_host = false;
    memset(s_host, 0, sizeof(s_host));
    portEXIT_CRITICAL(&s_host_lock);
    storage_clear_host();
    s_silent_drops = 0;
    s_link_off = false; /* pairing asks for a connection */
    if (s_registered) {
        /* Drops the link (if any) and the plugged host in the HID layer, which
         * would otherwise reject connections from a different console. */
        esp_bt_hid_device_virtual_cable_unplug();
    }
    remove_all_bonds();
    if (!s_connected) {
        enter_idle_mode();
    }
}

bt_hid_state_t bt_hid_get_state(void)
{
    return s_state;
}

bool bt_hid_get_host(uint8_t addr[6])
{
    portENTER_CRITICAL(&s_host_lock);
    bool has = s_has_host;
    if (has) {
        memcpy(addr, s_host, 6);
    } else {
        memset(addr, 0, 6);
    }
    portEXIT_CRITICAL(&s_host_lock);
    return has;
}

void bt_hid_set_link(bool on)
{
    if (on == !s_link_off) {
        return;
    }
    s_link_off = !on;
    if (esp_bluedroid_get_status() != ESP_BLUEDROID_STATUS_ENABLED || !s_registered) {
        return; /* applied once the HID app is registered (enter_idle_mode) */
    }
    if (!on) {
        ESP_LOGI(TAG, "disconnecting on request: staying off until asked to connect");
        s_holdoff_until_us = 0;
        if (s_connected) {
            esp_bt_hid_device_disconnect(); /* on_link_down() then enters the off state */
        } else {
            if (s_connecting) {
                post_abort();
            }
            enter_idle_mode();
        }
    } else {
        ESP_LOGI(TAG, "connecting on request");
        s_holdoff_until_us = 0;
        s_link_down_us = 0;
        s_silent_drops = 0;
        enter_idle_mode();
        xTimerPendFunctionCall(wake_pending_cb, NULL, 0, 0);
    }
}

bool bt_hid_link_on(void)
{
    return !s_link_off;
}

bool bt_hid_reconnect_paused(void)
{
    int64_t until = s_holdoff_until_us;
    return !s_connected && until != 0 && esp_timer_get_time() < until;
}
