using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Characters;

/// <summary>Movement speed and acoustic modifiers imposed by wading through shallow water.</summary>
public readonly record struct ShallowWaterDrag(float SpeedMultiplier, float NoiseMultiplier, bool Splashes);

/// <summary>
/// Stateless, allocation-free terrain traversal modifiers for steep slopes and shallow water.
/// </summary>
public static class TerrainTraversalRules
{
    public const float MinShallowWaterDepthMeters = 0.08f;
    public const float MaxShallowWaterDepthMeters = 1.22f;

    /// <summary>
    /// Computes horizontal downhill slide velocity when standing on a slope steeper than
    /// <paramref name="maxWalkableSlopeDegrees"/> (reduced by up to 6 degrees when wet).
    /// </summary>
    public static Vector2 ComputeSlopeSlideVelocity(
        Vector3 groundNormal,
        float maxWalkableSlopeDegrees = 42f,
        float wetnessFactor = 0f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(groundNormal);
        ArgumentOutOfRangeException.ThrowIfNotInRange(maxWalkableSlopeDegrees, 1f, 89f);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(wetnessFactor);

        var normSq = groundNormal.LengthSquared();
        if (normSq < 1e-8f)
            return Vector2.Zero;

        var unit = groundNormal / MathF.Sqrt(normSq);
        var effectiveMaxSlope = Math.Clamp(maxWalkableSlopeDegrees - wetnessFactor * 6f, 5f, 89f);
        var minNormalY = MathF.Cos(effectiveMaxSlope * (MathF.PI / 180f));
        if (unit.Y >= minNormalY)
            return Vector2.Zero;

        var downhill = new Vector2(unit.X, unit.Z);
        var horizSq = downhill.LengthSquared();
        if (horizSq < 1e-8f)
            return Vector2.Zero;

        downhill /= MathF.Sqrt(horizSq);
        var excess = Math.Clamp((minNormalY - unit.Y) / MathF.Max(0.15f, minNormalY), 0f, 1f);
        var speed = 4.2f * excess * (1f + 0.35f * wetnessFactor);
        return downhill * speed;
    }

    /// <summary>
    /// Returns movement drag and splash noise scaling for shallow water depth between 0.08 m and 1.22 m.
    /// </summary>
    public static ShallowWaterDrag ComputeShallowWaterDrag(float waterDepthMeters)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(waterDepthMeters);

        if (waterDepthMeters < MinShallowWaterDepthMeters)
            return new ShallowWaterDrag(1f, 1f, false);

        var t = Math.Clamp(
            (waterDepthMeters - MinShallowWaterDepthMeters) / (MaxShallowWaterDepthMeters - MinShallowWaterDepthMeters),
            0f, 1f);
        return new ShallowWaterDrag(
            SpeedMultiplier: float.Lerp(0.94f, 0.62f, t),
            NoiseMultiplier: float.Lerp(1.25f, 1.85f, t),
            Splashes: true);
    }
}
