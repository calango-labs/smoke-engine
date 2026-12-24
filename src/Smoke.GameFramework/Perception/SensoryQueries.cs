using System.Numerics;

namespace Smoke.Perception;

/// <summary>Allocation-free sensory queries over relative positions and caller-supplied signal conditions.</summary>
public static class SensoryQueries
{
    public static bool TryEvaluateVision(
        SightCone vision,
        Vector3 offset,
        Vector2 agentFacing,
        float visibilityFactor,
        float directLightIntensity,
        float lightSensitivity,
        out float confidence)
    {
        confidence = 0f;
        var scale = MathF.Max(0f, visibilityFactor + directLightIntensity * lightSensitivity);
        if (scale <= 0f)
            return false;

        if (!vision.WithRangeScale(scale).Contains(offset, agentFacing))
            return false;

        confidence = Math.Clamp(scale, 0.05f, 1f);
        return true;
    }

    public static bool TryEvaluateHearing(
        HearingRange hearing,
        Vector3 offset,
        float intensity,
        float propagationRadiusMeters,
        float obstacleAttenuation,
        out float confidence)
    {
        confidence = 0f;
        if (intensity <= 0f || propagationRadiusMeters <= 0f)
            return false;

        var clearFactor = Math.Clamp(1f - obstacleAttenuation, 0f, 1f);
        if (clearFactor <= 0f)
            return false;

        var scaledHearing = hearing.WithRadiusScale(intensity * clearFactor);
        var sourceReach = new HearingRange(propagationRadiusMeters * clearFactor);
        if (!scaledHearing.Contains(offset) || !sourceReach.Contains(offset))
            return false;

        var distance = offset.Length();
        var maxRange = MathF.Max(1e-3f, propagationRadiusMeters * clearFactor);
        confidence = Math.Clamp(1f - (distance / maxRange) * 0.7f, 0.1f, 1f);
        return true;
    }

    /// <summary>Evaluates the concentration of an airborne signal under calm or prevailing wind.</summary>
    public static float EvaluateScentConcentration(
        Vector3 offsetFromSource,
        float rangeMeters,
        float strength,
        Vector3 windDirection,
        float windSpeedMetersPerSecond,
        float downwindExtensionFactor)
    {
        if (rangeMeters <= 0f || strength <= 0f)
            return 0f;

        var baseRange = rangeMeters * strength;
        var distanceSq = offsetFromSource.LengthSquared();
        if (distanceSq <= 1e-6f)
            return 1f;

        var windLenSq = windDirection.LengthSquared();
        if (windSpeedMetersPerSecond <= 0.05f || windLenSq <= 1e-6f)
        {
            // Calm air: isotropic radial diffusion.
            var normDist = MathF.Sqrt(distanceSq) / MathF.Max(1e-3f, baseRange);
            if (normDist > 1f)
                return 0f;
            return Math.Clamp(MathF.Exp(-2.2f * normDist * normDist), 0f, 1f);
        }

        var unitWind = windDirection / MathF.Sqrt(windLenSq);
        var alongWind = Vector3.Dot(offsetFromSource, unitWind);
        var crossWindSq = MathF.Max(0f, distanceSq - alongWind * alongWind);
        var windSpeedFactor = MathF.Min(windSpeedMetersPerSecond / 5f, 2f);

        if (alongWind < 0f)
        {
            // Upwind: advection compresses scent reach and lateral spread.
            var upwindReach = baseRange / (1f + 0.85f * windSpeedFactor);
            var crossRadius = baseRange * 0.45f;
            var uAlong = alongWind / MathF.Max(1e-3f, upwindReach);
            var uCrossSq = crossWindSq / MathF.Max(1e-6f, crossRadius * crossRadius);
            var ellipseSq = uAlong * uAlong + uCrossSq;
            if (ellipseSq > 1f)
                return 0f;
            return Math.Clamp(MathF.Exp(-2.2f * ellipseSq), 0f, 1f);
        }

        // Downwind: advected Gaussian plume with distance-dependent lateral dispersion sigma_y(x).
        var downwindReach = baseRange * (1f + downwindExtensionFactor * windSpeedFactor);
        if (alongWind >= downwindReach)
            return 0f;

        var axialDecay = 1f - alongWind / MathF.Max(1e-3f, downwindReach);
        var sigmaCross = (baseRange * 0.42f + 0.22f * alongWind) / (1f + 0.25f * windSpeedFactor);
        var lateralGaussian = MathF.Exp(-0.5f * crossWindSq / MathF.Max(1e-6f, sigmaCross * sigmaCross));
        return Math.Clamp(axialDecay * lateralGaussian, 0f, 1f);
    }
}
