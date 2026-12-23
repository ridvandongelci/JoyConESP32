cmake_minimum_required(VERSION 3.16)

include($ENV{IDF_PATH}/tools/cmake/project.cmake)

# Bluedroid's HID device layer caps the L2CAP MTU at 64 bytes (HID_DEV_MTU_SIZE
# in bt_target.h). The 0x31 NFC/IR input report used for amiibo is 363 bytes
# on the wire, so raise the limit for every component (including bt).
idf_build_set_property(COMPILE_OPTIONS "-DHID_DEV_MTU_SIZE=512" APPEND)

# Bluedroid's power manager puts the HID device link into sniff mode itself:
# right away whenever the link becomes "busy" (every report) and after 5 s
# idle. The Switch manages sniff mode for its controllers, and when it takes
# the link out of sniff (leaving Change Grip/Order, starting an NFC scan) the
# competing request makes it drop the controller. Leave sniff to the Switch.
idf_build_set_property(COMPILE_OPTIONS "-DBTA_DM_PM_SNIFF_HD_ACTIVE_IDX=BTA_DM_PM_NO_ACTION" APPEND)
idf_build_set_property(COMPILE_OPTIONS "-DBTA_DM_PM_SNIFF_HD_IDLE_IDX=BTA_DM_PM_NO_ACTION" APPEND)

# Semantic version in the app description; the companion app reads it from
# HELLO_RESP to offer firmware updates.
set(PROJECT_VER "1.0.2")

project(joycon_esp)
