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
#define STALL_RESET_US (500 * 1000)
#define CONNECT_TIMEOUT_US (10 * 1000 * 1000)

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

static bool s_has_host;
static esp_bd_addr_t s_host;
static TimerHandle_t s_reconnect_timer;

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
    if (!s_registered || s_connected || !s_has_host) {
        return;
    }
    if (s_connecting && esp_timer_get_time() - s_connecting_since < CONNECT_TIMEOUT_US) {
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
    case ESP_BT_GAP_MODE_CHG_EVT:
        ESP_LOGD(TAG, "power mode %d, interval %u", param->mode_chg.mode, param->mode_chg.interval);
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
    if (!s_has_host || memcmp(s_host, bda, sizeof(esp_bd_addr_t)) != 0) {
        memcpy(s_host, bda, sizeof(esp_bd_addr_t));
        s_has_host = true;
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
    s_connected = false;
    s_connecting = false;
    s_in_flight = 0;
    if (was_connected) {
        ESP_LOGI(TAG, "disconnected");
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
            memcpy(s_host, param->register_app.bd_addr, sizeof(esp_bd_addr_t));
            s_has_host = true;
        }
        enter_idle_mode();
        try_reconnect();
        break;

    case ESP_HIDD_OPEN_EVT:
        if (param->open.status != ESP_HIDD_SUCCESS) {
            ESP_LOGW(TAG, "open failed: %d", param->open.status);
            s_connecting = false;
        } else if (param->open.conn_status == ESP_HIDD_CONN_STATE_CONNECTING) {
            s_connecting = true;
            s_connecting_since = esp_timer_get_time();
        } else if (param->open.conn_status == ESP_HIDD_CONN_STATE_CONNECTED) {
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
        portEXIT_CRITICAL(&s_lock);
        if (param->send_report.status != ESP_HIDD_SUCCESS) {
            ESP_LOGD(TAG, "report 0x%02x not sent, reason %d", param->send_report.report_id,
                     param->send_report.reason);
        }
        break;

    case ESP_HIDD_INTR_DATA_EVT:
        if (s_cb.output) {
            s_cb.output(param->intr_data.report_id, param->intr_data.data, param->intr_data.len);
        }
        break;

    case ESP_HIDD_SET_REPORT_EVT:
        /* Not used by the Switch; treat output reports like interrupt data. */
        esp_bt_hid_device_report_error(ESP_HID_PAR_HANDSHAKE_RSP_SUCCESS);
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
    bool congested = s_in_flight >= MAX_IN_FLIGHT;
    if (!congested || report_id == JC_IN_SUBCMD_REPLY) {
        s_in_flight++;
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
        portEXIT_CRITICAL(&s_lock);
        return false;
    }
    return true;
}

void bt_hid_start_pairing(void)
{
    if (esp_bluedroid_get_status() != ESP_BLUEDROID_STATUS_ENABLED) {
        return;
    }
    ESP_LOGI(TAG, "forgetting paired console");
    s_has_host = false;
    memset(s_host, 0, sizeof(s_host));
    storage_clear_host();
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
