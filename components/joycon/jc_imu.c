/*
 * jc_imu.c - 6-axis data for the full input reports.
 *
 * Standard mode (subcommand 0x40 arg 0x01): three raw accel/gyro samples.
 * Quaternion mode (arg 0x02..0x05): "packing mode 2", a running orientation
 * quaternion plus accelerometer samples. Port of JoyConDroid's
 * QuaternionPacker.java.
 *
 * Raw scaling follows the calibration stored in the emulated SPI flash
 * (user calibration at 0x8026 if present, else factory at 0x6020):
 *   accel: raw = g   * (sensitivity - origin) / 4
 *   gyro:  raw = dps * (sensitivity - offset) / 936 + offset
 */
#include <math.h>

#include "jc_internal.h"

static int16_t clamp16(float v)
{
    if (v > 32767.0f) {
        return 32767;
    }
    if (v < -32768.0f) {
        return -32768;
    }
    return (int16_t)lroundf(v);
}

void jc_imu_load_calibration(jc_ctx_t *ctx)
{
    uint8_t magic[2];
    uint8_t cal[24];

    jc_spi_read(ctx, 0x8026, magic, 2);
    bool user = (magic[0] == 0xB2 && magic[1] == 0xA1) || (magic[0] == 0xA1 && magic[1] == 0xB2);
    jc_spi_read(ctx, user ? 0x8028 : 0x6020, cal, sizeof(cal));

    for (int i = 0; i < 3; i++) {
        int16_t acc_origin = (int16_t)jc_le16(&cal[i * 2]);
        int16_t acc_sens = (int16_t)jc_le16(&cal[6 + i * 2]);
        int16_t gyro_off = (int16_t)jc_le16(&cal[12 + i * 2]);
        int16_t gyro_sens = (int16_t)jc_le16(&cal[18 + i * 2]);

        float as = (acc_sens - acc_origin) / 4.0f;
        float gs = (gyro_sens - gyro_off) / 936.0f;
        bool sane = as > 1000.0f && gs > 1.0f;
        ctx->acc_scale[i] = sane ? as : 4096.0f;
        ctx->gyro_scale[i] = sane ? gs : 14.247f;
        ctx->gyro_offset[i] = sane ? gyro_off : 0;
    }
}

void jc_imu_reset(jc_ctx_t *ctx)
{
    ctx->quat[0] = 0.0f;
    ctx->quat[1] = 0.0f;
    ctx->quat[2] = 0.0f;
    ctx->quat[3] = 1.0f;
}

/* Integrates one gyro reading (rad/s) over dt seconds into the running
 * quaternion, using the Taylor-series approximation from QuaternionPacker. */
static void integrate_gyro(float *q, float gx, float gy, float gz, float dt)
{
    float ax = gx * dt, ay = gy * dt, az = gz * dt;
    float n2 = ax * ax + ay * ay + az * az;
    float vec = n2 * n2 / 3840.0f - n2 / 48.0f + 0.5f;
    float sca = n2 * n2 / 384.0f - n2 / 8.0f + 1.0f;
    float dx = ax * vec, dy = ay * vec, dz = az * vec, dw = sca;

    float qx = q[0], qy = q[1], qz = q[2], qw = q[3];
    q[0] = qw * dx + qx * dw + qy * dz - qz * dy;
    q[1] = qw * dy + qy * dw + qz * dx - qx * dz;
    q[2] = qw * dz + qz * dw + qx * dy - qy * dx;
    q[3] = qw * dw - qx * dx - qy * dy - qz * dz;

    float len = sqrtf(q[0] * q[0] + q[1] * q[1] + q[2] * q[2] + q[3] * q[3]);
    if (len > 1e-10f) {
        for (int i = 0; i < 4; i++) {
            q[i] /= len;
        }
    }
}

static int32_t clamp21(int32_t v)
{
    return v < -1048576 ? -1048576 : (v > 1048575 ? 1048575 : v);
}

static void put_accel(uint8_t *p, const int16_t *acc)
{
    for (int i = 0; i < 3; i++) {
        jc_put_le16(&p[i * 2], (uint16_t)acc[i]);
    }
}

/* 36-byte packing mode 2 block: the largest quaternion component is
 * dropped, the other three are 21-bit fixed point (2^20 = 1.0). */
static void pack_quaternion(const float *q, uint8_t *out, const int16_t *acc, uint32_t now_ms)
{
    int max_idx = 3;
    float max_abs = fabsf(q[3]);
    for (int i = 0; i < 3; i++) {
        if (fabsf(q[i]) > max_abs) {
            max_abs = fabsf(q[i]);
            max_idx = i;
        }
    }
    float sign = q[max_idx] >= 0.0f ? 1.0f : -1.0f;
    uint32_t c0 = (uint32_t)clamp21((int32_t)lroundf(q[(max_idx + 1) & 3] * sign * 1048576.0f)) & 0x1FFFFF;
    uint32_t c1 = (uint32_t)clamp21((int32_t)lroundf(q[(max_idx + 2) & 3] * sign * 1048576.0f)) & 0x1FFFFF;
    uint32_t c2 = (uint32_t)clamp21((int32_t)lroundf(q[(max_idx + 3) & 3] * sign * 1048576.0f)) & 0x1FFFFF;

    put_accel(&out[0], acc);
    jc_put_le32(&out[6], 2u | ((uint32_t)max_idx << 2) | (c0 << 4) | ((c1 & 0x7F) << 25));
    jc_put_le16(&out[10], (uint16_t)(((c1 >> 7) & 0x3FFF) | ((c2 & 0x3) << 14)));
    put_accel(&out[12], acc);
    jc_put_le32(&out[18], (c2 >> 2) & 0x7FFFF); /* + delta_last_first_0 = 0 */
    jc_put_le16(&out[22], 0);
    put_accel(&out[24], acc);
    uint32_t ts = now_ms & 0x7FF; /* 11-bit timestamp */
    jc_put_le32(&out[30], (ts & 1u) << 31);
    jc_put_le16(&out[34], (uint16_t)(((ts >> 1) & 0x3FF) | (3u << 10))); /* count = 3 */
}

void jc_imu_fill(jc_ctx_t *ctx, uint8_t *out, uint32_t dt_ms, uint32_t now_ms)
{
    memset(out, 0, 36);
    if (ctx->imu_mode == JC_IMU_OFF) {
        return;
    }

    const jc_motion_t *m = &ctx->input.motion;
    int16_t acc[3], gyro[3];
    for (int i = 0; i < 3; i++) {
        acc[i] = clamp16(m->accel_g[i] * ctx->acc_scale[i]);
        gyro[i] = clamp16(m->gyro_dps[i] * ctx->gyro_scale[i] + ctx->gyro_offset[i]);
    }

    if (ctx->imu_mode == JC_IMU_STANDARD) {
        for (int s = 0; s < 3; s++) {
            put_accel(&out[s * 12], acc);
            put_accel(&out[s * 12 + 6], gyro);
        }
        return;
    }

    if (dt_ms == 0 || dt_ms > 500) {
        dt_ms = ctx->report_interval_ms;
    }
    const float d2r = 0.017453292519943f;
    integrate_gyro(ctx->quat, m->gyro_dps[0] * d2r, m->gyro_dps[1] * d2r, m->gyro_dps[2] * d2r,
                   dt_ms / 1000.0f);
    pack_quaternion(ctx->quat, out, acc, now_ms);
}
