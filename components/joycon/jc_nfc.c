/*
 * jc_nfc.c - NFC/IR MCU emulation for amiibo (read and write).
 *
 * Port of JoyConDroid's NfcIrMcu state machine: OutputHandler
 * .handleRequestNfcIrMcuData() (output report 0x11) and InputReport
 * .fillNfcIrData() (the MCU section of input report 0x31).
 *
 * The MCU section starts at byte 48 of the 0x31 report (without report id)
 * and ends with a CRC-8 in the last byte.
 */
#include "jc_internal.h"

#define MCU_FW_MAJOR_HI 0x00
#define MCU_FW_MAJOR_LO 0x08
#define MCU_FW_MINOR_HI 0x00
#define MCU_FW_MINOR_LO 0x1B

#define NFC_OFS 48
#define TAG_REMOVE_FRAMES 4

static const uint8_t k_read_hdr[] = {0x01, 0x00, 0x01, 0x31, 0x02, 0x00, 0x00, 0x00,
                                     0x01, 0x02, 0x00, 0x07};
/* Fixed block between the UID and the tag data, from a real capture. */
static const uint8_t k_read_blob[] = {
    0x00, 0x00, 0x00, 0x00, 0x7D, 0xFD, 0xF0, 0x79, 0x36, 0x51, 0xAB, 0xD7, 0x46, 0x6E, 0x39,
    0xC1, 0x91, 0xBA, 0xBE, 0xB8, 0x56, 0xCE, 0xED, 0xF1, 0xCE, 0x44, 0xCC, 0x75, 0xEA, 0xFB,
    0x27, 0x09, 0x4D, 0x08, 0x7A, 0xE8, 0x03, 0x00, 0x3B, 0x3C, 0x77, 0x78, 0x86, 0x00, 0x00,
};
static const uint8_t k_read_hdr2[] = {0x02, 0x00, 0x09, 0x27};
static const uint8_t k_finished_hdr[] = {0x09, 0x31, 0x04, 0x00, 0x00, 0x00, 0x01,
                                         0x01, 0x02, 0x00, 0x07};
static const uint8_t k_write_setup_hdr[] = {0x3a, 0x00, 0x07, 0x01, 0x00, 0x08, 0x40, 0x02,
                                            0x00, 0x00, 0x00, 0x01, 0x02, 0x00, 0x07};
static const uint8_t k_write_setup_blob[] = {
    0x00, 0x00, 0x00, 0x00, 0xfd, 0xb0, 0xc0, 0xa4, 0x34, 0xc9, 0xbf, 0x31, 0x69, 0x00, 0x30,
    0xaa, 0xef, 0x56, 0x44, 0x4b, 0x0f, 0x60, 0x26, 0x27, 0x36, 0x6d, 0x5a, 0x28, 0x1a, 0xdc,
    0x69, 0x7f, 0xde, 0x0d, 0x6c, 0xbc, 0x01, 0x03, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    0xf1, 0x10, 0xff, 0xee,
};

uint8_t jc_mcu_state_byte(jc_mcu_state_t state)
{
    switch (state) {
    case JC_MCU_NFC:
        return 0x04;
    case JC_MCU_BUSY:
        return 0x06;
    case JC_MCU_NOT_INITIALIZED:
    case JC_MCU_STANDBY:
        return 0x01;
    default:
        return 0x00;
    }
}

void jc_nfc_reset(jc_ctx_t *ctx)
{
    jc_nfc_t *n = &ctx->nfc;
    n->action = JC_NFC_NONE;
    n->mcu_state = JC_MCU_NOT_INITIALIZED;
    n->first_poll_sent = false;
    n->ack_seq = 0;
    n->last_write_packet = false;
    n->remove_frames = 0;
    n->auto_move_at_ms = 0;
    n->write_len = 0;
}

static bool tag_available(const jc_ctx_t *ctx)
{
    return ctx->nfc.amiibo_loaded && ctx->nfc.amiibo_present;
}

/* 7-byte NTAG UID: bytes 0..2 and 4..7 of the dump (byte 3 is a check byte). */
static void put_uid(const jc_ctx_t *ctx, uint8_t *p)
{
    memcpy(p, &ctx->nfc.amiibo[0], 3);
    memcpy(p + 3, &ctx->nfc.amiibo[4], 4);
}

bool jc_amiibo_load(jc_ctx_t *ctx, const uint8_t *data, size_t len)
{
    if (len < 532 || len > 572) {
        JC_LOGE("amiibo image must be 532..572 bytes, got %u", (unsigned)len);
        return false;
    }
    memset(ctx->nfc.amiibo, 0, JC_AMIIBO_SIZE);
    memcpy(ctx->nfc.amiibo, data, len < JC_AMIIBO_SIZE ? len : JC_AMIIBO_SIZE);
    ctx->nfc.amiibo_loaded = true;
    ctx->nfc.amiibo_present = true;
    return true;
}

void jc_amiibo_set_present(jc_ctx_t *ctx, bool present)
{
    ctx->nfc.amiibo_present = present && ctx->nfc.amiibo_loaded;
}

void jc_amiibo_clear(jc_ctx_t *ctx)
{
    ctx->nfc.amiibo_loaded = false;
    ctx->nfc.amiibo_present = false;
    memset(ctx->nfc.amiibo, 0, JC_AMIIBO_SIZE);
}

void jc_nfc_fill_mcu_status(const jc_ctx_t *ctx, uint8_t *out)
{
    out[0] = 0x01;
    out[1] = 0x00;
    out[2] = 0x00;
    out[3] = MCU_FW_MAJOR_HI;
    out[4] = MCU_FW_MAJOR_LO;
    out[5] = MCU_FW_MINOR_HI;
    out[6] = MCU_FW_MINOR_LO;
    out[7] = jc_mcu_state_byte(ctx->nfc.mcu_state);
}

/* ------------------------------------------------------------------------ */
/* Amiibo write (output report 0x11, NFC command 0x08)                      */

static void process_write(jc_ctx_t *ctx, const uint8_t *payload, uint16_t len)
{
    uint8_t *tag = ctx->nfc.amiibo;
    if (!ctx->nfc.amiibo_loaded) {
        JC_LOGW("NFC write: no amiibo loaded");
        return;
    }
    if (len < 22) {
        JC_LOGW("NFC write: payload too short (%u bytes)", len);
        return;
    }

    memcpy(&tag[16], &payload[13], 4); /* apply write lock */
    uint16_t i = 22;
    while (i + 1 < len) {
        uint16_t page = payload[i];
        uint16_t n = payload[i + 1];
        if (page == 0 || n == 0) {
            break;
        }
        uint16_t ofs = (uint16_t)(page * 4);
        if (ofs + n <= JC_AMIIBO_SIZE && i + 2 + n <= len) {
            memcpy(&tag[ofs], &payload[i + 2], n);
        } else {
            JC_LOGW("NFC write: page %u len %u out of bounds, skipped", page, n);
        }
        i = (uint16_t)(i + 2 + n);
    }
    memcpy(&tag[16], &payload[17], 4); /* remove write lock */

    JC_LOGI("NFC write completed");
    if (ctx->cb.amiibo_written) {
        ctx->cb.amiibo_written(ctx->cb.user, tag, JC_AMIIBO_SIZE);
    }
}

static void handle_write_packet(jc_ctx_t *ctx, const uint8_t *d, uint16_t len)
{
    jc_nfc_t *n = &ctx->nfc;
    if (len < 15) {
        return;
    }
    uint8_t seq = d[11];
    uint8_t end = d[13];
    uint16_t plen = d[14];

    if (seq == 0 && end == 0x08) {
        /* single packet write */
        if (len >= 15 + plen) {
            process_write(ctx, &d[15], plen);
        }
        n->ack_seq = 0;
        n->last_write_packet = true;
        n->remove_frames = TAG_REMOVE_FRAMES;
    } else if (seq == (uint8_t)(n->ack_seq + 1)) {
        uint16_t limit = (uint16_t)(15 + plen) < len ? (uint16_t)(15 + plen) : len;
        for (uint16_t i = 15; i < limit && n->write_len < sizeof(n->write_buf); i++) {
            n->write_buf[n->write_len++] = d[i];
        }
        n->ack_seq = seq;
        if (end == 0x08) {
            process_write(ctx, n->write_buf, n->write_len);
            n->write_len = 0;
            n->last_write_packet = true;
            n->remove_frames = TAG_REMOVE_FRAMES;
        }
    } else {
        JC_LOGW("NFC write: unexpected seq %u, expected %u", seq, (uint8_t)(n->ack_seq + 1));
    }
    n->action = JC_NFC_WRITE_ACK;
}

/* ------------------------------------------------------------------------ */
/* Output report 0x11                                                       */

void jc_nfc_handle_mcu_request(jc_ctx_t *ctx, const uint8_t *d, uint16_t len)
{
    jc_nfc_t *n = &ctx->nfc;
    if (len < 11) {
        return;
    }
    const uint8_t sub = d[9];
    const uint8_t cmd = d[10];

    /* Log each change in what the console asks for (it repeats requests). */
    static uint8_t last_sub = 0xFF, last_cmd = 0xFF;
    if (sub != last_sub || cmd != last_cmd) {
        JC_LOGI("MCU request %02x %02x (action %d, mcu %d, tag %s)", sub, cmd, (int)n->action,
                (int)n->mcu_state, tag_available(ctx) ? "on reader" : "off");
        last_sub = sub;
        last_cmd = cmd;
    }

    if (n->action == JC_NFC_READ_TAG || n->action == JC_NFC_READ_TAG_2) {
        return; /* finish streaming the tag first */
    }
    bool in_write = n->action == JC_NFC_WRITE_SETUP || n->action == JC_NFC_WRITE_AWAITING ||
                    n->action == JC_NFC_WRITE_ACK;
    if (in_write && !(sub == 0x02 && cmd == 0x08)) {
        return;
    }

    if (sub == 0x01) { /* request MCU status */
        if (n->action != JC_NFC_READ_FINISHED && n->action != JC_NFC_NONE) {
            return;
        }
        if (ctx->input_mode == JC_IN_FULL && n->amiibo_present) {
            /* Like JoyConDroid: an NFC session (re)starts, lift the amiibo off
             * the reader; it has to be "tapped" again when the game asks. */
            JC_LOGI("NFC: session start, amiibo lifted (tap it when the game asks)");
            n->amiibo_present = false;
        }
        n->action = JC_NFC_REQUEST_STATUS;
    } else if (sub == 0x02) { /* NFC command */
        switch (cmd) {
        case 0x04: /* start tag discovery */
            if (n->action == JC_NFC_NONE || n->action == JC_NFC_REQUEST_STATUS) {
                n->action = JC_NFC_START_DISCOVERY;
            }
            break;
        case 0x01: /* start tag polling */
            n->first_poll_sent = false;
            n->action = JC_NFC_START_POLLING;
            break;
        case 0x02: /* stop polling */
            n->first_poll_sent = false;
            n->action = JC_NFC_NONE;
            break;
        case 0x06: { /* read (UID all zero) or write setup (UID given) */
            bool is_write = false;
            for (uint16_t i = 17; i < 24 && i < len; i++) {
                if (d[i] != 0) {
                    is_write = true;
                    break;
                }
            }
            if (!tag_available(ctx)) {
                JC_LOGW("NFC: read/write requested without an amiibo on the reader");
                n->action = JC_NFC_START_POLLING;
            } else if (is_write) {
                JC_LOGI("NFC: write setup");
                n->write_len = 0;
                n->ack_seq = 0;
                n->last_write_packet = false;
                n->remove_frames = 0;
                n->action = JC_NFC_WRITE_SETUP;
            } else {
                JC_LOGI("NFC: read tag");
                n->action = JC_NFC_READ_TAG;
            }
            break;
        }
        case 0x08: /* write data packet */
            handle_write_packet(ctx, d, len);
            break;
        default:
            JC_LOGW("NFC: unknown command 0x%02x", cmd);
            break;
        }
    } else {
        JC_LOGW("MCU: unknown request 0x%02x", sub);
    }
}

/* ------------------------------------------------------------------------ */
/* Input report 0x31, MCU section                                           */

static void fill_no_tag(uint8_t *r)
{
    static const uint8_t hdr[] = {0x2a, 0x00, 0x05, 0x00, 0x00, 0x09, 0x31, 0x00};
    memcpy(&r[NFC_OFS], hdr, sizeof(hdr));
}

static void fill_write_status(const jc_ctx_t *ctx, uint8_t *r, uint8_t state)
{
    static const uint8_t tail[] = {0x00, 0x00, 0x00, 0x01, 0x02, 0x00, 0x07};
    r[48] = 0x2a;
    r[49] = 0x00;
    r[50] = 0x05;
    r[51] = 0x00;
    r[52] = ctx->nfc.ack_seq;
    r[53] = 0x09;
    r[54] = 0x31;
    r[55] = state;
    memcpy(&r[56], tail, sizeof(tail));
    put_uid(ctx, &r[63]);
}

void jc_nfc_fill_report(jc_ctx_t *ctx, uint8_t *r, uint32_t now_ms)
{
    jc_nfc_t *n = &ctx->nfc;

    /* Every state past discovery needs the tag image. */
    if (!ctx->nfc.amiibo_loaded &&
        (n->action == JC_NFC_READ_TAG || n->action == JC_NFC_READ_TAG_2 ||
         n->action == JC_NFC_READ_FINISHED || n->action == JC_NFC_WRITE_SETUP ||
         n->action == JC_NFC_WRITE_AWAITING || n->action == JC_NFC_WRITE_ACK)) {
        n->action = JC_NFC_NONE;
    }

    switch (n->action) {
    case JC_NFC_NONE:
        fill_no_tag(r);
        break;

    case JC_NFC_REQUEST_STATUS:
        jc_nfc_fill_mcu_status(ctx, &r[NFC_OFS]);
        break;

    case JC_NFC_START_DISCOVERY:
        n->action = JC_NFC_DISCOVERY_AUTO_MOVE;
        n->auto_move_at_ms = now_ms + 2000;
        fill_no_tag(r);
        break;

    case JC_NFC_DISCOVERY_AUTO_MOVE:
        fill_no_tag(r);
        break;

    case JC_NFC_START_POLLING: {
        static const uint8_t hdr[] = {0x2a, 0x00, 0x05, 0x00, 0x00};
        memcpy(&r[48], hdr, sizeof(hdr));
        if (!tag_available(ctx)) {
            r[53] = 0x09;
            r[54] = 0x31;
            r[55] = 0x01;
        } else {
            /* first answer: POLL (0x01), then POLL_AGAIN (0x09) */
            const uint8_t poll[] = {0x09, 0x31, n->first_poll_sent ? 0x09 : 0x01, 0x00,
                                    0x00, 0x00, 0x01, 0x01, 0x02, 0x00, 0x07};
            n->first_poll_sent = true;
            memcpy(&r[53], poll, sizeof(poll));
            if (n->remove_frames > 0) {
                n->remove_frames--; /* zero UID: tag removed after a write */
            } else {
                put_uid(ctx, &r[64]);
            }
        }
        break;
    }

    case JC_NFC_READ_TAG: {
        r[48] = 0x3a;
        r[49] = 0x00;
        r[50] = 0x07;
        memcpy(&r[51], k_read_hdr, sizeof(k_read_hdr));       /* 51..62 */
        put_uid(ctx, &r[63]);                                  /* 63..69 */
        memcpy(&r[70], k_read_blob, sizeof(k_read_blob));     /* 70..114 */
        memcpy(&r[115], ctx->nfc.amiibo, 0xF5);               /* 115..359 */
        n->action = JC_NFC_READ_TAG_2;
        break;
    }

    case JC_NFC_READ_TAG_2:
        r[48] = 0x3a;
        r[49] = 0x00;
        r[50] = 0x07;
        memcpy(&r[51], k_read_hdr2, sizeof(k_read_hdr2));      /* 51..54 */
        memcpy(&r[55], &ctx->nfc.amiibo[0xF5], JC_AMIIBO_SIZE - 0xF5); /* 55..349 */
        n->action = JC_NFC_READ_FINISHED;
        break;

    case JC_NFC_READ_FINISHED:
        r[48] = 0x2a;
        r[49] = 0x00;
        r[50] = 0x05;
        memcpy(&r[53], k_finished_hdr, sizeof(k_finished_hdr)); /* 53..63 */
        put_uid(ctx, &r[64]);
        /* back to polling so the console can start a write (0x06 + UID) */
        n->action = JC_NFC_START_POLLING;
        break;

    case JC_NFC_WRITE_SETUP:
        memcpy(&r[48], k_write_setup_hdr, sizeof(k_write_setup_hdr)); /* 48..62 */
        put_uid(ctx, &r[63]);                                          /* 63..69 */
        memcpy(&r[70], k_write_setup_blob, sizeof(k_write_setup_blob));
        n->action = JC_NFC_WRITE_AWAITING;
        break;

    case JC_NFC_WRITE_AWAITING:
        fill_write_status(ctx, r, 0x04);
        break;

    case JC_NFC_WRITE_ACK:
        if (n->last_write_packet) {
            fill_write_status(ctx, r, 0x05);
            n->action = JC_NFC_WRITE_REMOVE;
        } else {
            fill_write_status(ctx, r, 0x03);
            n->action = JC_NFC_WRITE_AWAITING;
        }
        break;

    case JC_NFC_WRITE_REMOVE:
        fill_no_tag(r);
        if (--n->remove_frames <= 0) {
            n->last_write_packet = false;
            n->ack_seq = 0;
            n->remove_frames = 0;
            n->action = JC_NFC_NONE;
        }
        break;
    }

    r[JC_NFC_REPORT_LEN - 1] = jc_crc8(&r[NFC_OFS], JC_NFC_REPORT_LEN - 1 - NFC_OFS);
}
