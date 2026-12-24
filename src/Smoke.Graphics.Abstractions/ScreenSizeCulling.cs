using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Screen-space projected pixel-diameter culling and optional soft dither fade margin for visible instances.
/// </summary>
public readonly record struct ScreenSizeCullingPolicy(float MinimumPixelDiameter = 0f, float FadeMarginPixels = 0f)
{
    public static ScreenSizeCullingPolicy Disabled => default;
    public static ScreenSizeCullingPolicy Default => new(2.0f, 2.0f);

    public bool IsEnabled => MinimumPixelDiameter > 0f;

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(MinimumPixelDiameter);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(FadeMarginPixels);
    }
}

/// <summary>Zero-allocation screen-space projected size and dither opacity helpers.</summary>
public static class ScreenSizeVisibility
{
    /// <summary>
    /// Approximates the projected screen-space vertical pixel diameter of a bounding sphere.
    /// </summary>
    public static float ComputeProjectedPixelDiameter(
        Vector3 worldCenter,
        float boundingRadius,
        Vector3 worldEye,
        float focalLength,
        float viewportHeightPixels)
    {
        if (boundingRadius <= 0f || focalLength <= 0f || viewportHeightPixels <= 0f)
            return 0f;
        var distance = Vector3.Distance(worldCenter, worldEye);
        if (distance <= boundingRadius)
            return viewportHeightPixels;
        return boundingRadius * focalLength * viewportHeightPixels / distance;
    }

    public static float EvaluateOpacityFactor(float projectedPixelDiameter, in ScreenSizeCullingPolicy policy)
    {
        if (!policy.IsEnabled)
            return 1f;
        if (projectedPixelDiameter < policy.MinimumPixelDiameter)
            return 0f;
        if (policy.FadeMarginPixels <= 0f || projectedPixelDiameter >= policy.MinimumPixelDiameter + policy.FadeMarginPixels)
            return 1f;
        return Math.Clamp((projectedPixelDiameter - policy.MinimumPixelDiameter) / policy.FadeMarginPixels, 0f, 1f);
    }
}
