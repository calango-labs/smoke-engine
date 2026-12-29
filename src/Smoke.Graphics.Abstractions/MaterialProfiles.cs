using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>Bitmask of optional extended PBR shading features enabled on a <see cref="MeshMaterial"/>.</summary>
[Flags]
public enum MaterialProfileFeatures : byte
{
    None = 0,
    Clearcoat = 1 << 0,
    Subsurface = 1 << 1,
    Transmission = 1 << 2,
    Anisotropy = 1 << 3
}

/// <summary>
/// Secondary dielectric clearcoat lobe parameters for car paint, lacquered wood, and glazed finishes.
/// Default values keep the lobe disabled with zero runtime cost.
/// </summary>
public readonly record struct ClearcoatProfile
{
    public const float DefaultRoughness = 0.1f;
    public const float MinimumRoughness = 0.04f;

    /// <summary>Clearcoat intensity in [0, 1]. Zero disables the clearcoat lobe.</summary>
    public float Strength { get; init; }

    /// <summary>Microfacet roughness of the clearcoat layer in [0, 1] (clamped to [0.04, 1] on the GPU).</summary>
    public float Roughness { get; init; } = DefaultRoughness;

    public ClearcoatProfile() { }

    public ClearcoatProfile(float strength, float roughness = DefaultRoughness)
    {
        Strength = strength;
        Roughness = roughness;
        Validate();
    }

    public bool IsActive => Strength > 0f;

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNotNormalized(Strength);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(Roughness);
    }
}

/// <summary>
/// Wrap diffuse and backlit subsurface scattering parameters for skin, foliage, wax, and thin organics.
/// Default values keep subsurface scattering disabled with zero runtime cost.
/// </summary>
public readonly record struct SubsurfaceProfile
{
    public const float DefaultWrap = 0.5f;

    /// <summary>Subsurface scattering strength in [0, 1]. Zero disables subsurface evaluation.</summary>
    public float Strength { get; init; }

    /// <summary>Hemisphere wrap factor in [0, 1] controlling terminator softening and back-scatter spread.</summary>
    public float Wrap { get; init; } = DefaultWrap;

    /// <summary>Linear RGB scattering tint in [0, 1] applied to wrapped and backlit transmission.</summary>
    public Vector3 Color { get; init; } = Vector3.One;

    public SubsurfaceProfile() { }

    public SubsurfaceProfile(float strength, Vector3 color, float wrap = DefaultWrap)
    {
        Strength = strength;
        Color = color;
        Wrap = wrap;
        Validate();
    }

    public bool IsActive => Strength > 0f;

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNotNormalized(Strength);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(Wrap);
        ValidateLinearColor(Color, nameof(Color));
    }

    private static void ValidateLinearColor(Vector3 color, string paramName)
    {
        if (!(color.X is >= 0f and <= 1f && color.Y is >= 0f and <= 1f && color.Z is >= 0f and <= 1f))
            throw new ArgumentOutOfRangeException(paramName, "Linear color components must be finite and in [0, 1].");
    }
}

/// <summary>
/// Optical transmission, refraction, and Beer-Lambert volume attenuation parameters for glass, windows, and scopes.
/// Default values keep transmission disabled with zero runtime cost.
/// </summary>
public readonly record struct TransmissionProfile
{
    public const float DefaultIor = 1.5f;
    public const float MinimumIor = 1.0f;
    public const float MaximumIor = 2.5f;

    /// <summary>Fraction of non-metallic light transmitted through the surface in [0, 1]. Zero disables transmission.</summary>
    public float Factor { get; init; }

    /// <summary>Index of refraction in [1.0, 2.5] (1.0 = air, 1.333 = water, 1.5 = standard glass).</summary>
    public float Ior { get; init; } = DefaultIor;

    /// <summary>Optical thickness in metres (&gt;= 0). Zero models thin-walled glass sheets.</summary>
    public float Thickness { get; init; }

    /// <summary>Linear RGB attenuation tint in [0, 1] applied to transmitted light.</summary>
    public Vector3 AttenuationColor { get; init; } = Vector3.One;

    public TransmissionProfile() { }

    public TransmissionProfile(float factor, float ior = DefaultIor, float thickness = 0f, Vector3? attenuationColor = null)
    {
        Factor = factor;
        Ior = ior;
        Thickness = thickness;
        AttenuationColor = attenuationColor ?? Vector3.One;
        Validate();
    }

    public bool IsActive => Factor > 0f;

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNotNormalized(Factor);
        ArgumentOutOfRangeException.ThrowIfNotInRange(Ior, MinimumIor, MaximumIor);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(Thickness);
        if (!(AttenuationColor.X is >= 0f and <= 1f && AttenuationColor.Y is >= 0f and <= 1f && AttenuationColor.Z is >= 0f and <= 1f))
            throw new ArgumentOutOfRangeException(nameof(AttenuationColor), "Linear color components must be finite and in [0, 1].");
    }
}
