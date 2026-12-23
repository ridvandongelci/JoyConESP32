using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.Input.Mapping;

/// <summary>
/// Mouse motion → stick or gyro, with the velocity model shared by both.
/// <para>
/// Velocity is counts per millisecond. When a tick has movement, the counts are divided by the time
/// since the previous tick that had movement (if that was within the decay window), otherwise by the
/// tick length. That keeps the speed right for 125/250/500 Hz mice, whose reports don't arrive every
/// 4 ms tick. Between reports the last velocity is held; after <see cref="MouseMotionMapping.DecayMs"/>
/// without movement the output snaps to centre (no smoothing tail, so the camera stops at once).
/// </para>
/// <para>
/// Smoothing is exponential on the velocity: <c>v = v·a + raw·(1−a)</c> with
/// <c>a = Smoothing^(dt / 4 ms)</c>, so it behaves the same at any tick rate. The stick curve then
/// applies sensitivity, the exponent, and the anti-deadzone (so the output reaches the game even for
/// tiny movements).
/// </para>
/// </summary>
internal sealed class MouseMotionFilter
{
    /// <summary>Reference tick for smoothing (ms).</summary>
    public const double ReferenceTickMs = 4.0;

    private float _rawVx, _rawVy;   // last measured velocity, counts/ms
    private float _vx, _vy;         // smoothed velocity
    private TimeSpan? _lastMove;

    /// <summary>Forgets all motion (output returns to centre).</summary>
    public void Reset()
    {
        _rawVx = _rawVy = _vx = _vy = 0;
        _lastMove = null;
    }

    /// <summary>
    /// Updates the velocity estimate. Returns false when the mouse is idle (decayed): output centre/none.
    /// </summary>
    public bool UpdateVelocity(int dx, int dy, TimeSpan now, double dtMs, MouseMotionMapping m, out float vx, out float vy)
    {
        double decayMs = Math.Max(0, m.DecayMs);
        if (dtMs <= 0) dtMs = ReferenceTickMs;

        if (dx != 0 || dy != 0)
        {
            double velDt = dtMs;
            if (_lastMove is { } last)
            {
                double since = (now - last).TotalMilliseconds;
                if (since > dtMs && since <= Math.Max(decayMs, dtMs)) velDt = since;
            }
            _rawVx = (float)(dx / velDt);
            _rawVy = (float)(dy / velDt);
            _lastMove = now;
        }
        else if (_lastMove is null || (now - _lastMove.Value).TotalMilliseconds >= decayMs)
        {
            Reset();
            vx = vy = 0;
            return false;
        }

        float s = Math.Clamp(float.IsFinite(m.Smoothing) ? m.Smoothing : 0f, 0f, 0.95f);
        if (s <= 0f)
        {
            _vx = _rawVx;
            _vy = _rawVy;
        }
        else
        {
            float a = (float)Math.Pow(s, dtMs / ReferenceTickMs);
            _vx = _vx * a + _rawVx * (1 - a);
            _vy = _vy * a + _rawVy * (1 - a);
        }
        vx = _vx;
        vy = _vy;
        return true;
    }

    /// <summary>Mouse → stick tilt (unit circle). Screen +Y (down) maps to stick −Y (down).</summary>
    public StickVector UpdateStick(int dx, int dy, TimeSpan now, double dtMs, MouseMotionMapping m)
    {
        if (!UpdateVelocity(dx, dy, now, dtMs, m, out float vx, out float vy)) return StickVector.Center;
        return Shape(vx, vy, m);
    }

    /// <summary>Applies sensitivity, inversion, the response curve and the anti-deadzone to a velocity.</summary>
    public static StickVector Shape(float vx, float vy, MouseMotionMapping m)
    {
        float sens = Sanitize(m.Sensitivity, 1f);
        float tx = vx * sens;
        float ty = -vy * sens;
        if (m.InvertX) tx = -tx;
        if (m.InvertY) ty = -ty;

        float mag = MathF.Sqrt(tx * tx + ty * ty);
        if (mag <= 1e-6f) return StickVector.Center;

        float exponent = Sanitize(m.Exponent, 1f);
        if (exponent <= 0f) exponent = 1f;
        float curved = MathF.Pow(MathF.Min(mag, 1f), exponent);
        float ad = Math.Clamp(Sanitize(m.AntiDeadzone, 0f), 0f, 0.5f);
        float output = MathF.Min(1f, ad + (1f - ad) * curved);
        return new StickVector(tx / mag * output, ty / mag * output);
    }

    /// <summary>
    /// Mouse → gyro in °/s (controller frame, docs/PROTOCOL.md): moving right turns right (yaw,
    /// negative rotation about +Z); moving up aims up (pitch, negative rotation about +Y).
    /// Rate = counts/ms × Sensitivity × <see cref="MappingEvaluator.GyroBaseScale"/>. Null when idle.
    /// </summary>
    public MotionVector? UpdateGyro(int dx, int dy, TimeSpan now, double dtMs, MouseMotionMapping m)
    {
        if (!UpdateVelocity(dx, dy, now, dtMs, m, out float vx, out float vy)) return null;
        float k = Sanitize(m.Sensitivity, 1f) * MappingEvaluator.GyroBaseScale;
        float yaw = -vx * k;
        float pitch = vy * k;
        if (m.InvertX) yaw = -yaw;
        if (m.InvertY) pitch = -pitch;
        const float max = 2000f; // the IMU's full-scale range
        return new MotionVector(0f, Math.Clamp(pitch, -max, max), Math.Clamp(yaw, -max, max));
    }

    private static float Sanitize(float value, float fallback) => float.IsFinite(value) ? value : fallback;
}
