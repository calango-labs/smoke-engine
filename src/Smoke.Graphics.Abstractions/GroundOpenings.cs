using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Where a grass field opens onto bare soil. It mirrors <c>groundBareness</c> in <c>ground-cover.glsl</c>, which the terrain and
/// the blades share, so gameplay agrees with what is drawn: change both together.
/// </summary>
public static class GroundOpenings
{
    /// <summary>0 where grass covers the ground, 1 on bare soil, at world X, Z in metres.</summary>
    /// <param name="share">Rough part of the field, 0-1, that is open (<see cref="GrassFieldStyle.BareGround"/>).</param>
    public static float Bareness(float x, float z, float share)
    {
        if (share <= 0f)
            return 0f;
        var world = new Vector2(x, z);
        var turned = new Vector2(x * 0.8f - z * 0.6f, x * 0.6f + z * 0.8f);
        var noise = ValueNoise(world / 23f + new Vector2(5.3f, 17.9f)) * 0.46f
            + ValueNoise(turned / 6.7f + new Vector2(31.7f, 2.1f)) * 0.34f
            + ValueNoise(turned / 1.6f + new Vector2(8.4f, 44.6f)) * 0.20f;
        var edge = float.Lerp(0.78f, 0.22f, share);
        var t = Math.Clamp((noise - (edge - 0.12f)) / 0.26f, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float Fract(float value) => value - MathF.Floor(value);

    private static float Hash(float x, float y)
    {
        var a = Fract(x * 0.1031f);
        var b = Fract(y * 0.1031f);
        var offset = a * (b + 33.33f) + b * (a + 33.33f) + a * (a + 33.33f);
        return Fract((a + offset + b + offset) * (a + offset));
    }

    private static float ValueNoise(Vector2 p)
    {
        var x = MathF.Floor(p.X);
        var y = MathF.Floor(p.Y);
        var u = p.X - x;
        var v = p.Y - y;
        u = u * u * (3f - 2f * u);
        v = v * v * (3f - 2f * v);
        return float.Lerp(float.Lerp(Hash(x, y), Hash(x + 1f, y), u), float.Lerp(Hash(x, y + 1f), Hash(x + 1f, y + 1f), u), v);
    }
}
