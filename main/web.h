/*
 * web.h - Wi-Fi + web server hosting a touch controller page.
 *
 * Wi-Fi is off until turned on ("wifi on", the companion app's SET_WIFI or
 * setting a home network); the choice is saved. While on, the ESP32 runs its
 * own network (CONFIG_JC_WIFI_AP_SSID-xxxx) with the page at
 * http://192.168.4.1; joining a phone to it opens the page like a hotel login
 * page. Optionally it also joins a home network, where the page is at
 * http://<hostname>.local or the address printed by "wifi".
 *
 * The page talks over a WebSocket at /ws:
 *   page -> ESP32  binary 13 bytes: 0x01, buttons (u32 LE, JC_BTN_* bits),
 *                  LX, LY, RX, RY (s16 LE, -1000..1000, right / up positive).
 *                  Sent on change and at least every 100 ms while open.
 *                  text "wifi\x1f<ssid>\x1f<password>" or "wifi\x1f" (forget),
 *                  any other text is run as a console command ("pair", ...).
 *   ESP32 -> page  binary 2 bytes: 0x10, rumble amplitude 0..255.
 *                  text JSON status, about once a second and on changes.
 */
#pragma once

#include <stdbool.h>

/* At boot: starts Wi-Fi, the DNS responder, mDNS and the HTTP server if
 * Wi-Fi is turned on in the saved settings (off by default). */
void web_start(void);

/* Turns Wi-Fi on or off now and saves the choice. Returns false if it could
 * not be started (or the feature is not built in). */
bool web_set_enabled(bool on);

/* Wi-Fi is running. */
bool web_is_on(void);

/* Rumble amplitude 0..1 from the console, forwarded to connected pages. */
void web_set_rumble(float amplitude);

/* Saves the home network (ssid NULL forgets it) and reboots. Setting one
 * also turns Wi-Fi on. */
void web_set_home_wifi(const char *ssid, const char *password);

/* Prints the network names, password and page addresses. */
void web_print_status(void);
