/*
 * JoyConESP - Nintendo Switch Pro Controller / Joy-Con emulator for the ESP32.
 *
 * Requires an ESP32 with Bluetooth Classic (the original ESP32 series;
 * ESP32-S2/S3/C3/C6/H2 only have BLE and cannot work).
 */
#include "esp_log.h"
#include "sdkconfig.h"

#include "console.h"
#include "controller.h"
#include "input.h"
#include "outputs.h"
#include "storage.h"
#include "web.h"

#if CONFIG_JC_TYPE_LEFT
#define DEFAULT_TYPE JC_TYPE_LEFT_JOYCON
#elif CONFIG_JC_TYPE_RIGHT
#define DEFAULT_TYPE JC_TYPE_RIGHT_JOYCON
#else
#define DEFAULT_TYPE JC_TYPE_PRO
#endif

void app_main(void)
{
    storage_init();
    jc_type_t type = storage_get_type(DEFAULT_TYPE);
    ESP_LOGI("main", "emulating %s", jc_type_name(type));

    outputs_init();
    input_init();
    controller_start(type);
    console_start();
    web_start();
}
