namespace Smoke.Mathematics;

/// <summary>Portable scalar helpers shared by gameplay, terrain and presentation code.</summary>
public static class ScalarMath
{
    /// <summary>Hermite interpolation from 0 at <paramref name="edge0"/> to 1 at <paramref name="edge1"/>, as GLSL's smoothstep.</summary>
    public static float SmoothStep(float edge0, float edge1, float value)
    {
        if (float.IsNaN(value) || float.IsNaN(edge0) || float.IsNaN(edge1))
            return float.NaN;
        if (edge0 == edge1)
            return value < edge0 ? 0f : 1f;
        var t = Math.Clamp((value - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
    /// <summary>Moves toward a target by at most the supplied step.</summary>
    public static float Approach(float current, float target, float step) =>
        current < target ? MathF.Min(current + step, target) : MathF.Max(current - step, target);
}
