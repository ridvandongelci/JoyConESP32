/*
 * web.h - Wi-Fi + web server hosting a touch controller page.
 *
 * The ESP32 always runs its own network (CONFIG_JC_WIFI_AP_SSID-xxxx) with the
 * page at http://192.168.4.1; joining a phone to it opens the page like a
 * hotel login page. Optionally it also joins a home network, where the page is
 * at http://<hostname>.local or the address printed by "wifi".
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

/* Starts Wi-Fi, the DNS responder, mDNS and the HTTP server. */
void web_start(void);

/* Rumble amplitude 0..1 from the console, forwarded to connected pages. */
void web_set_rumble(float amplitude);

/* Saves the home network (ssid NULL forgets it) and reboots. */
void web_set_home_wifi(const char *ssid, const char *password);

/* Stops / restarts Wi-Fi until the next boot (for testing radio sharing). */
void web_radio(bool on);

/* Prints the network names, password and page addresses. */
void web_print_status(void);
