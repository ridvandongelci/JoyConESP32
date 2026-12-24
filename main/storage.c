/* storage.c - NVS persistence. */
#include "storage.h"

#include "esp_log.h"
#include "nvs.h"
#include "nvs_flash.h"

static const char *TAG = "storage";
static const char *NS = "joycon";
static const char *LICENCE_NS = "espcon_lic"; /* not touched by storage_erase_all() */
static const char *LICENCE_KEY = "licence";

void storage_init(void)
{
    esp_err_t err = nvs_flash_init();
    if (err == ESP_ERR_NVS_NO_FREE_PAGES || err == ESP_ERR_NVS_NEW_VERSION_FOUND) {
        ESP_ERROR_CHECK(nvs_flash_erase());
        err = nvs_flash_init();
    }
    ESP_ERROR_CHECK(err);
}

size_t storage_get_blob(const char *key, void *buf, size_t max)
{
    nvs_handle_t h;
    if (nvs_open(NS, NVS_READONLY, &h) != ESP_OK) {
        return 0;
    }
    size_t len = 0;
    if (nvs_get_blob(h, key, NULL, &len) != ESP_OK || len > max ||
        nvs_get_blob(h, key, buf, &len) != ESP_OK) {
        len = 0;
    }
    nvs_close(h);
    return len;
}

void storage_set_blob(const char *key, const void *buf, size_t len)
{
    nvs_handle_t h;
    esp_err_t err = nvs_open(NS, NVS_READWRITE, &h);
    if (err == ESP_OK) {
        err = nvs_set_blob(h, key, buf, len);
        if (err == ESP_OK) {
            err = nvs_commit(h);
        }
        nvs_close(h);
    }
    if (err != ESP_OK) {
        ESP_LOGE(TAG, "saving %s failed: %s", key, esp_err_to_name(err));
    }
}

void storage_erase(const char *key)
{
    nvs_handle_t h;
    if (nvs_open(NS, NVS_READWRITE, &h) == ESP_OK) {
        nvs_erase_key(h, key);
        nvs_commit(h);
        nvs_close(h);
    }
}

bool storage_get_host(uint8_t addr[6])
{
    return storage_get_blob("host", addr, 6) == 6;
}

void storage_set_host(const uint8_t addr[6])
{
    storage_set_blob("host", addr, 6);
}

void storage_clear_host(void)
{
    storage_erase("host");
}

jc_type_t storage_get_type(jc_type_t fallback)
{
    uint8_t t = 0;
    if (storage_get_blob("type", &t, 1) == 1 &&
        (t == JC_TYPE_LEFT_JOYCON || t == JC_TYPE_RIGHT_JOYCON || t == JC_TYPE_PRO)) {
        return (jc_type_t)t;
    }
    return fallback;
}

void storage_set_type(jc_type_t type)
{
    uint8_t t = (uint8_t)type;
    storage_set_blob("type", &t, 1);
}

bool storage_get_flag(const char *key, bool fallback)
{
    uint8_t v = 0;
    return storage_get_blob(key, &v, 1) == 1 ? v != 0 : fallback;
}

void storage_set_flag(const char *key, bool on)
{
    uint8_t v = on ? 1 : 0;
    storage_set_blob(key, &v, 1);
}

size_t storage_get_licence(void *buf, size_t max)
{
    nvs_handle_t h;
    if (nvs_open(LICENCE_NS, NVS_READONLY, &h) != ESP_OK) {
        return 0;
    }
    size_t len = 0;
    if (nvs_get_blob(h, LICENCE_KEY, NULL, &len) != ESP_OK || len > max ||
        nvs_get_blob(h, LICENCE_KEY, buf, &len) != ESP_OK) {
        len = 0;
    }
    nvs_close(h);
    return len;
}

bool storage_set_licence(const void *buf, size_t len)
{
    nvs_handle_t h;
    esp_err_t err = nvs_open(LICENCE_NS, NVS_READWRITE, &h);
    if (err == ESP_OK) {
        err = len == 0 ? nvs_erase_key(h, LICENCE_KEY) : nvs_set_blob(h, LICENCE_KEY, buf, len);
        if (err == ESP_ERR_NVS_NOT_FOUND) {
            err = ESP_OK; /* erasing a licence that isn't there */
        }
        if (err == ESP_OK) {
            err = nvs_commit(h);
        }
        nvs_close(h);
    }
    if (err != ESP_OK) {
        ESP_LOGE(TAG, "saving the licence failed: %s", esp_err_to_name(err));
    }
    return err == ESP_OK;
}

bool storage_erase_all(void)
{
    /* Every JoyConESP setting lives in this one namespace: paired console,
     * type, amiibo, Wi-Fi settings, colors, user SPI data. Bluetooth bonds
     * are Bluedroid's and are removed by bt_hid_start_pairing(). */
    nvs_handle_t h;
    esp_err_t err = nvs_open(NS, NVS_READWRITE, &h);
    if (err == ESP_OK) {
        err = nvs_erase_all(h);
        if (err == ESP_OK) {
            err = nvs_commit(h);
        }
        nvs_close(h);
    }
    if (err != ESP_OK) {
        ESP_LOGE(TAG, "erasing settings failed: %s", esp_err_to_name(err));
    }
    return err == ESP_OK;
}
