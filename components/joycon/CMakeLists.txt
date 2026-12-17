idf_component_register(
    SRCS "joycon.c" "jc_imu.c" "jc_nfc.c" "jc_data.c"
    INCLUDE_DIRS "include"
    PRIV_REQUIRES log
)
