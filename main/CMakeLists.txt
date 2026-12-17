idf_component_register(
    SRCS "main.c" "bt_hid.c" "controller.c" "input.c" "outputs.c" "console.c" "storage.c"
    INCLUDE_DIRS "."
    REQUIRES joycon bt nvs_flash driver esp_adc esp_timer
)
