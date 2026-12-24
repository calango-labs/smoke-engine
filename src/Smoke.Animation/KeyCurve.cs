using System.Numerics;

namespace Smoke.Animation;

/// <summary>How <see cref="KeyCurve"/> picks the slope of the curve at each key.</summary>
public enum KeyTangents : byte
{
    /// <summary>
    /// Non-uniform Catmull-Rom: the slope at a key is the chord between its neighbours, so a smooth path flows
    /// through every key. It can overshoot a key a little between two keys.
    /// </summary>
    Cardinal = 0,

    /// <summary>
    /// Fritsch-Carlson monotone slopes: a value never overshoots its keys and a key that is a local extreme or sits
    /// between equal keys is a stop (zero slope). Use it for angles and weights, where a hold must stay a hold.
    /// </summary>
    Monotone = 1
}

/// <summary>
/// Cubic Hermite curves through keys timed in seconds. Keys are values at strictly increasing times; between two keys
/// the value follows a cubic that meets its neighbours with the same slope, so the curve and its velocity are
/// continuous (C1) everywhere, and the curve rests (zero slope) at the first and last key. Before the first key and
/// after the last the curve holds its end value. Every call is allocation-free, which lets motion code time each body
/// part on its own keys, so parts start and stop at different moments and overlap instead of sharing one easing.
/// </summary>
public static class KeyCurve
{
    /// <summary>The value of a scalar curve through <paramref name="values"/> at <paramref name="times"/>, at <paramref name="time"/>.</summary>
    public static float Sample(ReadOnlySpan<float> times, ReadOnlySpan<float> values, float time, KeyTangents tangents = KeyTangents.Monotone)
    {
        Evaluate(times, values, time, tangents, out var value, out _);
        return value;
    }

    /// <summary>The value and velocity (per second) of a scalar curve.</summary>
    public static void Evaluate(ReadOnlySpan<float> times, ReadOnlySpan<float> values, float time, KeyTangents tangents,
        out float value, out float velocity)
    {
        Locate(times, values.Length, time, out var i, out var u, out var h, out var inside);
        if (!inside)
        {
            value = values[i];
            velocity = 0f;
            return;
        }

        var m0 = Slope(times, values, i, tangents);
        var m1 = Slope(times, values, i + 1, tangents);
        Hermite(values[i], values[i + 1], m0, m1, h, u, out value, out velocity);
    }

    /// <summary>The value of a vector curve; each component follows its own scalar curve.</summary>
    public static Vector3 Sample(ReadOnlySpan<float> times, ReadOnlySpan<Vector3> values, float time, KeyTangents tangents = KeyTangents.Cardinal)
    {
        Evaluate(times, values, time, tangents, out var value, out _);
        return value;
    }

    /// <summary>The position and velocity (per second) of a vector curve.</summary>
    public static void Evaluate(ReadOnlySpan<float> times, ReadOnlySpan<Vector3> values, float time, KeyTangents tangents,
        out Vector3 value, out Vector3 velocity)
    {
        Locate(times, values.Length, time, out var i, out var u, out var h, out var inside);
        if (!inside)
        {
            value = values[i];
            velocity = Vector3.Zero;
            return;
        }

        var m0 = Slope(times, values, i, tangents);
        var m1 = Slope(times, values, i + 1, tangents);
        Hermite(values[i].X, values[i + 1].X, m0.X, m1.X, h, u, out var x, out var vx);
        Hermite(values[i].Y, values[i + 1].Y, m0.Y, m1.Y, h, u, out var y, out var vy);
        Hermite(values[i].Z, values[i + 1].Z, m0.Z, m1.Z, h, u, out var z, out var vz);
        value = new Vector3(x, y, z);
        velocity = new Vector3(vx, vy, vz);
    }

    private static void Locate(ReadOnlySpan<float> times, int count, float time, out int segment, out float u, out float h, out bool inside)
    {
        if (count == 0 || times.Length != count)
            throw new ArgumentException("A key curve needs one time per value and at least one key.", nameof(times));

        u = 0f;
        h = 0f;
        inside = false;
        segment = 0;
        if (count == 1 || !(time > times[0]))
            return;
        if (time >= times[count - 1])
        {
            segment = count - 1;
            return;
        }

        var i = 0;
        while (i < count - 2 && time >= times[i + 1])
            i++;
        h = times[i + 1] - times[i];
        if (!(h > 0f))
            throw new ArgumentException("Key times must be strictly increasing.", nameof(times));
        segment = i;
        u = (time - times[i]) / h;
        inside = true;
    }

    private static void Hermite(float p0, float p1, float m0, float m1, float h, float u, out float value, out float velocity)
    {
        var u2 = u * u;
        var u3 = u2 * u;
        value = (2f * u3 - 3f * u2 + 1f) * p0 + (u3 - 2f * u2 + u) * h * m0 + (-2f * u3 + 3f * u2) * p1 + (u3 - u2) * h * m1;
        velocity = ((6f * u2 - 6f * u) * p0 + (3f * u2 - 4f * u + 1f) * h * m0 + (-6f * u2 + 6f * u) * p1 + (3f * u2 - 2f * u) * h * m1) / h;
    }

    private static float Slope(ReadOnlySpan<float> times, ReadOnlySpan<float> values, int k, KeyTangents tangents)
    {
        var last = values.Length - 1;
        if (k <= 0 || k >= last)
            return 0f;
        var hPrev = times[k] - times[k - 1];
        var hNext = times[k + 1] - times[k];
        var dPrev = (values[k] - values[k - 1]) / hPrev;
        var dNext = (values[k + 1] - values[k]) / hNext;
        return tangents == KeyTangents.Cardinal ? (values[k + 1] - values[k - 1]) / (hPrev + hNext) : MonotoneSlope(hPrev, hNext, dPrev, dNext);
    }

    private static Vector3 Slope(ReadOnlySpan<float> times, ReadOnlySpan<Vector3> values, int k, KeyTangents tangents)
    {
        var last = values.Length - 1;
        if (k <= 0 || k >= last)
            return Vector3.Zero;
        var hPrev = times[k] - times[k - 1];
        var hNext = times[k + 1] - times[k];
        if (tangents == KeyTangents.Cardinal)
            return (values[k + 1] - values[k - 1]) / (hPrev + hNext);
        var dPrev = (values[k] - values[k - 1]) / hPrev;
        var dNext = (values[k + 1] - values[k]) / hNext;
        return new Vector3(MonotoneSlope(hPrev, hNext, dPrev.X, dNext.X), MonotoneSlope(hPrev, hNext, dPrev.Y, dNext.Y),
            MonotoneSlope(hPrev, hNext, dPrev.Z, dNext.Z));
    }

    private static float MonotoneSlope(float hPrev, float hNext, float dPrev, float dNext)
    {
        if (dPrev * dNext <= 0f)
            return 0f;
        var w1 = 2f * hNext + hPrev;
        var w2 = hNext + 2f * hPrev;
        return (w1 + w2) / (w1 / dPrev + w2 / dNext);
    }
}
