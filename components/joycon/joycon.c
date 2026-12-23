/*
 * joycon.c - Switch controller protocol: input report building, output
 * report / subcommand handling and report pacing.
 *
 * Port of JoyConDroid's InputHandler, OutputHandler, InputReport and the
 * subcommand handlers (com.rdapps.gamepad.command.handler.*).
 */
#include <math.h>

#include "jc_internal.h"

#define HANDSHAKE_REPORTS      100  /* JoyConDroid InputHandler.HANDSHAKE_COUNT */
#define HANDSHAKE_INTERVAL_MS  100
#define SPI_MAX_TRANSFER       0x1D /* 48 byte reply - 19 byte header */

#define ACK_OK 0x80

/* ------------------------------------------------------------------------ */
/* Helpers                                                                  */

uint8_t jc_crc8(const uint8_t *data, size_t len)
{
    uint8_t acc = 0;
    for (size_t j = 0; j < len; j++) {
        acc ^= data[j];
        for (int i = 0; i < 8; i++) {
            acc = (acc & 0x80) ? (uint8_t)((acc << 1) ^ 0x07) : (uint8_t)(acc << 1);
        }
    }
    return acc;
}

static uint32_t le32(const uint8_t *p)
{
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

static void put_rgb(uint8_t *p, uint32_t rgb)
{
    p[0] = (uint8_t)(rgb >> 16);
    p[1] = (uint8_t)(rgb >> 8);
    p[2] = (uint8_t)rgb;
}

static uint16_t clamp_stick(uint16_t v)
{
    return v > JC_STICK_MAX ? JC_STICK_MAX : v;
}

static uint32_t button_mask(jc_type_t type)
{
    switch (type) {
    case JC_TYPE_LEFT_JOYCON:
        return JC_BTN_MASK_LEFT;
    case JC_TYPE_RIGHT_JOYCON:
        return JC_BTN_MASK_RIGHT;
    default:
        return JC_BTN_MASK_PRO;
    }
}

static bool has_left(const jc_ctx_t *c)
{
    return c->type != JC_TYPE_RIGHT_JOYCON;
}

static bool has_right(const jc_ctx_t *c)
{
    return c->type != JC_TYPE_LEFT_JOYCON;
}

static bool in_full_mode(const jc_ctx_t *c)
{
    return c->input_mode == JC_IN_FULL || c->input_mode == JC_IN_NFC_IR;
}

static void snapshot_input(jc_ctx_t *c)
{
    jc_input_t in;
    memset(&in, 0, sizeof(in));
    in.lx = in.ly = in.rx = in.ry = JC_STICK_CENTER;
    in.battery = 4;
    c->cb.get_input(c->cb.user, &in);
    in.buttons &= button_mask(c->type);
    in.lx = clamp_stick(in.lx);
    in.ly = clamp_stick(in.ly);
    in.rx = clamp_stick(in.rx);
    in.ry = clamp_stick(in.ry);
    if (in.battery > 4) {
        in.battery = 4;
    }
    c->input = in;
}

static bool send(jc_ctx_t *c, uint8_t id, uint16_t len)
{
    if (!c->connected) {
        return false;
    }
    return c->cb.send_report(c->cb.user, id, c->report, len);
}

/* ------------------------------------------------------------------------ */
/* Emulated SPI flash                                                       */

static uint8_t *spi_byte(jc_ctx_t *c, uint32_t addr)
{
    if (addr >= JC_SPI_FACTORY_BASE && addr < JC_SPI_FACTORY_BASE + JC_SPI_FACTORY_SIZE) {
        return &c->spi_factory[addr - JC_SPI_FACTORY_BASE];
    }
    if (addr >= JC_SPI_USER_BASE && addr < JC_SPI_USER_BASE + JC_SPI_USER_SIZE) {
        return &c->spi_user[addr - JC_SPI_USER_BASE];
    }
    if (addr == 0x5000) {
        return &c->spi_shipment;
    }
    return NULL;
}

void jc_spi_read(const jc_ctx_t *ctx, uint32_t addr, uint8_t *out, uint8_t len)
{
    for (uint8_t i = 0; i < len; i++) {
        const uint8_t *b = spi_byte((jc_ctx_t *)ctx, addr + i);
        out[i] = b ? *b : 0xFF;
    }
}

void jc_spi_write(jc_ctx_t *ctx, uint32_t addr, const uint8_t *data, uint8_t len)
{
    bool touched_user = false;
    for (uint8_t i = 0; i < len; i++) {
        uint8_t *b = spi_byte(ctx, addr + i);
        if (b) {
            *b = data[i];
            touched_user |= (addr + i >= JC_SPI_USER_BASE &&
                             addr + i < JC_SPI_USER_BASE + JC_SPI_USER_SIZE);
        } else {
            JC_LOGD("SPI write outside emulated windows: 0x%05lx", (unsigned long)(addr + i));
        }
    }
    if (touched_user) {
        jc_imu_load_calibration(ctx);
        if (ctx->cb.spi_written) {
            ctx->cb.spi_written(ctx->cb.user, addr, data, len);
        }
    }
}

void jc_load_user_spi(jc_ctx_t *ctx, const uint8_t *data, size_t len)
{
    if (len > JC_SPI_USER_SIZE) {
        len = JC_SPI_USER_SIZE;
    }
    memcpy(ctx->spi_user, data, len);
    jc_imu_load_calibration(ctx);
}

static void apply_colors(jc_ctx_t *c, const jc_colors_t *col)
{
    uint8_t *f = c->spi_factory;
    put_rgb(&f[0x50], col->body);
    put_rgb(&f[0x53], col->buttons);
    if (c->type == JC_TYPE_PRO) {
        put_rgb(&f[0x56], col->left_grip);
        put_rgb(&f[0x59], col->right_grip);
        f[0x1B] = 0x02; /* colors + grip colors present */
    } else {
        f[0x1B] = 0x01; /* colors present */
    }
}

static uint32_t get_rgb(const uint8_t *p)
{
    return (uint32_t)p[0] << 16 | (uint32_t)p[1] << 8 | p[2];
}

void jc_set_colors(jc_ctx_t *ctx, const jc_colors_t *colors)
{
    if (colors) {
        apply_colors(ctx, colors);
        return;
    }
    /* back to the reference controller's colors and "present" flag */
    const uint8_t *ref = jc_factory_spi(ctx->type);
    memcpy(&ctx->spi_factory[0x50], &ref[0x50], 12);
    ctx->spi_factory[0x1B] = ref[0x1B];
}

void jc_get_colors(const jc_ctx_t *ctx, jc_colors_t *out)
{
    const uint8_t *f = ctx->spi_factory;
    out->body = get_rgb(&f[0x50]);
    out->buttons = get_rgb(&f[0x53]);
    out->left_grip = get_rgb(&f[0x56]);
    out->right_grip = get_rgb(&f[0x59]);
}

/* ------------------------------------------------------------------------ */
/* Input report building                                                    */

static void put_stick(uint8_t *p, uint16_t x, uint16_t y)
{
    p[0] = (uint8_t)(x & 0xFF);
    p[1] = (uint8_t)(((x >> 8) & 0x0F) | ((y & 0x0F) << 4));
    p[2] = (uint8_t)(y >> 4);
}

/* Bytes 0..11 shared by 0x21, 0x30 and 0x31 reports. */
static void fill_standard_header(jc_ctx_t *c, uint8_t *r)
{
    const jc_input_t *in = &c->input;
    r[0] = c->timer++;
    /* battery level (high nibble, even values 0..8) | charging | connection info */
    r[1] = (uint8_t)(((in->battery * 2) << 4) | (in->charging ? 0x10 : 0x00) | 0x0E);
    r[2] = (uint8_t)(in->buttons & 0xFF);
    r[3] = (uint8_t)((in->buttons >> 8) & 0xFF);
    r[4] = (uint8_t)((in->buttons >> 16) & 0xFF);
    if (has_left(c)) {
        put_stick(&r[5], in->lx, in->ly);
    }
    if (has_right(c)) {
        put_stick(&r[8], in->rx, in->ry);
    }
    r[11] = 0xB0; /* vibrator input report, as sent by JoyConDroid */
}

/* Hat switch value: h/v in {-1, 0, 1} (right/up positive).
 * 0 = up, then clockwise; 8 = neutral. */
static uint8_t hat(int h, int v)
{
    static const uint8_t table[3][3] = {
        /* v = -1 (down), 0, +1 (up) */
        {5, 6, 7}, /* h = -1 (left) */
        {4, 8, 0}, /* h =  0 */
        {3, 2, 1}, /* h = +1 (right) */
    };
    return table[h + 1][v + 1];
}

static uint8_t stick_hat(uint16_t x, uint16_t y)
{
    const int dead = 0x400;
    int dx = (int)x - JC_STICK_CENTER;
    int dy = (int)y - JC_STICK_CENTER;
    return hat(dx > dead ? 1 : (dx < -dead ? -1 : 0), dy > dead ? 1 : (dy < -dead ? -1 : 0));
}

static uint8_t dpad_hat(uint32_t b)
{
    return hat(((b & JC_BTN_RIGHT) ? 1 : 0) - ((b & JC_BTN_LEFT) ? 1 : 0),
               ((b & JC_BTN_UP) ? 1 : 0) - ((b & JC_BTN_DOWN) ? 1 : 0));
}

/* 12-bit stick value to the 16-bit HID axis of the 0x3F report (0x8000 = center). */
static uint16_t axis16(uint16_t v, bool invert)
{
    uint32_t x = invert ? (uint32_t)(JC_STICK_MAX + 1 - v) : v;
    x <<= 4;
    return x > 0xFFFF ? 0xFFFF : (uint16_t)x;
}

/* 0x3F "simple HID" report, sent until the console selects a report mode. */
static void fill_simple_report(jc_ctx_t *c, uint8_t *r)
{
    const jc_input_t *in = &c->input;
    const uint32_t b = in->buttons;
    memset(r, 0, JC_SIMPLE_REPORT_LEN);

    if (c->type == JC_TYPE_PRO) {
        r[0] = (uint8_t)(((b & JC_BTN_B) ? 0x01 : 0) | ((b & JC_BTN_A) ? 0x02 : 0) |
                         ((b & JC_BTN_Y) ? 0x04 : 0) | ((b & JC_BTN_X) ? 0x08 : 0) |
                         ((b & JC_BTN_L) ? 0x10 : 0) | ((b & JC_BTN_R) ? 0x20 : 0) |
                         ((b & JC_BTN_ZL) ? 0x40 : 0) | ((b & JC_BTN_ZR) ? 0x80 : 0));
        r[2] = dpad_hat(b);
        /* four 16-bit axes, 0x8000 = center */
        jc_put_le16(&r[3], axis16(in->lx, false));
        jc_put_le16(&r[5], axis16(in->ly, true)); /* HID Y grows downwards */
        jc_put_le16(&r[7], axis16(in->rx, false));
        jc_put_le16(&r[9], axis16(in->ry, true));
    } else {
        bool left = c->type == JC_TYPE_LEFT_JOYCON;
        if (left) {
            r[0] = (uint8_t)(((b & JC_BTN_DOWN) ? 0x01 : 0) | ((b & JC_BTN_RIGHT) ? 0x02 : 0) |
                             ((b & JC_BTN_LEFT) ? 0x04 : 0) | ((b & JC_BTN_UP) ? 0x08 : 0) |
                             ((b & JC_BTN_L_SL) ? 0x10 : 0) | ((b & JC_BTN_L_SR) ? 0x20 : 0));
            r[2] = stick_hat(in->lx, in->ly);
        } else {
            r[0] = (uint8_t)(((b & JC_BTN_B) ? 0x01 : 0) | ((b & JC_BTN_A) ? 0x02 : 0) |
                             ((b & JC_BTN_Y) ? 0x04 : 0) | ((b & JC_BTN_X) ? 0x08 : 0) |
                             ((b & JC_BTN_R_SL) ? 0x10 : 0) | ((b & JC_BTN_R_SR) ? 0x20 : 0));
            r[2] = stick_hat(in->rx, in->ry);
        }
        r[1] = (uint8_t)(((b & (left ? JC_BTN_L : JC_BTN_R)) ? 0x40 : 0) |
                         ((b & (left ? JC_BTN_ZL : JC_BTN_ZR)) ? 0x80 : 0));
        for (int i = 3; i < JC_SIMPLE_REPORT_LEN; i++) {
            r[i] = (i % 2 == 0) ? 0x80 : 0x00;
        }
    }
    r[1] |= (uint8_t)(((b & JC_BTN_MINUS) ? 0x01 : 0) | ((b & JC_BTN_PLUS) ? 0x02 : 0) |
                      ((b & JC_BTN_LSTICK) ? 0x04 : 0) | ((b & JC_BTN_RSTICK) ? 0x08 : 0) |
                      ((b & JC_BTN_HOME) ? 0x10 : 0) | ((b & JC_BTN_CAPTURE) ? 0x20 : 0));
}

static void send_simple_report(jc_ctx_t *c)
{
    snapshot_input(c);
    fill_simple_report(c, c->report);
    send(c, JC_IN_SIMPLE, JC_SIMPLE_REPORT_LEN);
}

#define NFC_RESULT_TIMEOUT_MS 100
#define PACE_SKIP_ON_FAIL 2
#define PACE_MAX_EXTRA_MS 15
#define PACE_RECOVER_AFTER 50

static void nfc_save(const jc_ctx_t *c, jc_nfc_step_t *s)
{
    memset(s, 0, sizeof(*s)); /* padding too: steps are compared with memcmp */
    s->action = c->nfc.action;
    s->first_poll_sent = c->nfc.first_poll_sent;
    s->remove_frames = c->nfc.remove_frames;
    s->auto_move_at_ms = c->nfc.auto_move_at_ms;
    s->last_write_packet = c->nfc.last_write_packet;
    s->ack_seq = c->nfc.ack_seq;
}

static void nfc_restore(jc_ctx_t *c, const jc_nfc_step_t *s)
{
    c->nfc.action = s->action;
    c->nfc.first_poll_sent = s->first_poll_sent;
    c->nfc.remove_frames = s->remove_frames;
    c->nfc.auto_move_at_ms = s->auto_move_at_ms;
    c->nfc.last_write_packet = s->last_write_packet;
    c->nfc.ack_seq = s->ack_seq;
}

static void send_full_report(jc_ctx_t *c, uint32_t now)
{
    const bool nfc = c->input_mode == JC_IN_NFC_IR;
    const uint16_t len = nfc ? JC_NFC_REPORT_LEN : JC_FULL_REPORT_LEN;
    uint32_t dt = now - c->last_full_report_ms;
    c->last_full_report_ms = now;

    snapshot_input(c);
    memset(c->report, 0, len);
    fill_standard_header(c, c->report);
    jc_imu_fill(c, &c->report[12], dt, now);
    if (!nfc) {
        send(c, JC_IN_FULL, len);
        return;
    }

    /* Building the MCU section advances the NFC state machine (status ->
     * polling -> tag data part 1 -> part 2 ...). If the report doesn't reach
     * the console, it never sees that step: roll back and repeat it. Keep one
     * NFC report in flight so a late failure can be undone in order. */
    if (c->nfc_in_flight) {
        if (now - c->nfc_sent_ms < NFC_RESULT_TIMEOUT_MS) {
            return; /* wait for the previous step's result */
        }
        c->nfc_in_flight = false; /* no result: assume it went out */
    }
    jc_nfc_step_t before;
    nfc_save(c, &before);
    jc_nfc_fill_report(c, c->report, now);
    if (!send(c, JC_IN_NFC_IR, len)) {
        nfc_restore(c, &before);
        return;
    }
    c->nfc_in_flight = true;
    c->nfc_sent_ms = now;
    c->nfc_before = before;
    nfc_save(c, &c->nfc_after);
}

void jc_on_report_result(jc_ctx_t *ctx, uint8_t report_id, bool ok)
{
    if (report_id != JC_IN_FULL && report_id != JC_IN_NFC_IR) {
        return;
    }
    /* A failure means the send queue is full: the console polls us less often
     * than we report (in games it gives each controller one slot every 15 ms,
     * and slots get lost). Let the queue drain and slow down a little; speed
     * up again while everything gets through. A short queue is also what
     * keeps input lag low. */
    if (report_id != JC_IN_FULL) {
        /* NFC mode: the console needs MCU answers quickly; lost steps are
         * repeated below instead of slowing down. */
    } else if (!ok) {
        ctx->pace_ok_streak = 0;
        ctx->pace_skip = PACE_SKIP_ON_FAIL;
        if (ctx->pace_extra_ms < PACE_MAX_EXTRA_MS) {
            ctx->pace_extra_ms++;
        }
    } else if (++ctx->pace_ok_streak >= PACE_RECOVER_AFTER) {
        ctx->pace_ok_streak = 0;
        if (ctx->pace_extra_ms > 0) {
            ctx->pace_extra_ms--;
        }
    }

    if (report_id != JC_IN_NFC_IR || !ctx->nfc_in_flight) {
        return;
    }
    ctx->nfc_in_flight = false;
    if (ok) {
        return;
    }
    /* Undo the lost step, unless the console has moved the state machine on
     * since (a new command): then its request wins. */
    jc_nfc_step_t now;
    nfc_save(ctx, &now);
    if (memcmp(&now, &ctx->nfc_after, sizeof(now)) == 0) {
        nfc_restore(ctx, &ctx->nfc_before);
    }
}

/* ------------------------------------------------------------------------ */
/* Output reports                                                           */

static float rumble_channel(const uint8_t *ch)
{
    /* High band amplitude lives in byte 1 (bit 0 = frequency msb), low band
     * amplitude in byte 3 as (encoded / 2) + 0x40. Use the stronger band. */
    int hf = ch[1] & 0xFE;
    int lf = ((ch[3] & 0x7F) - 0x40) * 2;
    int idx = hf > lf ? hf : lf;
    float amp;
    if (idx >= 32) {
        amp = powf(2.0f, idx / 32.0f) / 8.7f;
    } else if (idx >= 16) {
        amp = powf(2.0f, idx / 16.0f) / 17.0f;
    } else {
        return 0.0f;
    }
    return amp > 1.0f ? 1.0f : amp;
}

static void handle_rumble(jc_ctx_t *c, const uint8_t *d, uint16_t len)
{
    if (len < 9 || !c->vibration_enabled || !c->cb.rumble) {
        return;
    }
    float l = rumble_channel(&d[1]);
    float r = rumble_channel(&d[5]);
    float amp = l > r ? l : r;
    if (fabsf(amp - c->last_rumble) > 0.01f || (amp == 0.0f && c->last_rumble != 0.0f)) {
        c->last_rumble = amp;
        c->cb.rumble(c->cb.user, amp);
    }
}

static void set_input_mode(jc_ctx_t *c, uint8_t mode)
{
    c->input_mode = mode;
    c->nfc_in_flight = false;
    if (mode != JC_IN_NFC_IR) {
        c->nfc.mcu_state = JC_MCU_NOT_INITIALIZED;
        c->nfc.action = JC_NFC_NONE;
    }
}

static void handle_subcommand(jc_ctx_t *c, const uint8_t *d, uint16_t len, uint32_t now)
{
    if (len < 10) {
        JC_LOGW("short subcommand report (%u bytes)", len);
        return;
    }
    const uint8_t sub = d[9];
    const uint8_t *arg = &d[10];
    const uint16_t arg_len = (uint16_t)(len - 10);
#define ARG(i) ((uint16_t)(i) < arg_len ? arg[i] : 0)

    uint8_t *r = c->report;
    uint8_t *out = &r[14]; /* reply payload, 34 bytes */

    snapshot_input(c);
    memset(r, 0, JC_FULL_REPORT_LEN);
    fill_standard_header(c, r);
    r[12] = ACK_OK;
    r[13] = sub;

    switch (sub) {
    case 0x00: /* get only controller state */
        out[0] = 0x03;
        break;

    case 0x01: /* Bluetooth manual pairing */
        if (ARG(0) == 0x01) {
            r[12] = 0x81;
            out[0] = 0x01;
            for (int i = 0; i < 6; i++) {
                out[1 + i] = c->mac[5 - i]; /* little endian */
            }
        } else if (ARG(0) == 0x02) {
            r[12] = 0x81;
            memset(out, 0xAA, 16); /* all-zero LTK XOR 0xAA */
        }
        break;

    case 0x02: /* request device info */
        r[12] = 0x82;
        out[0] = 0x04; /* firmware 4.33 */
        out[1] = 0x21;
        out[2] = (uint8_t)c->type;
        out[3] = 0x02;
        memcpy(&out[4], c->mac, 6); /* big endian */
        out[10] = 0x01;
        out[11] = c->spi_factory[0x1B]; /* use colors from SPI */
        break;

    case 0x03: { /* set input report mode */
        uint8_t mode = ARG(0);
        if (mode == JC_IN_FULL || mode == JC_IN_NFC_IR) {
            bool was_full = in_full_mode(c);
            set_input_mode(c, mode);
            c->handshake_left = 0;
            if (!was_full) {
                c->next_report_ms = now;
                c->last_full_report_ms = now;
            }
            JC_LOGI("input report mode 0x%02x", mode);
        } else if (mode == JC_IN_SIMPLE) {
            set_input_mode(c, mode);
            c->handshake_left = 0;
            JC_LOGI("input report mode: simple HID");
        } else {
            JC_LOGW("unsupported input report mode 0x%02x", mode);
        }
        break;
    }

    case 0x04: /* trigger buttons elapsed time */
        r[12] = 0x83;
        break;

    case 0x08: /* set shipment low power state */
        c->spi_shipment = ARG(0) ? 0x01 : 0xFF;
        break;

    case 0x10: { /* SPI flash read */
        const uint8_t addr_bytes[4] = {ARG(0), ARG(1), ARG(2), ARG(3)};
        uint32_t addr = le32(addr_bytes);
        uint8_t n = ARG(4);
        if (n > SPI_MAX_TRANSFER) {
            n = SPI_MAX_TRANSFER;
        }
        r[12] = 0x90;
        jc_put_le32(&out[0], addr);
        out[4] = n;
        jc_spi_read(c, addr, &out[5], n);
        JC_LOGD("SPI read 0x%05lx len %u", (unsigned long)addr, n);
        break;
    }

    case 0x11: { /* SPI flash write */
        if (arg_len >= 5) {
            uint32_t addr = le32(arg);
            uint8_t n = arg[4];
            uint16_t avail = (uint16_t)(arg_len - 5);
            if (n > avail) {
                n = (uint8_t)avail;
            }
            if (n > SPI_MAX_TRANSFER) {
                n = SPI_MAX_TRANSFER;
            }
            jc_spi_write(c, addr, &arg[5], n);
            JC_LOGI("SPI write 0x%05lx len %u", (unsigned long)addr, n);
        }
        out[0] = 0x00; /* success */
        break;
    }

    case 0x12: { /* SPI sector erase (4 KiB) */
        if (arg_len >= 4) {
            uint32_t base = le32(arg) & ~0xFFFUL;
            uint8_t ff[SPI_MAX_TRANSFER];
            memset(ff, 0xFF, sizeof(ff));
            for (uint32_t a = base; a < base + 0x1000; a += sizeof(ff)) {
                uint32_t n = base + 0x1000 - a;
                jc_spi_write(c, a, ff, (uint8_t)(n < sizeof(ff) ? n : sizeof(ff)));
            }
        }
        out[0] = 0x00;
        break;
    }

    case 0x21: { /* set NFC/IR MCU configuration */
        r[12] = 0xA0;
        jc_nfc_fill_mcu_status(c, out);
        uint8_t mcu_cmd = ARG(0), mcu_sub = ARG(1), mode = ARG(2);
        JC_LOGI("MCU config %02x %02x mode %u", mcu_cmd, mcu_sub, mode);
        if (mcu_cmd == 0x21 && mcu_sub == 0x00) {
            if (mode == 0x00) {
                c->nfc.mcu_state = JC_MCU_STANDBY;
            } else if (mode == 0x04) {
                c->nfc.mcu_state = JC_MCU_NFC;
            } else {
                JC_LOGW("unsupported MCU mode %u", mode);
            }
        } else {
            JC_LOGW("unsupported MCU config %02x %02x", mcu_cmd, mcu_sub);
        }
        r[47] = jc_crc8(&r[14], 33);
        break;
    }

    case 0x22: /* set NFC/IR MCU state */
        JC_LOGI("MCU state set %u", ARG(0));
        if (ARG(0) == 0x00) {
            c->nfc.mcu_state = JC_MCU_STANDBY;
        } else if (ARG(0) == 0x01) {
            c->nfc.action = JC_NFC_NONE;
            c->nfc.mcu_state = JC_MCU_STANDBY;
        } else {
            JC_LOGW("unsupported MCU state %u", ARG(0));
        }
        break;

    case 0x30: /* set player lights */
        c->player_lights = ARG(0);
        JC_LOGI("player lights 0x%02x", c->player_lights);
        if (c->cb.player_lights) {
            c->cb.player_lights(c->cb.user, c->player_lights);
        }
        break;

    case 0x31: /* get player lights */
        r[12] = 0xB0;
        out[0] = c->player_lights;
        break;

    case 0x40: { /* enable 6-axis sensor */
        uint8_t m = ARG(0);
        jc_imu_mode_t mode = m == 0x01 ? JC_IMU_STANDARD
                             : (m >= 0x02 && m <= 0x05) ? JC_IMU_QUATERNION
                                                       : JC_IMU_OFF;
        if (mode != c->imu_mode) {
            jc_imu_reset(c);
        }
        c->imu_mode = mode;
        JC_LOGI("IMU mode %u", (unsigned)mode);
        break;
    }

    case 0x43: /* read IMU registers: echo address/count, zero data */
        r[12] = 0xC0;
        out[0] = ARG(0);
        out[1] = ARG(1);
        break;

    case 0x48: /* enable vibration */
        c->vibration_enabled = ARG(0) != 0;
        JC_LOGI("vibration %s", c->vibration_enabled ? "on" : "off");
        break;

    case 0x50: /* get regulated voltage */
        r[12] = 0xD0;
        jc_put_le16(out, 0x0618);
        break;

    case 0x05: /* get page list state */
    case 0x06: /* set HCI state */
    case 0x07: /* reset pairing info */
    case 0x20: /* reset NFC/IR MCU */
    case 0x24: /* set unknown data */
    case 0x25: /* reset unknown data */
    case 0x38: /* set HOME light */
    case 0x41: /* set IMU sensitivity */
    case 0x42: /* write IMU registers */
        break;

    default:
        JC_LOGW("unknown subcommand 0x%02x", sub);
        break;
    }
#undef ARG

    send(c, JC_IN_SUBCMD_REPLY, JC_FULL_REPORT_LEN);
}

void jc_handle_output(jc_ctx_t *ctx, uint8_t report_id, const uint8_t *data, uint16_t len,
                      uint32_t now_ms)
{
    switch (report_id) {
    case JC_OUT_RUMBLE_SUBCMD:
        handle_rumble(ctx, data, len);
        handle_subcommand(ctx, data, len, now_ms);
        break;
    case JC_OUT_RUMBLE_ONLY:
        handle_rumble(ctx, data, len);
        break;
    case JC_OUT_MCU_REQUEST:
        handle_rumble(ctx, data, len);
        jc_nfc_handle_mcu_request(ctx, data, len);
        break;
    case JC_OUT_MCU_FW_UPDATE:
        break;
    default:
        JC_LOGW("unknown output report 0x%02x (%u bytes)", report_id, len);
        break;
    }
}

/* ------------------------------------------------------------------------ */
/* Lifecycle and pacing                                                     */

void jc_init(jc_ctx_t *ctx, jc_type_t type, const uint8_t mac[6],
             const jc_colors_t *colors, const jc_callbacks_t *cb)
{
    memset(ctx, 0, sizeof(*ctx));
    ctx->type = type;
    ctx->cb = *cb;
    memcpy(ctx->mac, mac, 6);
    ctx->report_interval_ms = 15;
    ctx->handshake_delay_ms = 1000;
    ctx->input_mode = JC_IN_SIMPLE;

    memcpy(ctx->spi_factory, jc_factory_spi(type), JC_SPI_FACTORY_SIZE);
    memset(ctx->spi_user, 0xFF, JC_SPI_USER_SIZE);
    ctx->spi_shipment = 0xFF;
    if (colors) {
        apply_colors(ctx, colors);
    }
    jc_imu_load_calibration(ctx);
    jc_imu_reset(ctx);
    jc_nfc_reset(ctx);
}

void jc_set_timing(jc_ctx_t *ctx, uint32_t report_interval_ms, uint32_t handshake_delay_ms)
{
    ctx->report_interval_ms = report_interval_ms ? report_interval_ms : 15;
    ctx->handshake_delay_ms = handshake_delay_ms;
}

void jc_on_connected(jc_ctx_t *ctx, uint32_t now_ms)
{
    ctx->connected = true;
    ctx->input_mode = JC_IN_SIMPLE;
    ctx->handshake_left = HANDSHAKE_REPORTS;
    ctx->next_report_ms = now_ms + ctx->handshake_delay_ms;
    ctx->last_full_report_ms = now_ms;
    ctx->timer = 0;
    ctx->player_lights = 0;
    ctx->vibration_enabled = false;
    ctx->last_rumble = 0.0f;
    ctx->imu_mode = JC_IMU_OFF;
    jc_imu_reset(ctx);
    jc_nfc_reset(ctx);
}

void jc_on_disconnected(jc_ctx_t *ctx)
{
    ctx->connected = false;
    ctx->input_mode = JC_IN_SIMPLE;
    ctx->handshake_left = 0;
    ctx->nfc_in_flight = false;
    ctx->pace_extra_ms = 0;
    ctx->pace_skip = 0;
    ctx->pace_ok_streak = 0;
    if (ctx->last_rumble != 0.0f && ctx->cb.rumble) {
        ctx->cb.rumble(ctx->cb.user, 0.0f);
    }
    ctx->last_rumble = 0.0f;
    if (ctx->player_lights && ctx->cb.player_lights) {
        ctx->cb.player_lights(ctx->cb.user, 0);
    }
    ctx->player_lights = 0;
}

uint32_t jc_poll(jc_ctx_t *ctx, uint32_t now_ms)
{
    if (!ctx->connected) {
        return 1000;
    }

    if (ctx->nfc.action == JC_NFC_DISCOVERY_AUTO_MOVE &&
        jc_time_reached(now_ms, ctx->nfc.auto_move_at_ms)) {
        JC_LOGI("NFC: auto move to polling");
        ctx->nfc.action = JC_NFC_START_POLLING;
    }

    if (jc_time_reached(now_ms, ctx->next_report_ms)) {
        if (in_full_mode(ctx)) {
            const bool paced = ctx->input_mode == JC_IN_FULL;
            const uint32_t extra = paced ? ctx->pace_extra_ms : 0;
            if (paced && ctx->pace_skip > 0) {
                ctx->pace_skip--; /* let queued reports drain */
            } else {
                send_full_report(ctx, now_ms);
            }
            ctx->next_report_ms += ctx->report_interval_ms + extra;
            /* fell behind (e.g. link congestion): don't burst to catch up */
            if (jc_time_reached(now_ms, ctx->next_report_ms)) {
                ctx->next_report_ms = now_ms + ctx->report_interval_ms + extra;
            }
        } else if (ctx->handshake_left > 0) {
            send_simple_report(ctx);
            ctx->handshake_left--;
            ctx->next_report_ms = now_ms + HANDSHAKE_INTERVAL_MS;
        } else {
            ctx->next_report_ms = now_ms + 1000;
        }
    }

    int32_t wait = (int32_t)(ctx->next_report_ms - now_ms);
    return wait > 0 ? (uint32_t)wait : 0;
}
