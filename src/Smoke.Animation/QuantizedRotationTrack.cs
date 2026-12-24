using System.Numerics;

namespace Smoke.Animation;

/// <summary>
/// Smallest-three 47-bit quantized quaternion packing (<c>ulong</c>) and zero-allocation track sampling.
/// </summary>
public static class QuantizedRotationTrack
{
    private const float Sqrt2 = 1.41421356f;
    private const float InvSqrt2 = 0.70710678f;
    private const int ComponentMax = 32767;
    private const float InvComponentMax = 1f / 32767f;

    /// <summary>Packs a quaternion into 47 bits (2-bit dropped index + three 15-bit smallest components).</summary>
    public static ulong Pack(Quaternion rotation)
    {
        var q = Quaternion.Normalize(rotation);
        var x = q.X;
        var y = q.Y;
        var z = q.Z;
        var w = q.W;

        var ax = MathF.Abs(x);
        var ay = MathF.Abs(y);
        var az = MathF.Abs(z);
        var aw = MathF.Abs(w);

        var largestIndex = 3;
        var largestVal = w;
        var maxAbs = aw;

        if (ax > maxAbs) { largestIndex = 0; largestVal = x; maxAbs = ax; }
        if (ay > maxAbs) { largestIndex = 1; largestVal = y; maxAbs = ay; }
        if (az > maxAbs) { largestIndex = 2; largestVal = z; }

        if (largestVal < 0f)
        {
            x = -x;
            y = -y;
            z = -z;
            w = -w;
        }

        float c0, c1, c2;
        switch (largestIndex)
        {
            case 0: c0 = y; c1 = z; c2 = w; break;
            case 1: c0 = x; c1 = z; c2 = w; break;
            case 2: c0 = x; c1 = y; c2 = w; break;
            default: c0 = x; c1 = y; c2 = z; break;
        }

        var q0 = QuantizeComponent(c0);
        var q1 = QuantizeComponent(c1);
        var q2 = QuantizeComponent(c2);

        return ((ulong)(uint)largestIndex) | (q0 << 2) | (q1 << 17) | (q2 << 32);
    }

    /// <summary>Reconstructs a unit quaternion from a packed 47-bit smallest-three value.</summary>
    public static Quaternion Unpack(ulong packed)
    {
        var largestIndex = (int)(packed & 0x3UL);
        var c0 = DequantizeComponent((packed >> 2) & 0x7FFFUL);
        var c1 = DequantizeComponent((packed >> 17) & 0x7FFFUL);
        var c2 = DequantizeComponent((packed >> 32) & 0x7FFFUL);
        var dropped = MathF.Sqrt(MathF.Max(0f, 1f - c0 * c0 - c1 * c1 - c2 * c2));

        var result = largestIndex switch
        {
            0 => new Quaternion(dropped, c0, c1, c2),
            1 => new Quaternion(c0, dropped, c1, c2),
            2 => new Quaternion(c0, c1, dropped, c2),
            _ => new Quaternion(c0, c1, c2, dropped)
        };
        return Quaternion.Normalize(result);
    }

    /// <summary>Samples a sorted quantized rotation track at <paramref name="time"/> using shortest-arc slerp.</summary>
    public static Quaternion Sample(ReadOnlySpan<float> times, ReadOnlySpan<ulong> packedKeys, float time)
    {
        if (times.IsEmpty || times.Length != packedKeys.Length)
            throw new ArgumentException("Quantized track requires matching non-empty times and packedKeys spans.");

        if (times.Length == 1 || time <= times[0])
            return Unpack(packedKeys[0]);

        var last = times.Length - 1;
        if (time >= times[last])
            return Unpack(packedKeys[last]);

        var lo = 0;
        var hi = last;
        while (lo + 1 < hi)
        {
            var mid = (lo + hi) >> 1;
            if (times[mid] <= time)
                lo = mid;
            else
                hi = mid;
        }

        var span = times[hi] - times[lo];
        if (span <= 1e-7f)
            return Unpack(packedKeys[lo]);

        var t = Math.Clamp((time - times[lo]) / span, 0f, 1f);
        var a = Unpack(packedKeys[lo]);
        var b = Unpack(packedKeys[hi]);
        if (Quaternion.Dot(a, b) < 0f)
            b = Quaternion.Negate(b);
        return Quaternion.Slerp(a, b, t);
    }

    private static ulong QuantizeComponent(float component)
    {
        var normalized = (component * Sqrt2 + 1f) * 0.5f;
        var q = (int)MathF.Round(Math.Clamp(normalized, 0f, 1f) * ComponentMax);
        return (ulong)Math.Clamp(q, 0, ComponentMax);
    }

    private static float DequantizeComponent(ulong quantized) =>
        ((quantized * InvComponentMax) * 2f - 1f) * InvSqrt2;
}
