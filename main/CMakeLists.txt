idf_component_register(
    SRCS "main.c" "bt_hid.c" "controller.c" "input.c" "outputs.c" "console.c" "storage.c"
         "web.c"
    INCLUDE_DIRS "."
    REQUIRES joycon bt nvs_flash driver esp_adc esp_timer
             esp_wifi esp_netif esp_event esp_http_server lwip esp_coex
    EMBED_TXTFILES "web/index.html"
)
