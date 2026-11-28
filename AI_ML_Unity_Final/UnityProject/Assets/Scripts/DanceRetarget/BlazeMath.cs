using UnityEngine;

/// <summary>Small vector / quaternion helpers shared by the BlazePose retargeting code.</summary>
public static class BlazeMath
{
    public static Vector3 SafeNormalize(Vector3 v, Vector3 fallback)
    {
        float magnitude = v.magnitude;
        return magnitude > 1e-6f ? v / magnitude : fallback;
    }

    /// <summary>Removes from v its component along a unit axis.</summary>
    public static Vector3 Orthogonal(Vector3 v, Vector3 unitAxis)
    {
        return v - unitAxis * Vector3.Dot(v, unitAxis);
    }

    /// <summary>Unit vector perpendicular to unitAxis, as close to hint as possible (never zero).</summary>
    public static Vector3 OrthogonalUnit(Vector3 hint, Vector3 unitAxis)
    {
        Vector3 result = Orthogonal(hint, unitAxis);
        if (result.sqrMagnitude < 1e-8f)
        {
            result = Orthogonal(Mathf.Abs(unitAxis.y) < 0.9f ? Vector3.up : Vector3.right, unitAxis);
        }
        return result.normalized;
    }

    /// <summary>LookRotation that tolerates a zero forward or an up vector parallel to forward.</summary>
    public static Quaternion Look(Vector3 forward, Vector3 up)
    {
        forward = SafeNormalize(forward, Vector3.forward);
        return Quaternion.LookRotation(forward, OrthogonalUnit(up, forward));
    }

    /// <summary>Frame whose local X axis is exactly x; local Y is upHint made perpendicular to it.</summary>
    public static Quaternion FrameXExact(Vector3 x, Vector3 upHint)
    {
        x = SafeNormalize(x, Vector3.right);
        Vector3 y = OrthogonalUnit(upHint, x);
        return Quaternion.LookRotation(Vector3.Cross(x, y), y);
    }

    /// <summary>Frame whose local Y axis is exactly y; local X is xHint made perpendicular to it.</summary>
    public static Quaternion FrameYExact(Vector3 y, Vector3 xHint)
    {
        y = SafeNormalize(y, Vector3.up);
        Vector3 x = OrthogonalUnit(xHint, y);
        return Quaternion.LookRotation(Vector3.Cross(x, y), y);
    }

    /// <summary>Frame whose local X axis is exactly x; local Z is forwardHint made perpendicular to it.</summary>
    public static Quaternion FrameXForward(Vector3 x, Vector3 forwardHint)
    {
        x = SafeNormalize(x, Vector3.right);
        Vector3 z = OrthogonalUnit(forwardHint, x);
        return Quaternion.LookRotation(z, Vector3.Cross(z, x));
    }

    public static Quaternion Normalize(Quaternion q)
    {
        float magnitude = Mathf.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
        if (magnitude < 1e-8f) return Quaternion.identity;
        return new Quaternion(q.x / magnitude, q.y / magnitude, q.z / magnitude, q.w / magnitude);
    }

    /// <summary>Splits q into swing * twist, where twist turns about unitAxis only.</summary>
    public static void SwingTwist(Quaternion q, Vector3 unitAxis, out Quaternion swing, out Quaternion twist)
    {
        Vector3 projection = unitAxis * Vector3.Dot(new Vector3(q.x, q.y, q.z), unitAxis);
        twist = Normalize(new Quaternion(projection.x, projection.y, projection.z, q.w));
        swing = q * Quaternion.Inverse(twist);
    }

    /// <summary>Signed angle in degrees (-180..180] of a pure twist about unitAxis.</summary>
    public static float TwistAngle(Quaternion twist, Vector3 unitAxis)
    {
        float sine = Vector3.Dot(new Vector3(twist.x, twist.y, twist.z), unitAxis);
        float angle = 2f * Mathf.Atan2(sine, twist.w) * Mathf.Rad2Deg;
        while (angle > 180f) angle -= 360f;
        while (angle <= -180f) angle += 360f;
        return angle;
    }

    public static float WrapDegrees(float angle)
    {
        while (angle > 180f) angle -= 360f;
        while (angle <= -180f) angle += 360f;
        return angle;
    }

    /// <summary>Smoothstep that goes from 0 at 'from' to 1 at 'to' (works in either direction).</summary>
    public static float Ramp(float from, float to, float value)
    {
        return Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(from, to, value));
    }

    /// <summary>Catmull-Rom through unit quaternions that already share a hemisphere, renormalised.</summary>
    public static Quaternion Cubic(Quaternion a, Quaternion b, Quaternion c, Quaternion d, float t)
    {
        float t2 = t * t, t3 = t2 * t;
        float wa = 0.5f * (-t + 2f * t2 - t3);
        float wb = 0.5f * (2f - 5f * t2 + 3f * t3);
        float wc = 0.5f * (t + 4f * t2 - 3f * t3);
        float wd = 0.5f * (-t2 + t3);
        return Normalize(new Quaternion(
            wa * a.x + wb * b.x + wc * c.x + wd * d.x,
            wa * a.y + wb * b.y + wc * c.y + wd * d.y,
            wa * a.z + wb * b.z + wc * c.z + wd * d.z,
            wa * a.w + wb * b.w + wc * c.w + wd * d.w));
    }

    public static Vector3 Cubic(Vector3 a, Vector3 b, Vector3 c, Vector3 d, float t)
    {
        float t2 = t * t, t3 = t2 * t;
        return 0.5f * ((2f * b) + (-a + c) * t + (2f * a - 5f * b + 4f * c - d) * t2 + (-a + 3f * b - 3f * c + d) * t3);
    }

    /// <summary>Gaussian-weighted average of a quaternion track (hemisphere-aligned, renormalised).</summary>
    public static void SmoothQuaternions(Quaternion[] track, float sigma)
    {
        int n = track.Length;
        for (int i = 1; i < n; i++)
        {
            if (Quaternion.Dot(track[i], track[i - 1]) < 0f)
                track[i] = new Quaternion(-track[i].x, -track[i].y, -track[i].z, -track[i].w);
        }
        if (sigma < 0.05f || n < 3) return;

        int radius = Mathf.Max(1, Mathf.CeilToInt(3f * sigma));
        var kernel = new float[2 * radius + 1];
        for (int k = -radius; k <= radius; k++) kernel[k + radius] = Mathf.Exp(-0.5f * (k / sigma) * (k / sigma));
        var source = (Quaternion[])track.Clone();
        for (int t = 0; t < n; t++)
        {
            float x = 0, y = 0, z = 0, w = 0;
            int lo = Mathf.Max(0, t - radius), hi = Mathf.Min(n - 1, t + radius);
            for (int i = lo; i <= hi; i++)
            {
                float g = kernel[i - t + radius];
                x += g * source[i].x; y += g * source[i].y; z += g * source[i].z; w += g * source[i].w;
            }
            track[t] = Normalize(new Quaternion(x, y, z, w));
        }
    }
}
