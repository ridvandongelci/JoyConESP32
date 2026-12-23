/* storage.h - NVS persistence (paired console, controller type, SPI user data, amiibo,
 * Wi-Fi settings, colors). */
#pragma once

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#include "joycon.h"

void storage_init(void);

bool storage_get_host(uint8_t addr[6]);
void storage_set_host(const uint8_t addr[6]);
void storage_clear_host(void);

jc_type_t storage_get_type(jc_type_t fallback);
void storage_set_type(jc_type_t type);

/* Returns the stored size, 0 if missing or larger than max. */
size_t storage_get_blob(const char *key, void *buf, size_t max);
void storage_set_blob(const char *key, const void *buf, size_t len);
void storage_erase(const char *key);

/* One byte on/off settings. */
bool storage_get_flag(const char *key, bool fallback);
void storage_set_flag(const char *key, bool on);

/* Erases every JoyConESP setting (factory reset). */
bool storage_erase_all(void);
