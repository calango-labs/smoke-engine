using Smoke.Extensions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Participating medium near the camera, lit by the scene's directional light through its shadows, by the sky ambient and by local
/// lights. Distances are metres and colours are linear. The defaults follow the Godot volumetric fog of the look reference:
///
/// </summary>
public readonly record struct VolumetricFogSettings
{
    public VolumetricFogSettings() { }

    /// <summary>Extinction per metre at the camera's height. 0.0025 leaves 85% of the light after 64 m.</summary>
    public float Density { get; init; } = 0.0025f;

    /// <summary>Share of the extinguished light that scatters, per channel. Below one the fog also absorbs.</summary>
    public Vector3 Albedo { get; init; } = new(0.9f, 0.84f, 0.76f);

    /// <summary>Henyey-Greenstein asymmetry: 0 scatters evenly, toward 1 the fog glows around the light.</summary>
    public float Anisotropy { get; init; } = 0.2f;

    /// <summary>How fast the density falls with height above the camera, per metre. 0 keeps it even.</summary>
    public float HeightFalloff { get; init; }

    /// <summary>Distance the volume covers. Past it the scene keeps its distance fog only.</summary>
    public float Range { get; init; } = 96f;

    /// <summary>Scale of the sky ambient the fog scatters. 0 lights it only by the sun and the local lights.</summary>
    public float AmbientStrength { get; init; } = 1f;

    /// <summary>Scale of the local lights, such as a flashlight, in the fog.</summary>
    public float LocalLightStrength { get; init; } = 1f;

    /// <summary>Share of the fog that covers the sky, 0 to 1. The sky already carries its own horizon haze.</summary>
    public float SkyAffect { get; init; } = 0.15f;

    /// <summary>Share of the reprojected history kept each frame, which smooths the per-frame jitter of the samples.</summary>
    public float TemporalBlend { get; init; } = 0.9f;

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(Density);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(Albedo);
        ArgumentOutOfRangeException.ThrowIfNotInRange(Anisotropy, -0.95f, 0.95f);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(HeightFalloff);
        ArgumentOutOfRangeException.ThrowIfNotInRange(Range, 4f, 1000f);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(AmbientStrength);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(LocalLightStrength);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(SkyAffect);
        ArgumentOutOfRangeException.ThrowIfNotInRange(TemporalBlend, 0f, 0.98f);
    }
}

/// <summary>A renderer that draws <see cref="VolumetricFogSettings"/>.</summary>
public interface IVolumetricFogRenderer
{
    /// <summary>The fog, or <c>null</c> to draw none.</summary>
    VolumetricFogSettings? VolumetricFog { get; set; }
}
