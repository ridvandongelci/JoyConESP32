/* jc_internal.h - shared between the joycon core source files. Not public. */
#pragma once

#include <string.h>

#include "joycon.h"

#if defined(ESP_PLATFORM)
#include "esp_log.h"
#define JC_TAG "joycon"
#define JC_LOGE(fmt, ...) ESP_LOGE(JC_TAG, fmt, ##__VA_ARGS__)
#define JC_LOGW(fmt, ...) ESP_LOGW(JC_TAG, fmt, ##__VA_ARGS__)
#define JC_LOGI(fmt, ...) ESP_LOGI(JC_TAG, fmt, ##__VA_ARGS__)
#define JC_LOGD(fmt, ...) ESP_LOGD(JC_TAG, fmt, ##__VA_ARGS__)
#else
#include <stdio.h>
#ifndef JC_HOST_LOG_LEVEL
#define JC_HOST_LOG_LEVEL 2 /* 0 errors .. 3 debug */
#endif
#define JC_HOST_LOG(lvl, c, fmt, ...)                                           \
    do {                                                                        \
        if ((lvl) <= JC_HOST_LOG_LEVEL) printf(c " joycon: " fmt "\n", ##__VA_ARGS__); \
    } while (0)
#define JC_LOGE(fmt, ...) JC_HOST_LOG(0, "E", fmt, ##__VA_ARGS__)
#define JC_LOGW(fmt, ...) JC_HOST_LOG(1, "W", fmt, ##__VA_ARGS__)
#define JC_LOGI(fmt, ...) JC_HOST_LOG(2, "I", fmt, ##__VA_ARGS__)
#define JC_LOGD(fmt, ...) JC_HOST_LOG(3, "D", fmt, ##__VA_ARGS__)
#endif

/* Wrap-safe "a is at or after b" for millisecond timestamps. */
static inline bool jc_time_reached(uint32_t now, uint32_t deadline)
{
    return (int32_t)(now - deadline) >= 0;
}

static inline uint16_t jc_le16(const uint8_t *p)
{
    return (uint16_t)(p[0] | (p[1] << 8));
}

static inline void jc_put_le16(uint8_t *p, uint16_t v)
{
    p[0] = (uint8_t)(v & 0xFF);
    p[1] = (uint8_t)(v >> 8);
}

static inline void jc_put_le32(uint8_t *p, uint32_t v)
{
    p[0] = (uint8_t)(v & 0xFF);
    p[1] = (uint8_t)((v >> 8) & 0xFF);
    p[2] = (uint8_t)((v >> 16) & 0xFF);
    p[3] = (uint8_t)((v >> 24) & 0xFF);
}

/* CRC-8, polynomial 0x07, init 0. Used by the NFC/IR MCU replies. */
uint8_t jc_crc8(const uint8_t *data, size_t len);

/* jc_data.c */
const uint8_t *jc_factory_spi(jc_type_t type);

/* jc_imu.c */
void jc_imu_load_calibration(jc_ctx_t *ctx);
void jc_imu_reset(jc_ctx_t *ctx);
/* Fills the 36 IMU bytes of a full report (3 samples). dt_ms = time since previous report. */
void jc_imu_fill(jc_ctx_t *ctx, uint8_t *out36, uint32_t dt_ms, uint32_t now_ms);

/* jc_nfc.c */
void jc_nfc_reset(jc_ctx_t *ctx);
void jc_nfc_handle_mcu_request(jc_ctx_t *ctx, const uint8_t *data, uint16_t len);
void jc_nfc_fill_report(jc_ctx_t *ctx, uint8_t *report, uint32_t now_ms);
void jc_nfc_fill_mcu_status(const jc_ctx_t *ctx, uint8_t *out);
uint8_t jc_mcu_state_byte(jc_mcu_state_t state);
