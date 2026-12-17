cmake_minimum_required(VERSION 3.16)

include($ENV{IDF_PATH}/tools/cmake/project.cmake)

# Bluedroid's HID device layer caps the L2CAP MTU at 64 bytes (HID_DEV_MTU_SIZE
# in bt_target.h). The 0x31 NFC/IR input report used for amiibo is 363 bytes
# on the wire, so raise the limit for every component (including bt).
idf_build_set_property(COMPILE_OPTIONS "-DHID_DEV_MTU_SIZE=512" APPEND)

project(joycon_esp)
