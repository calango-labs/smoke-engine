using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Headless offline and procedural baker for <see cref="SphericalHarmonicsL2"/> probes and
/// <see cref="LightProbeVolume"/> grids from environment maps, sky atmosphere, and local lights.
/// </summary>
public static class LightProbeBaker
{
    private const int DefaultPolarSteps = 16;
    private const int DefaultAzimuthSteps = 32;

    /// <summary>
    /// Projects an arbitrary directional radiance function into L2 spherical harmonics using equal-area
    /// spherical quadrature (matching <see cref="SkyIrradiance"/>).
    /// </summary>
    public static SphericalHarmonicsL2 ProjectEnvironment(
        Func<Vector3, Vector3> sampleRadiance,
        int polarSteps = DefaultPolarSteps,
        int azimuthSteps = DefaultAzimuthSteps)
    {
        ArgumentNullException.ThrowIfNull(sampleRadiance);
        ArgumentOutOfRangeException.ThrowIfLessThan(polarSteps, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(azimuthSteps, 4);

        var accum = SphericalHarmonicsL2.Zero;
        var solidAngle = 4f * MathF.PI / (polarSteps * azimuthSteps);

        for (var p = 0; p < polarSteps; p++)
        {
            var cosTheta = 1f - 2f * (p + 0.5f) / polarSteps;
            var sinTheta = MathF.Sqrt(MathF.Max(1f - cosTheta * cosTheta, 0f));
            for (var a = 0; a < azimuthSteps; a++)
            {
                var phi = (a + 0.5f) / azimuthSteps * 2f * MathF.PI;
                var dir = new Vector3(sinTheta * MathF.Cos(phi), cosTheta, sinTheta * MathF.Sin(phi));
                var radiance = Vector3.Max(sampleRadiance(dir), Vector3.Zero);
                accum = accum.AddSample(dir, radiance, solidAngle);
            }
        }

        return accum;
    }

    /// <summary>
    /// Projects a linear HDR equirectangular environment image (<paramref name="width"/> × <paramref name="height"/>
    /// RGB texels, row 0 at zenith +Y) into L2 spherical harmonics with exact solid-angle weighting.
    /// </summary>
    public static SphericalHarmonicsL2 ProjectEquirectangular(ReadOnlySpan<Vector3> rgbPixels, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);
        if (rgbPixels.Length < width * height)
            throw new ArgumentException($"Expected at least {width * height} RGB pixels, got {rgbPixels.Length}.", nameof(rgbPixels));

        var accum = SphericalHarmonicsL2.Zero;
        var dTheta = MathF.PI / height;
        var dPhi = 2f * MathF.PI / width;
        var weightSum = 0f;

        for (var y = 0; y < height; y++)
        {
            var theta = (y + 0.5f) * dTheta;
            var sinTheta = MathF.Sin(theta);
            var cosTheta = MathF.Cos(theta);
            var solidAngle = sinTheta * dTheta * dPhi;
            var rowOffset = y * width;

            for (var x = 0; x < width; x++)
            {
                var phi = (x + 0.5f) * dPhi;
                var dir = new Vector3(sinTheta * MathF.Cos(phi), cosTheta, sinTheta * MathF.Sin(phi));
                var radiance = Vector3.Max(rgbPixels[rowOffset + x], Vector3.Zero);
                accum = accum.AddSample(dir, radiance, solidAngle);
                weightSum += solidAngle;
            }
        }

        return weightSum > 1e-6f ? accum * (4f * MathF.PI / weightSum) : SphericalHarmonicsL2.Zero;
    }

    /// <summary>
    /// Projects a 6-face linear HDR cubemap (<c>6 * faceSize * faceSize</c> RGB texels in
    /// <see cref="PrefilteredSkyCubemapBuilder.GetFaceDirection"/> face order: +X, -X, +Y, -Y, +Z, -Z)
    /// into L2 spherical harmonics with exact texel solid-angle weighting.
    /// </summary>
    public static SphericalHarmonicsL2 ProjectCubemap(ReadOnlySpan<Vector3> facePixels, int faceSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(faceSize, 0);
        var expected = 6 * faceSize * faceSize;
        if (facePixels.Length < expected)
            throw new ArgumentException($"Expected at least {expected} RGB texels for 6 faces of {faceSize}x{faceSize}, got {facePixels.Length}.", nameof(facePixels));

        var accum = SphericalHarmonicsL2.Zero;
        var invSize = 1f / faceSize;
        var texelArea = 4f * invSize * invSize;
        var weightSum = 0f;

        for (var face = 0; face < 6; face++)
        {
            var faceOffset = face * faceSize * faceSize;
            for (var y = 0; y < faceSize; y++)
            {
                var t = (y + 0.5f) * invSize * 2f - 1f;
                var rowOffset = faceOffset + y * faceSize;
                for (var x = 0; x < faceSize; x++)
                {
                    var s = (x + 0.5f) * invSize * 2f - 1f;
                    var dir = PrefilteredSkyCubemapBuilder.GetFaceDirection(face, s, t);
                    var tmp = 1f + s * s + t * t;
                    var solidAngle = texelArea / (tmp * MathF.Sqrt(tmp));
                    var radiance = Vector3.Max(facePixels[rowOffset + x], Vector3.Zero);
                    accum = accum.AddSample(dir, radiance, solidAngle);
                    weightSum += solidAngle;
                }
            }
        }

        return weightSum > 1e-6f ? accum * (4f * MathF.PI / weightSum) : SphericalHarmonicsL2.Zero;
    }

    /// <summary>
    /// Bakes a <see cref="LightProbeVolume"/> from the sky atmosphere, primary directional light, and local point/spot lights.
    /// An optional <paramref name="isOccluded"/> callback <c>(origin, unitDirection, maxDistance) =&gt; bool</c>
    /// can attenuate sky rays and shadow local lights against scene geometry.
    /// </summary>
    public static LightProbeVolume BakeFromSkyAndLocalLights(
        Vector3 boundsMin,
        Vector3 boundsMax,
        int countX,
        int countY,
        int countZ,
        ViewportAtmosphere atmosphere,
        in DirectionalLight directionalLight,
        ReadOnlySpan<LocalLight> localLights = default,
        float intensity = 1f,
        float blendDistance = 2f,
        Func<Vector3, Vector3, float, bool>? isOccluded = null)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(boundsMin);
        ArgumentOutOfRangeException.ThrowIfNotFinite(boundsMax);
        ArgumentOutOfRangeException.ThrowIfLessThan(countX, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(countY, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(countZ, 1);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(intensity);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(blendDistance);

        var totalLong = (long)countX * countY * countZ;
        if (totalLong > LightProbeVolume.MaxProbes)
            throw new ArgumentOutOfRangeException(nameof(countX), $"A light probe volume supports at most {LightProbeVolume.MaxProbes} probes, got {totalLong}.");

        var min = Vector3.Min(boundsMin, boundsMax);
        var max = Vector3.Max(boundsMin, boundsMax);
        var probes = new SphericalHarmonicsL2[(int)totalLong];

        var unoccludedSky = isOccluded is null
            ? SphericalHarmonicsL2.FromSkyIrradiance(atmosphere, in directionalLight)
            : SphericalHarmonicsL2.Zero;

        var sun = directionalLight.DirectionToLight;
        var lowSun = 1f - SmoothStep(0.08f, 0.60f, sun.Y);
        var sunTint = directionalLight.Color * directionalLight.Intensity;
        var sunHorizontal = new Vector2(sun.X, sun.Z);
        var sunAzimuth = sunHorizontal.LengthSquared() > 1e-6f ? Vector2.Normalize(sunHorizontal) : Vector2.UnitX;

        for (var z = 0; z < countZ; z++)
        {
            for (var y = 0; y < countY; y++)
            {
                for (var x = 0; x < countX; x++)
                {
                    var pos = LightProbeVolume.ComputeProbePosition(min, max, countX, countY, countZ, x, y, z);
                    var sh = isOccluded is null
                        ? unoccludedSky
                        : ProjectSkyWithOcclusion(pos, atmosphere, sun, sunTint, sunAzimuth, lowSun, isOccluded);

                    for (var i = 0; i < localLights.Length; i++)
                    {
                        ref readonly var light = ref localLights[i];
                        var toLight = light.Position - pos;
                        var distSq = toLight.LengthSquared();
                        var rangeSq = light.Range * light.Range;
                        if (distSq <= 1e-6f || distSq >= rangeSq)
                            continue;

                        var dist = MathF.Sqrt(distSq);
                        var dirToLight = toLight / dist;
                        var ratio2 = distSq / rangeSq;
                        var window = Math.Clamp(1f - ratio2 * ratio2, 0f, 1f);
                        var attenuation = (window * window) / (distSq + 0.35f);

                        if (light.OuterCosine > -0.99f && light.Direction.LengthSquared() > 1e-6f)
                        {
                            var spotDot = Vector3.Dot(-dirToLight, light.Direction);
                            attenuation *= SmoothStep(light.OuterCosine, light.InnerCosine, spotDot);
                        }

                        if (attenuation <= 1e-4f)
                            continue;

                        if (isOccluded is not null && isOccluded(pos, dirToLight, dist))
                            continue;

                        var irradiance = light.Color * (light.Intensity * attenuation);
                        sh = sh.AddDirectionalImpulse(dirToLight, irradiance);
                    }

                    probes[x + countX * (y + countY * z)] = sh;
                }
            }
        }

        return new LightProbeVolume(min, max, countX, countY, countZ, probes, intensity, blendDistance);
    }

    private static SphericalHarmonicsL2 ProjectSkyWithOcclusion(
        Vector3 probePos,
        ViewportAtmosphere atmosphere,
        Vector3 sun,
        Vector3 sunTint,
        Vector2 sunAzimuth,
        float lowSun,
        Func<Vector3, Vector3, float, bool> isOccluded)
    {
        const int polars = 12;
        const int azimuths = 24;
        var solidAngle = 4f * MathF.PI / (polars * azimuths);
        var sh = SphericalHarmonicsL2.Zero;

        for (var p = 0; p < polars; p++)
        {
            var cosTheta = 1f - 2f * (p + 0.5f) / polars;
            var sinTheta = MathF.Sqrt(MathF.Max(1f - cosTheta * cosTheta, 0f));
            for (var a = 0; a < azimuths; a++)
            {
                var phi = (a + 0.5f) / azimuths * 2f * MathF.PI;
                var dir = new Vector3(sinTheta * MathF.Cos(phi), cosTheta, sinTheta * MathF.Sin(phi));
                if (isOccluded(probePos, dir, float.PositiveInfinity))
                    continue;
                var radiance = SkyIrradiance.Radiance(atmosphere, dir, sun, sunTint, sunAzimuth, lowSun);
                sh = sh.AddSample(dir, radiance, solidAngle);
            }
        }

        return sh;
    }

    private static float SmoothStep(float edge0, float edge1, float value)
    {
        if (MathF.Abs(edge1 - edge0) < 1e-6f)
            return value >= edge1 ? 1f : 0f;
        var t = Math.Clamp((value - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
