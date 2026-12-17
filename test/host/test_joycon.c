/*
 * Host test for the joycon protocol core: plays the console's side of the
 * handshake, SPI reads, report modes, IMU, rumble and the amiibo read/write
 * flow, and checks the controller's answers byte by byte.
 *
 *   cd test/host && make run
 */
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "jc_internal.h"
#include "joycon.h"

static int g_failures;
static int g_checks;

#define CHECK(cond)                                                              \
    do {                                                                         \
        g_checks++;                                                              \
        if (!(cond)) {                                                           \
            g_failures++;                                                        \
            printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond);               \
        }                                                                        \
    } while (0)

#define CHECK_EQ(a, b)                                                           \
    do {                                                                         \
        long long va_ = (long long)(a), vb_ = (long long)(b);                    \
        g_checks++;                                                              \
        if (va_ != vb_) {                                                        \
            g_failures++;                                                        \
            printf("FAIL %s:%d: %s == %s (0x%llx != 0x%llx)\n", __FILE__, __LINE__, \
                   #a, #b, va_, vb_);                                            \
        }                                                                        \
    } while (0)

/* ---- fake platform ---- */

static uint8_t g_id;
static uint8_t g_rep[JC_NFC_REPORT_LEN];
static uint16_t g_len;
static int g_sent;
static jc_input_t g_in;
static uint8_t g_lights = 0xEE;
static float g_rumble = -1.0f;
static int g_amiibo_writes;
static int g_spi_writes;

static bool t_send(void *u, uint8_t id, const uint8_t *d, uint16_t len)
{
    (void)u;
    g_id = id;
    g_len = len;
    memcpy(g_rep, d, len);
    g_sent++;
    return true;
}

static void t_get_input(void *u, jc_input_t *out)
{
    (void)u;
    *out = g_in;
}

static void t_lights(void *u, uint8_t l)
{
    (void)u;
    g_lights = l;
}

static void t_rumble(void *u, float a)
{
    (void)u;
    g_rumble = a;
}

static void t_spi_written(void *u, uint32_t addr, const uint8_t *d, uint8_t len)
{
    (void)u;
    (void)addr;
    (void)d;
    (void)len;
    g_spi_writes++;
}

static void t_amiibo_written(void *u, const uint8_t *d, uint16_t len)
{
    (void)u;
    (void)d;
    CHECK_EQ(len, JC_AMIIBO_SIZE);
    g_amiibo_writes++;
}

static const uint8_t MAC[6] = {0x98, 0xB6, 0xE9, 0x12, 0x34, 0x56};
static uint8_t g_pkt;

static void out_report(jc_ctx_t *c, uint8_t id, uint8_t sub, const uint8_t *args, size_t n,
                       uint32_t now)
{
    uint8_t d[48];
    static const uint8_t neutral[8] = {0x00, 0x01, 0x40, 0x40, 0x00, 0x01, 0x40, 0x40};
    memset(d, 0, sizeof(d));
    d[0] = g_pkt++ & 0x0F;
    memcpy(&d[1], neutral, 8);
    d[9] = sub;
    if (n) {
        memcpy(&d[10], args, n);
    }
    jc_handle_output(c, id, d, sizeof(d), now);
}

static void subcmd(jc_ctx_t *c, uint8_t sub, const uint8_t *args, size_t n, uint32_t now)
{
    int before = g_sent;
    out_report(c, 0x01, sub, args, n, now);
    CHECK_EQ(g_sent, before + 1);
    CHECK_EQ(g_id, 0x21);
    CHECK_EQ(g_len, 48);
    CHECK_EQ(g_rep[13], sub);
}

static void spi_read(jc_ctx_t *c, uint32_t addr, uint8_t len, uint32_t now)
{
    uint8_t a[5] = {(uint8_t)addr, (uint8_t)(addr >> 8), (uint8_t)(addr >> 16),
                    (uint8_t)(addr >> 24), len};
    subcmd(c, 0x10, a, 5, now);
    CHECK_EQ(g_rep[12], 0x90);
    CHECK(memcmp(&g_rep[14], a, 4) == 0); /* address echoed, length may be clamped */
}

/* ---- tests ---- */

static void test_crc8(void)
{
    CHECK_EQ(jc_crc8((const uint8_t *)"123456789", 9), 0xF4);
}

static jc_ctx_t g_ctx;

static jc_ctx_t *setup(jc_type_t type)
{
    jc_callbacks_t cb = {
        .send_report = t_send,
        .get_input = t_get_input,
        .player_lights = t_lights,
        .rumble = t_rumble,
        .spi_written = t_spi_written,
        .amiibo_written = t_amiibo_written,
    };
    memset(&g_in, 0, sizeof(g_in));
    g_in.lx = g_in.ly = g_in.rx = g_in.ry = JC_STICK_CENTER;
    g_in.battery = 4;
    jc_init(&g_ctx, type, MAC, NULL, &cb);
    jc_set_timing(&g_ctx, 15, 1000);
    return &g_ctx;
}

static void test_handshake_pro(void)
{
    jc_ctx_t *c = setup(JC_TYPE_PRO);
    g_sent = 0;

    /* nothing before connecting, nothing during the handshake delay */
    CHECK_EQ(jc_poll(c, 0), 1000);
    jc_on_connected(c, 0);
    CHECK_EQ(jc_poll(c, 10), 990);
    CHECK_EQ(g_sent, 0);

    /* 0x3F simple reports every 100 ms */
    CHECK_EQ(jc_poll(c, 1000), 100);
    CHECK_EQ(g_sent, 1);
    CHECK_EQ(g_id, 0x3F);
    CHECK_EQ(g_len, 11);
    CHECK_EQ(g_rep[2], 0x08); /* hat neutral */
    CHECK_EQ(g_rep[3], 0x00);
    CHECK_EQ(g_rep[4], 0x80); /* axes centered at 0x8000 */
    CHECK_EQ(g_rep[6], 0x80);

    /* device info */
    subcmd(c, 0x02, NULL, 0, 1050);
    CHECK_EQ(g_rep[12], 0x82);
    CHECK_EQ(g_rep[14], 0x04);
    CHECK_EQ(g_rep[16], 0x03); /* Pro Controller */
    CHECK(memcmp(&g_rep[18], MAC, 6) == 0);
    CHECK_EQ(g_rep[25], 0x02); /* 0x601B of the Pro dump */
    CHECK_EQ(g_rep[1], 0x8E);  /* full battery, BT */

    /* pairing: MAC little endian */
    uint8_t p1 = 0x01;
    subcmd(c, 0x01, &p1, 1, 1051);
    CHECK_EQ(g_rep[12], 0x81);
    CHECK_EQ(g_rep[14], 0x01);
    CHECK_EQ(g_rep[15], MAC[5]);
    CHECK_EQ(g_rep[20], MAC[0]);

    /* SPI reads done by the console */
    spi_read(c, 0x6000, 0x10, 1060);
    CHECK_EQ(g_rep[19], 0xFF); /* the Pro dump has no serial */
    spi_read(c, 0x603D, 0x19, 1061);
    static const uint8_t left_cal[9] = {0xff, 0xf7, 0x7f, 0x00, 0x08, 0x80, 0x00, 0x08, 0x80};
    CHECK(memcmp(&g_rep[19], left_cal, 9) == 0);
    spi_read(c, 0x6050, 0x0D, 1062);
    CHECK_EQ(g_rep[19], 0x32); /* body color */
    spi_read(c, 0x8010, 0x18, 1063);
    for (int i = 0; i < 0x18; i++) {
        CHECK_EQ(g_rep[19 + i], 0xFF); /* no user calibration */
    }
    spi_read(c, 0x6080, 0x40, 1064); /* length clamped to 0x1D */
    CHECK_EQ(g_rep[18], 0x1D);

    /* report mode 0x30 */
    uint8_t mode = 0x30;
    subcmd(c, 0x03, &mode, 1, 1100);
    CHECK_EQ(g_rep[12], 0x80);
    g_in.buttons = JC_BTN_A | JC_BTN_HOME | JC_BTN_ZL | JC_BTN_L_SL; /* SL not on a Pro */
    g_in.lx = JC_STICK_MAX;
    int before = g_sent;
    CHECK_EQ(jc_poll(c, 1100), 15);
    CHECK_EQ(g_sent, before + 1);
    CHECK_EQ(g_id, 0x30);
    CHECK_EQ(g_len, 48);
    CHECK_EQ(g_rep[2], 0x08); /* A */
    CHECK_EQ(g_rep[3], 0x10); /* HOME */
    CHECK_EQ(g_rep[4], 0x80); /* ZL, SL masked */
    CHECK_EQ(g_rep[5], 0xFF); /* lx = 0xFFF */
    CHECK_EQ(g_rep[6], 0x0F); /* lx hi nibble | ly lo nibble (0x800) */
    CHECK_EQ(g_rep[7], 0x80); /* ly >> 4 */
    CHECK_EQ(g_rep[8], 0x00); /* rx = 0x800 */
    CHECK_EQ(g_rep[9], 0x08);
    CHECK_EQ(g_rep[10], 0x80);
    for (int i = 12; i < 48; i++) {
        CHECK_EQ(g_rep[i], 0); /* IMU off */
    }
    uint8_t t0 = g_rep[0];

    /* pacing: next one 15 ms later, not earlier */
    before = g_sent;
    CHECK_EQ(jc_poll(c, 1110), 5);
    CHECK_EQ(g_sent, before);
    jc_poll(c, 1115);
    CHECK_EQ(g_sent, before + 1);
    CHECK_EQ((uint8_t)(g_rep[0] - t0), 1);

    /* player lights */
    uint8_t lights = 0x01;
    subcmd(c, 0x30, &lights, 1, 1120);
    CHECK_EQ(g_lights, 0x01);
    subcmd(c, 0x31, NULL, 0, 1121);
    CHECK_EQ(g_rep[12], 0xB0);
    CHECK_EQ(g_rep[14], 0x01);

    /* IMU standard mode: 1 g on Z, no rotation */
    uint8_t imu = 0x01;
    subcmd(c, 0x40, &imu, 1, 1130);
    g_in.motion.accel_g[2] = 1.0f;
    jc_poll(c, 1130);
    jc_poll(c, 1145);
    CHECK_EQ(g_id, 0x30);
    int16_t az = (int16_t)(g_rep[16] | (g_rep[17] << 8));
    CHECK(abs(az - 3994) <= 1); /* (16384 - 409) / 4 */
    int16_t gx = (int16_t)(g_rep[18] | (g_rep[19] << 8));
    CHECK_EQ(gx, -7); /* factory gyro offset X */
    CHECK(memcmp(&g_rep[12], &g_rep[24], 12) == 0); /* 3 identical samples */

    /* IMU quaternion mode, no rotation: identity, w omitted */
    imu = 0x02;
    subcmd(c, 0x40, &imu, 1, 1150);
    jc_poll(c, 1160);
    jc_poll(c, 1175);
    CHECK_EQ(g_rep[18], 0x0E); /* mode 2 | max index 3 << 2 */
    CHECK_EQ(g_rep[19], 0x00);
    CHECK_EQ(g_rep[34 + 12 + 1] >> 2, 3); /* sample count */

    /* vibration gating + rumble */
    out_report(c, 0x10, 0, NULL, 0, 1180);
    CHECK(g_rumble < 0.0f); /* not enabled yet: no callback */
    uint8_t on = 0x01;
    subcmd(c, 0x48, &on, 1, 1181);
    uint8_t d[48] = {0};
    static const uint8_t strong[8] = {0x00, 0xC8, 0x40, 0x72, 0x00, 0xC8, 0x40, 0x72};
    memcpy(&d[1], strong, 8);
    jc_handle_output(c, 0x10, d, sizeof(d), 1182);
    CHECK(g_rumble > 0.5f);

    /* SPI write to the user area is persisted and readable */
    uint8_t w[5 + 2] = {0x10, 0x80, 0x00, 0x00, 0x02, 0xB2, 0xA1};
    subcmd(c, 0x11, w, sizeof(w), 1190);
    CHECK_EQ(g_rep[14], 0x00);
    CHECK_EQ(g_spi_writes, 1);
    spi_read(c, 0x8010, 2, 1191);
    CHECK_EQ(g_rep[19], 0xB2);
    CHECK_EQ(g_rep[20], 0xA1);

    /* unknown subcommand still gets an ACK */
    subcmd(c, 0x7E, NULL, 0, 1192);
    CHECK_EQ(g_rep[12], 0x80);

    /* disconnect stops reports and rumble */
    jc_on_disconnected(c);
    CHECK_EQ(g_rumble, 0.0f);
    before = g_sent;
    jc_poll(c, 2000);
    CHECK_EQ(g_sent, before);
}

static void test_left_joycon(void)
{
    jc_ctx_t *c = setup(JC_TYPE_LEFT_JOYCON);
    jc_on_connected(c, 0);
    subcmd(c, 0x02, NULL, 0, 5);
    CHECK_EQ(g_rep[16], 0x01);
    uint8_t mode = 0x30;
    subcmd(c, 0x03, &mode, 1, 10);
    g_in.buttons = JC_BTN_A | JC_BTN_UP | JC_BTN_L_SL | JC_BTN_HOME | JC_BTN_MINUS;
    g_in.rx = JC_STICK_MAX;
    jc_poll(c, 10);
    CHECK_EQ(g_id, 0x30);
    CHECK_EQ(g_rep[2], 0x00);        /* no right buttons */
    CHECK_EQ(g_rep[3], 0x01);        /* minus, no HOME */
    CHECK_EQ(g_rep[4], 0x02 | 0x20); /* up, SL */
    CHECK_EQ(g_rep[8], 0x00);        /* no right stick */
    CHECK_EQ(g_rep[10], 0x00);
}

static void make_amiibo(uint8_t *a)
{
    for (int i = 0; i < JC_AMIIBO_SIZE; i++) {
        a[i] = (uint8_t)(i * 7 + 3);
    }
}

static void mcu_request(jc_ctx_t *c, uint8_t sub, uint8_t cmd, const uint8_t *extra, size_t n,
                        uint32_t now)
{
    uint8_t args[38];
    memset(args, 0, sizeof(args));
    args[0] = cmd;
    if (n) {
        memcpy(&args[1], extra, n);
    }
    out_report(c, 0x11, sub, args, sizeof(args), now);
}

static void check_nfc_crc(void)
{
    CHECK_EQ(g_rep[JC_NFC_REPORT_LEN - 1], jc_crc8(&g_rep[48], JC_NFC_REPORT_LEN - 49));
}

static void test_amiibo(void)
{
    jc_ctx_t *c = setup(JC_TYPE_PRO);
    uint8_t amiibo[JC_AMIIBO_SIZE];
    make_amiibo(amiibo);
    CHECK(!jc_amiibo_load(c, amiibo, 100));
    CHECK(jc_amiibo_load(c, amiibo, sizeof(amiibo)));

    jc_on_connected(c, 0);
    uint8_t mode = 0x30;
    subcmd(c, 0x03, &mode, 1, 0);
    uint8_t resume = 0x01;
    subcmd(c, 0x22, &resume, 1, 1);

    /* status request in 0x30 mode lifts the amiibo (JoyConDroid behaviour) */
    mcu_request(c, 0x01, 0x00, NULL, 0, 2);
    CHECK(!c->nfc.amiibo_present);
    jc_amiibo_set_present(c, true); /* user taps */

    uint8_t cfg[3] = {0x21, 0x00, 0x04};
    subcmd(c, 0x21, cfg, 3, 3);
    CHECK_EQ(g_rep[12], 0xA0);
    CHECK_EQ(g_rep[47], jc_crc8(&g_rep[14], 33));

    mode = 0x31;
    subcmd(c, 0x03, &mode, 1, 4);
    jc_poll(c, 20);
    CHECK_EQ(g_id, 0x31);
    CHECK_EQ(g_len, 361);
    CHECK_EQ(g_rep[48], 0x01); /* MCU status */
    CHECK_EQ(g_rep[55], 0x04); /* NFC mode */
    check_nfc_crc();

    /* discovery, then auto move to polling after 2 s */
    mcu_request(c, 0x02, 0x04, NULL, 0, 30);
    jc_poll(c, 35);
    CHECK_EQ(c->nfc.action, JC_NFC_DISCOVERY_AUTO_MOVE);
    jc_poll(c, 2040); /* moves to polling and sends the first poll answer */
    CHECK_EQ(c->nfc.action, JC_NFC_START_POLLING);
    CHECK_EQ(g_rep[53], 0x09);
    CHECK_EQ(g_rep[55], 0x01); /* first poll */
    CHECK_EQ(g_rep[64], amiibo[0]);
    CHECK_EQ(g_rep[67], amiibo[4]);
    jc_poll(c, 2060);
    CHECK_EQ(g_rep[55], 0x09); /* poll again */

    /* read: zero UID */
    mcu_request(c, 0x02, 0x06, NULL, 0, 2080);
    jc_poll(c, 2090);
    CHECK_EQ(g_rep[48], 0x3a);
    CHECK(memcmp(&g_rep[115], amiibo, 0xF5) == 0);
    check_nfc_crc();
    jc_poll(c, 2105);
    CHECK_EQ(g_rep[51], 0x02);
    CHECK(memcmp(&g_rep[55], &amiibo[0xF5], JC_AMIIBO_SIZE - 0xF5) == 0);
    jc_poll(c, 2120);
    CHECK_EQ(g_rep[53], 0x09);
    CHECK_EQ(g_rep[55], 0x04); /* read finished */
    CHECK_EQ(c->nfc.action, JC_NFC_START_POLLING);

    /* write: non-zero UID, two data packets */
    uint8_t uid[7 + 6];
    memset(uid, 0, sizeof(uid));
    uid[6] = amiibo[0]; /* d[17] = args[7] = extra[6] */
    mcu_request(c, 0x02, 0x06, uid, sizeof(uid), 2130);
    CHECK_EQ(c->nfc.action, JC_NFC_WRITE_SETUP);
    jc_poll(c, 2135);
    CHECK_EQ(g_rep[48], 0x3a);
    CHECK_EQ(c->nfc.action, JC_NFC_WRITE_AWAITING);

    uint8_t payload[22 + 6 + 2];
    memset(payload, 0, sizeof(payload));
    payload[13] = 0x11;
    payload[17] = 0xA0;
    payload[18] = 0xA1;
    payload[19] = 0xA2;
    payload[20] = 0xA3;
    payload[22] = 0x20; /* page 0x20 */
    payload[23] = 4;
    payload[24] = 0xDE;
    payload[25] = 0xAD;
    payload[26] = 0xBE;
    payload[27] = 0xEF;
    /* packet 1: first 10 payload bytes. d[11]=seq d[13]=end d[14]=len d[15..]=data */
    uint8_t pk[4 + 30];
    memset(pk, 0, sizeof(pk));
    pk[0] = 1;  /* d[11] seq */
    pk[2] = 0;  /* d[13] not last */
    pk[3] = 10; /* d[14] len */
    memcpy(&pk[4], payload, 10);
    mcu_request(c, 0x02, 0x08, pk, 4 + 10, 2140);
    jc_poll(c, 2150);
    CHECK_EQ(g_rep[55], 0x03); /* writing */
    CHECK_EQ(g_rep[52], 1);    /* ack seq */
    pk[0] = 2;
    pk[2] = 0x08;
    pk[3] = (uint8_t)(sizeof(payload) - 10);
    memcpy(&pk[4], &payload[10], sizeof(payload) - 10);
    mcu_request(c, 0x02, 0x08, pk, 4 + sizeof(payload) - 10, 2160);
    CHECK_EQ(g_amiibo_writes, 1);
    CHECK_EQ(c->nfc.amiibo[0x80], 0xDE);
    CHECK_EQ(c->nfc.amiibo[0x83], 0xEF);
    CHECK_EQ(c->nfc.amiibo[16], 0xA0); /* unlock bytes applied last */
    jc_poll(c, 2165);
    CHECK_EQ(g_rep[55], 0x05); /* processing write */
    for (int i = 0; i < 4; i++) {
        jc_poll(c, 2180 + 15 * i);
        CHECK_EQ(g_rep[53], 0x09);
        CHECK_EQ(g_rep[55], 0x00); /* tag removed */
    }
    CHECK_EQ(c->nfc.action, JC_NFC_NONE);

    /* back to 0x30 resets the MCU */
    mode = 0x30;
    subcmd(c, 0x03, &mode, 1, 2300);
    CHECK_EQ(c->nfc.mcu_state, JC_MCU_NOT_INITIALIZED);
}

int main(void)
{
    test_crc8();
    test_handshake_pro();
    test_left_joycon();
    test_amiibo();
    printf("%d checks, %d failures\n", g_checks, g_failures);
    return g_failures ? 1 : 0;
}
