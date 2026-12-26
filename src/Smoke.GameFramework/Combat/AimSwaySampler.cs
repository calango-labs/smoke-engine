using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Combat;

/// <summary>Samples coherent drift and tremor with caller-supplied angular amplitudes and frequencies.</summary>
public static class AimSwaySampler
{
    public static Vector2 Sample(float timeSeconds, Vector2 driftRadians, Vector2 tremorRadians,
        Vector2 driftHz, Vector2 tremorHz)
    {
        if (!float.IsFinite(timeSeconds))
            return Vector2.Zero;

        var breathYaw = Noise2D.Fbm(timeSeconds * driftHz.X, 0.71f, seed: 941, octaves: 2);
        var breathPitch = Noise2D.Fbm(timeSeconds * driftHz.Y, 2.13f, seed: 953, octaves: 2);
        var tremorYaw = Noise2D.Sample(timeSeconds * tremorHz.X, 4.37f, seed: 967);
        var tremorPitch = Noise2D.Sample(timeSeconds * tremorHz.Y, 6.19f, seed: 977);

        return new Vector2(breathYaw, breathPitch) * driftRadians
            + new Vector2(tremorYaw, tremorPitch) * tremorRadians;
    }
}
