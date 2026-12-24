using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.World;

/// <summary>Forms a drifting rain cell with a continuous core, a feathered edge, and dry ground outside its footprint.</summary>
public readonly record struct RainRegion(Vector2 Origin, Vector2 Radii, float CloudBaseAltitude)
{
    private const float CoreRadiusSquared = 0.36f;
    private const float HazeRadiusSquared = 2.02f;

    public ViewportRainCloud Form(Vector2 drift, float intensity)
    {
        var development = ScalarMath.SmoothStep(0f, 0.75f, intensity);
        return new ViewportRainCloud(Origin + drift, Radii * float.Lerp(0.55f, 1f, development),
            CloudBaseAltitude + 100f * (1f - development), intensity);
    }

    /// <summary>Local rainfall. The outer part of the cell tapers from the full rate to dry ground.</summary>
    public static float Sample(in ViewportRainCloud cloud, Vector3 position) => cloud.IsActive
        ? cloud.Intensity * (1f - ScalarMath.SmoothStep(CoreRadiusSquared, 1f, NormalizedDistanceSquared(in cloud, position)))
        : 0f;

    /// <summary>Influence on the local light and sky. The haze extends beyond the footprint of falling rain.</summary>
    public static float SampleAtmosphere(in ViewportRainCloud cloud, Vector3 position)
    {
        if (!cloud.IsActive)
            return 0f;
        var distance = NormalizedDistanceSquared(in cloud, position);
        var influence = 1f - ScalarMath.SmoothStep(CoreRadiusSquared, HazeRadiusSquared, distance);
        var rainfall = 1f - ScalarMath.SmoothStep(CoreRadiusSquared, 1f, distance);
        return cloud.Intensity * float.Lerp(rainfall, influence, 0.55f);
    }

    private static float NormalizedDistanceSquared(in ViewportRainCloud cloud, Vector3 position) =>
        ((new Vector2(position.X, position.Z) - cloud.Center) / cloud.Radii).LengthSquared();
}
