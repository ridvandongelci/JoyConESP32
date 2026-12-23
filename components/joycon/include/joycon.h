/*
 * joycon.h - Platform independent Nintendo Switch controller protocol.
 *
 * Emulates a Joy-Con (L), Joy-Con (R) or Pro Controller on the HID layer.
 * The Bluetooth transport is NOT part of this module: the platform feeds it
 * output reports received from the console and gets input reports back
 * through jc_callbacks_t.send_report().
 *
 * Protocol logic ported from JoyConDroid (https://github.com/TeamJCD/JoyConDroid)
 * and dekuNukem's Nintendo_Switch_Reverse_Engineering notes.
 *
 * Threading: every jc_* function must be called from the same task/thread.
 */
#pragma once

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef enum {
    JC_TYPE_LEFT_JOYCON  = 0x01,
    JC_TYPE_RIGHT_JOYCON = 0x02,
    JC_TYPE_PRO          = 0x03,
} jc_type_t;

/*
 * Button bits. The layout matches bytes 3..5 of the 0x30 input report:
 * bits 0-7 = right byte, bits 8-15 = shared byte, bits 16-23 = left byte.
 */
#define JC_BTN_Y        (1UL << 0)
#define JC_BTN_X        (1UL << 1)
#define JC_BTN_B        (1UL << 2)
#define JC_BTN_A        (1UL << 3)
#define JC_BTN_R_SR     (1UL << 4)
#define JC_BTN_R_SL     (1UL << 5)
#define JC_BTN_R        (1UL << 6)
#define JC_BTN_ZR       (1UL << 7)
#define JC_BTN_MINUS    (1UL << 8)
#define JC_BTN_PLUS     (1UL << 9)
#define JC_BTN_RSTICK   (1UL << 10)
#define JC_BTN_LSTICK   (1UL << 11)
#define JC_BTN_HOME     (1UL << 12)
#define JC_BTN_CAPTURE  (1UL << 13)
#define JC_BTN_DOWN     (1UL << 16)
#define JC_BTN_UP       (1UL << 17)
#define JC_BTN_RIGHT    (1UL << 18)
#define JC_BTN_LEFT     (1UL << 19)
#define JC_BTN_L_SR     (1UL << 20)
#define JC_BTN_L_SL     (1UL << 21)
#define JC_BTN_L        (1UL << 22)
#define JC_BTN_ZL       (1UL << 23)

/* Buttons that physically exist on each controller type. */
#define JC_BTN_MASK_LEFT   (JC_BTN_MINUS | JC_BTN_LSTICK | JC_BTN_CAPTURE | 0x00FF0000UL)
#define JC_BTN_MASK_RIGHT  (JC_BTN_PLUS | JC_BTN_RSTICK | JC_BTN_HOME | 0x000000FFUL)
#define JC_BTN_MASK_PRO    (0x00FF3FFFUL & ~(JC_BTN_R_SR | JC_BTN_R_SL | JC_BTN_L_SR | JC_BTN_L_SL))

/* Sticks are 12 bit. Larger values = right / up. Matches the factory
 * stick calibration shipped in the emulated SPI flash. */
#define JC_STICK_MIN    0
#define JC_STICK_CENTER 2048
#define JC_STICK_MAX    4095

/* Report ids */
#define JC_IN_SUBCMD_REPLY 0x21
#define JC_IN_FULL         0x30
#define JC_IN_NFC_IR       0x31
#define JC_IN_SIMPLE       0x3F

#define JC_OUT_RUMBLE_SUBCMD 0x01
#define JC_OUT_MCU_FW_UPDATE 0x03
#define JC_OUT_RUMBLE_ONLY   0x10
#define JC_OUT_MCU_REQUEST   0x11

/* Input report sizes, excluding the report id byte. */
#define JC_SIMPLE_REPORT_LEN 11
#define JC_FULL_REPORT_LEN   48
#define JC_NFC_REPORT_LEN    (48 + 313)

/* Emulated SPI flash windows (everything else reads as 0xFF). */
#define JC_SPI_FACTORY_BASE 0x6000
#define JC_SPI_FACTORY_SIZE 0x100
#define JC_SPI_USER_BASE    0x8000
#define JC_SPI_USER_SIZE    0x100

/* Amiibo (NTAG215) image size handled by the NFC emulation. */
#define JC_AMIIBO_SIZE 540

typedef struct {
    float accel_g[3];   /* controller frame, in g */
    float gyro_dps[3];  /* controller frame, in degrees / second */
} jc_motion_t;

typedef struct {
    uint32_t buttons;           /* JC_BTN_* bitmask */
    uint16_t lx, ly, rx, ry;    /* 0..4095, JC_STICK_CENTER at rest */
    jc_motion_t motion;         /* all zero = no motion data */
    uint8_t battery;            /* 0 (empty) .. 4 (full) */
    bool charging;
} jc_input_t;

typedef struct {
    /* Send an input report on the HID interrupt channel. `data` excludes the
     * report id. Return false if the transport dropped it. Required. */
    bool (*send_report)(void *user, uint8_t report_id, const uint8_t *data, uint16_t len);
    /* Snapshot the current controller input. Called right before every input
     * report is built. Required. */
    void (*get_input)(void *user, jc_input_t *out);
    /* Player LEDs set by the console (low nibble = on, high nibble = flash). Optional. */
    void (*player_lights)(void *user, uint8_t lights);
    /* Rumble amplitude 0..1, called when it changes. Optional. */
    void (*rumble)(void *user, float amplitude);
    /* The console wrote the user calibration window (0x8000..0x80FF) of the
     * emulated SPI flash. Optional: persist ctx->spi_user to keep it. */
    void (*spi_written)(void *user, uint32_t addr, const uint8_t *data, uint8_t len);
    /* The console wrote the amiibo (e.g. game save data). Optional (persist it). */
    void (*amiibo_written)(void *user, const uint8_t *data, uint16_t len);
    void *user;
} jc_callbacks_t;

typedef struct {
    uint32_t body;          /* 0xRRGGBB */
    uint32_t buttons;
    uint32_t left_grip;     /* Pro Controller only */
    uint32_t right_grip;    /* Pro Controller only */
} jc_colors_t;

typedef enum { JC_IMU_OFF = 0, JC_IMU_STANDARD, JC_IMU_QUATERNION } jc_imu_mode_t;

typedef enum {
    JC_NFC_NONE = 0,
    JC_NFC_REQUEST_STATUS,
    JC_NFC_START_POLLING,
    JC_NFC_START_DISCOVERY,
    JC_NFC_DISCOVERY_AUTO_MOVE,
    JC_NFC_READ_TAG,
    JC_NFC_READ_TAG_2,
    JC_NFC_READ_FINISHED,
    JC_NFC_WRITE_SETUP,
    JC_NFC_WRITE_AWAITING,
    JC_NFC_WRITE_ACK,
    JC_NFC_WRITE_REMOVE,
} jc_nfc_action_t;

typedef enum {
    JC_MCU_NOT_INITIALIZED = 0,
    JC_MCU_IRC,
    JC_MCU_NFC,
    JC_MCU_STANDBY,
    JC_MCU_BUSY,
} jc_mcu_state_t;

typedef struct {
    jc_nfc_action_t action;
    jc_mcu_state_t mcu_state;
    bool first_poll_sent;
    uint8_t ack_seq;
    bool last_write_packet;
    int remove_frames;
    uint32_t auto_move_at_ms;
    uint16_t write_len;
    uint8_t write_buf[1024];
    bool amiibo_loaded;     /* an image is stored */
    bool amiibo_present;    /* the "tag" is on the reader */
    uint8_t amiibo[JC_AMIIBO_SIZE];
} jc_nfc_t;

/* NFC state machine fields that building a 0x31 report advances. Kept for
 * the report in flight so a step the radio fails to deliver is repeated. */
typedef struct {
    jc_nfc_action_t action;
    bool first_poll_sent;
    int remove_frames;
    uint32_t auto_move_at_ms;
    bool last_write_packet;
    uint8_t ack_seq;
} jc_nfc_step_t;

/* Controller context. Treat as opaque; allocate statically. */
typedef struct {
    jc_type_t type;
    jc_callbacks_t cb;
    uint8_t mac[6];                 /* big endian, as printed */
    uint32_t report_interval_ms;
    uint32_t handshake_delay_ms;

    bool connected;
    uint8_t input_mode;             /* JC_IN_SIMPLE, JC_IN_FULL or JC_IN_NFC_IR */
    uint32_t next_report_ms;
    uint32_t last_full_report_ms;
    uint16_t handshake_left;
    uint8_t timer;
    uint8_t player_lights;
    bool vibration_enabled;
    float last_rumble;
    jc_imu_mode_t imu_mode;

    float acc_scale[3];             /* raw units per g */
    float gyro_scale[3];            /* raw units per dps */
    int16_t gyro_offset[3];
    float quat[4];                  /* x, y, z, w */

    uint8_t spi_factory[JC_SPI_FACTORY_SIZE];
    uint8_t spi_user[JC_SPI_USER_SIZE];
    uint8_t spi_shipment;

    jc_nfc_t nfc;
    uint8_t pace_extra_ms;          /* added to the report interval while the link lags */
    uint8_t pace_skip;              /* due reports to skip so a backlog drains */
    uint16_t pace_ok_streak;
    bool nfc_in_flight;             /* a 0x31 report awaits jc_on_report_result() */
    uint32_t nfc_sent_ms;
    jc_nfc_step_t nfc_before;       /* state before that report was built */
    jc_nfc_step_t nfc_after;        /* state right after */
    jc_input_t input;               /* snapshot used for the report being built */
    uint8_t report[JC_NFC_REPORT_LEN];
} jc_ctx_t;

/*
 * Initialise the controller.
 *   mac:    Bluetooth address of this device, big endian (as printed).
 *   colors: NULL keeps the colors of the reference controller dump.
 */
void jc_init(jc_ctx_t *ctx, jc_type_t type, const uint8_t mac[6],
             const jc_colors_t *colors, const jc_callbacks_t *cb);

/* Replaces the body/button/grip colors in the emulated factory SPI data
 * (NULL restores the reference controller's colors). The console reads them
 * when it connects. Grip colors only apply to the Pro Controller. */
void jc_set_colors(jc_ctx_t *ctx, const jc_colors_t *colors);
/* Colors currently in the emulated SPI data. */
void jc_get_colors(const jc_ctx_t *ctx, jc_colors_t *out);

/* Report pacing. Defaults: 15 ms interval, 1000 ms handshake delay. */
void jc_set_timing(jc_ctx_t *ctx, uint32_t report_interval_ms, uint32_t handshake_delay_ms);

/* Restore a previously persisted user SPI window (JC_SPI_USER_SIZE bytes at 0x8000). */
void jc_load_user_spi(jc_ctx_t *ctx, const uint8_t *data, size_t len);

/* HID link state. */
void jc_on_connected(jc_ctx_t *ctx, uint32_t now_ms);
void jc_on_disconnected(jc_ctx_t *ctx);

/* Delivery result of an input report handed to send_report earlier, when the
 * transport learns it later (Bluedroid fails reports asynchronously while the
 * link is congested). Optional. For 0x30/0x31 it adapts the report rate to
 * what the link carries, and a lost 0x31 report's NFC step is repeated. */
void jc_on_report_result(jc_ctx_t *ctx, uint8_t report_id, bool ok);

/* An output report arrived from the console. `data` excludes the report id. */
void jc_handle_output(jc_ctx_t *ctx, uint8_t report_id, const uint8_t *data, uint16_t len,
                      uint32_t now_ms);

/* Sends periodic input reports when they are due.
 * Returns the number of milliseconds until it needs to be called again. */
uint32_t jc_poll(jc_ctx_t *ctx, uint32_t now_ms);

/* Amiibo emulation. The image must be 532..572 bytes (a full NTAG215 dump);
 * it is stored as JC_AMIIBO_SIZE bytes. Loading also places it on the reader. */
bool jc_amiibo_load(jc_ctx_t *ctx, const uint8_t *data, size_t len);
void jc_amiibo_set_present(jc_ctx_t *ctx, bool present);
void jc_amiibo_clear(jc_ctx_t *ctx);

/* Emulated SPI flash access (used by the console via subcommands 0x10/0x11). */
void jc_spi_read(const jc_ctx_t *ctx, uint32_t addr, uint8_t *out, uint8_t len);
void jc_spi_write(jc_ctx_t *ctx, uint32_t addr, const uint8_t *data, uint8_t len);

/* Helpers */
const char *jc_type_name(jc_type_t type);      /* Bluetooth name, e.g. "Pro Controller" */
const uint8_t *jc_hid_descriptor(size_t *len); /* HID report descriptor for the SDP record */

#ifdef __cplusplus
}
#endif
