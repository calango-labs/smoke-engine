using Smoke.Extensions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>One tiling 8-bit noise texture of the volumetric clouds: 2D when <see cref="Depth"/> is 1, otherwise 3D.</summary>
public sealed class CloudNoiseTexture
{
    public const int MaximumSize = 4096;

    public CloudNoiseTexture(int width, int height, int depth, int channels, ReadOnlyMemory<byte> texels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, MaximumSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, MaximumSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(depth);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(depth, MaximumSize);
        if (channels is not (1 or 4))
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "Cloud noise has one or four channels.");
        ArgumentOutOfRangeException.ThrowIfNotEqual((long)texels.Length, (long)width * height * depth * channels, nameof(texels));
        Width = width;
        Height = height;
        Depth = depth;
        Channels = channels;
        Texels = texels;
    }

    public int Width { get; }
    public int Height { get; }
    public int Depth { get; }
    public int Channels { get; }
    public ReadOnlyMemory<byte> Texels { get; }
}

/// <summary>The noise textures used by the volumetric cloud density field.</summary>
/// <param name="ExtraLarge">2D. Places the cloud masses.</param>
/// <param name="Large">3D shape of each mass.</param>
/// <param name="Medium">3D billows.</param>
/// <param name="Small">3D edge erosion.</param>
/// <param name="Curl">3D RGBA displacement that frays the billows.</param>
/// <param name="Dither">2D blue noise that offsets each ray.</param>
/// <param name="HeightGradient">RGBA profile from the layer floor (left) to its ceiling (right): R body, G edge erosion, B coverage, A curl attenuation.</param>
public sealed record VolumetricCloudNoise(
    CloudNoiseTexture ExtraLarge,
    CloudNoiseTexture Large,
    CloudNoiseTexture Medium,
    CloudNoiseTexture Small,
    CloudNoiseTexture Curl,
    CloudNoiseTexture Dither,
    CloudNoiseTexture HeightGradient)
{
    public const int TextureCount = 7;

    /// <summary>The textures in constructor order, which is also their order in a pack.</summary>
    public CloudNoiseTexture this[int index] => index switch
    {
        0 => ExtraLarge,
        1 => Large,
        2 => Medium,
        3 => Small,
        4 => Curl,
        5 => Dither,
        6 => HeightGradient,
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    /// <summary>Checks texture dimensions and the channels read by the cloud shaders.</summary>
    public void Validate()
    {
        if (Curl.Channels != 4)
            throw new ArgumentException("Curl needs RGB displacement in an RGBA texture.", nameof(Curl));
        if (HeightGradient.Channels != 4)
            throw new ArgumentException("The height profile needs all four RGBA channels.", nameof(HeightGradient));

        for (var i = 0; i < TextureCount; i++)
            if (this[i].Depth > 1 != i is > 0 and < 5)
                throw new ArgumentException($"Cloud noise texture {i} must be {(i is > 0 and < 5 ? "3D" : "2D")}.");
    }
}

/// <summary>Cost of the cloud layer, cheapest first.</summary>
public enum VolumetricCloudQuality : byte
{
    Light,
    Medium,
    Reference
}

/// <summary>
/// Look and cost of the volumetric cloud layer. Distances are metres and colours are linear.
/// </summary>
public readonly record struct VolumetricCloudSettings
{
    public VolumetricCloudSettings() { }

    /// <summary>Share of the sky the masses cover, 0 to 1.</summary>
    public float Coverage { get; init; } = 0.874f;
    public float Density { get; init; } = 0.14f;
    public float AtmosphericDensity { get; init; } = 0.503f;
    /// <summary>How fast the clouds absorb light on its way to a sample.</summary>
    public float LightingDensity { get; init; } = 0.982f;
    /// <summary>Atmospheric haze over geometry nearer than the last cloud step, 0 to 1.</summary>
    public float GroundHaze { get; init; } = 1f;
    /// <summary>0 uses the scattering integral for the haze, 1 a flat mix toward <see cref="AtmosphereColor"/>.</summary>
    public float FlatHaze { get; init; }

    public float Anisotropy { get; init; } = 0.16f;
    public float Powder { get; init; } = 0.5f;
    public Vector3 AmbientColor { get; init; } = new Vector3(0.761f, 0.784f, 0.824f) * new Vector3(0.133f, 0.2f, 0.243f);
    /// <summary>Tint of the haze. The renderer scales it by the sun, so it fades at night.</summary>
    public Vector3 AtmosphereColor { get; init; } = Vector3.One;
    public Vector3 OcclusionColor { get; init; } = Vector3.UnitX;
    public float OcclusionStrength { get; init; } = 1f;

    /// <summary>
    /// Marches one pixel of each 2x2 block a frame and moves the history of the other three with the camera, for about a quarter of
    /// the cost. Where the history no longer fits the scene the pixel is marched anyway. Changes in the clouds take four times as many
    /// frames to settle.
    /// </summary>
    public bool InterleavedRays { get; init; }

    /// <summary>Share of the reprojected history kept each frame.</summary>
    public float AccumulationDecay { get; init; } = 0.7f;
    public float ExtraLargeNoiseScale { get; init; } = 320_000f;
    public float LargeNoiseScale { get; init; } = 120_000f;
    public float MediumNoiseScale { get; init; } = 20_000f;
    public float SmallNoiseScale { get; init; } = 8_500f;
    public float Sharpness { get; init; } = 0.746f;
    public float DetailPower { get; init; } = 1.075f;
    public float CurlStrength { get; init; } = 4_500f;
    public float LightingSharpness { get; init; } = 0.38f;
    public float WindSweptRange { get; init; } = 0.54f;
    public float WindSweptStrength { get; init; }
    public float Floor { get; init; } = 1_500f;
    public float Ceiling { get; init; } = 25_000f;

    /// <summary>Side of the square around the camera in which the clouds shadow the ground, in metres.</summary>
    public float ShadowExtent { get; init; } = 20_000f;

    public int MaxStepCount { get; init; } = 300;
    public int MaxLightingSteps { get; init; } = 32;
    /// <summary>Pixels of the scene per cloud ray along each axis: 1, 2, 4 or 8.</summary>
    public int ResolutionDivisor { get; init; } = 2;
    public float LodBias { get; init; } = 1f;
    public float BlurPower { get; init; } = 2f;
    public int BlurQuality { get; init; } = 1;
    public float MinStepDistance { get; init; } = 400f;
    public float MaxStepDistance { get; init; } = 500f;
    public float LightingDistance { get; init; } = 10_000f;

    /// <summary>The same look at another cost. <see cref="VolumetricCloudQuality.Reference"/> keeps the highest quality tier.</summary>
    public VolumetricCloudSettings WithQuality(VolumetricCloudQuality quality)
    {
        var light = quality == VolumetricCloudQuality.Light;
        return this with
        {
            ResolutionDivisor = quality == VolumetricCloudQuality.Reference ? 2 : 4,
            MaxStepCount = light ? 150 : 300,
            MaxLightingSteps = light ? 8 : 32,
            MinStepDistance = light ? 600f : 400f,
            MaxStepDistance = light ? 1_000f : 500f,
            InterleavedRays = quality != VolumetricCloudQuality.Reference
        };
    }

    /// <summary>Throws when a value would divide by zero or make the ray march unbounded.</summary>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNotNormalized(Coverage);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(Density);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(AtmosphericDensity);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(LightingDensity);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(GroundHaze);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(FlatHaze);
        ArgumentOutOfRangeException.ThrowIfNotInRange(Anisotropy, 0f, 0.99f);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(Powder);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(AmbientColor);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(AtmosphereColor);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(OcclusionColor);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(OcclusionStrength);
        ArgumentOutOfRangeException.ThrowIfNotInRange(AccumulationDecay, 0f, 0.99f);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(ExtraLargeNoiseScale);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(LargeNoiseScale);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(MediumNoiseScale);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(SmallNoiseScale);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(Sharpness);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(DetailPower);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(CurlStrength);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(LightingSharpness);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(WindSweptRange);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(WindSweptStrength);
        ArgumentOutOfRangeException.ThrowIfNotFinite(Floor);
        ArgumentOutOfRangeException.ThrowIfNotFinite(Ceiling);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Ceiling, Floor);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(ShadowExtent);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxStepCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxStepCount, 1024);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxLightingSteps);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxLightingSteps, 64);
        if (ResolutionDivisor is not (1 or 2 or 4 or 8))
            throw new ArgumentOutOfRangeException(nameof(ResolutionDivisor), ResolutionDivisor, "Expected 1, 2, 4 or 8.");
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(LodBias);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(BlurPower);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(BlurQuality);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(BlurQuality, 6);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(MinStepDistance);
        ArgumentOutOfRangeException.ThrowIfNotFinite(MaxStepDistance);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxStepDistance, MinStepDistance);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(LightingDistance);
    }
}

/// <summary>How far the wind has carried each noise octave, in metres, and where it blows.</summary>
public readonly record struct VolumetricCloudDrift(
    Vector3 ExtraLarge, Vector3 Large, Vector3 Medium, Vector3 Small, Vector2 WindDirection);

/// <summary>A light inside the cloud layer. <paramref name="Color"/> is linear.</summary>
public readonly record struct VolumetricCloudLight(Vector3 Position, float Radius, Vector3 Color, float Intensity);

/// <summary>Adds (positive power) or carves (negative power) cloud inside a sphere.</summary>
public readonly record struct VolumetricCloudEffector(Vector3 Position, float Radius, float Power);

/// <summary>Optional renderer capability: a ray-marched cloud layer over the opaque scene and under translucent geometry.</summary>
public interface IVolumetricCloudRenderer
{
    const int MaximumCloudLights = 128;
    const int MaximumCloudEffectors = 64;

    /// <summary>The cloud layer, or <c>null</c> to draw none. Nothing is drawn before <see cref="SetVolumetricCloudNoise"/>.</summary>
    VolumetricCloudSettings? VolumetricClouds { get; set; }
    VolumetricCloudDrift VolumetricCloudDrift { get; set; }

    /// <summary>
    /// The sun or moon that lights the clouds, or <c>null</c> for the scene light. Clouds kilometres up need light when the ground
    /// has none, such as at dusk between the sun and the moon.
    /// </summary>
    DirectionalLight? VolumetricCloudSun { get; set; }

    /// <summary>Hands over the noise once. The renderer uploads it on the first frame with clouds.</summary>
    void SetVolumetricCloudNoise(VolumetricCloudNoise noise);
    void SetVolumetricCloudLights(ReadOnlySpan<VolumetricCloudLight> lights);
    void SetVolumetricCloudEffectors(ReadOnlySpan<VolumetricCloudEffector> effectors);
}
