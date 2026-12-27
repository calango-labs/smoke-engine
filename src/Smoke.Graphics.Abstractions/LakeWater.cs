using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Look of the built-in lake surface: wind waves, refraction, depth tint, shore foam and traced reflections. Register it with
/// <see cref="IMaterialShaderRegistry.RegisterLakeWaterShader"/> and set the three parameter vectors on the water material.
/// </summary>
public readonly record struct LakeWater
{
    /// <summary>Size of the waves. Larger values make them shorter.</summary>
    public required float WaveScale { get; init; }
    public required float WaveSpeed { get; init; }
    /// <summary>How far the waves displace the bottom seen through the water, in screen fractions.</summary>
    public required float Refraction { get; init; }
    /// <summary>Brightness of the sunlight focused on a shallow bottom.</summary>
    public required float Caustics { get; init; }
    public required Vector3 ShallowTint { get; init; }
    public required Vector3 DeepTint { get; init; }
    /// <summary>Light lost per metre of water. Larger values hide the bottom sooner.</summary>
    public required float Absorption { get; init; }
    /// <summary>Exponent of the Fresnel curve. Smaller values reflect more when seen from above.</summary>
    public required float FresnelExponent { get; init; }

    /// <summary>Value for <see cref="MeshMaterial.CustomParams0"/>.</summary>
    public Vector4 Params0 => new(WaveScale, WaveSpeed, Refraction, Caustics);
    /// <summary>Value for <see cref="MeshMaterial.CustomParams1"/>.</summary>
    public Vector4 Params1 => new(ShallowTint, Absorption);
    /// <summary>Value for <see cref="MeshMaterial.CustomParams2"/>.</summary>
    public Vector4 Params2 => new(DeepTint, FresnelExponent);
}
