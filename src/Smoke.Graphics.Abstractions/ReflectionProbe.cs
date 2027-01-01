using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Local reflection probe with parallax box projection inside an axis-aligned world-space volume.
/// </summary>
public readonly record struct ReflectionProbe(
    Vector3 Position,
    Vector3 BoxMin,
    Vector3 BoxMax,
    Vector3 Tint,
    float Intensity,
    float BlendDistance)
{
    public const int MaxProbes = 16;

    public static ReflectionProbe CreateValidated(
        Vector3 position,
        Vector3 boxMin,
        Vector3 boxMax,
        Vector3 tint,
        float intensity = 1f,
        float blendDistance = 2f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        ArgumentOutOfRangeException.ThrowIfNotFinite(boxMin);
        ArgumentOutOfRangeException.ThrowIfNotFinite(boxMax);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(tint);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(intensity);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(blendDistance);

        var min = Vector3.Min(boxMin, boxMax);
        var max = Vector3.Max(boxMin, boxMax);
        return new ReflectionProbe(position, min, max, tint, intensity, blendDistance);
    }

    /// <summary>
    /// Computes the box-parallax corrected reflection vector from a world-space surface position
    /// to this probe's bounding volume, for localized interior/alley cubemap sampling.
    /// </summary>
    public static Vector3 ProjectBoxDirection(
        Vector3 worldPosition,
        Vector3 reflectionDirection,
        Vector3 probePosition,
        Vector3 boxMin,
        Vector3 boxMax)
    {
        var invX = MathF.Abs(reflectionDirection.X) > 1e-6f ? 1f / reflectionDirection.X : 1e6f;
        var invY = MathF.Abs(reflectionDirection.Y) > 1e-6f ? 1f / reflectionDirection.Y : 1e6f;
        var invZ = MathF.Abs(reflectionDirection.Z) > 1e-6f ? 1f / reflectionDirection.Z : 1e6f;
        var invDir = new Vector3(invX, invY, invZ);

        var first = (boxMax - worldPosition) * invDir;
        var second = (boxMin - worldPosition) * invDir;
        var furthest = Vector3.Max(first, second);
        var dist = MathF.Max(MathF.Min(MathF.Min(furthest.X, furthest.Y), furthest.Z), 0f);
        var intersect = worldPosition + reflectionDirection * dist;
        var toHit = intersect - probePosition;
        var lenSq = toHit.LengthSquared();
        return lenSq > 1e-8f ? Vector3.Normalize(toHit) : reflectionDirection;
    }

    /// <summary>
    /// Evaluates smooth probe influence weight in [0, 1] inside [boxMin, boxMax], fading linearly over <paramref name="blendDistance"/>.
    /// </summary>
    public static float ComputeBoxWeight(Vector3 worldPosition, Vector3 boxMin, Vector3 boxMax, float blendDistance)
    {
        var invBlend = 1f / MathF.Max(blendDistance, 1e-4f);
        var dMin = (worldPosition - boxMin) * invBlend;
        var dMax = (boxMax - worldPosition) * invBlend;
        var minDist = MathF.Min(MathF.Min(dMin.X, dMin.Y), MathF.Min(dMin.Z, MathF.Min(dMax.X, MathF.Min(dMax.Y, dMax.Z))));
        return Math.Clamp(minDist, 0f, 1f);
    }
}

/// <summary>
/// Generates a 256×256 split-sum GGX BRDF integration lookup table (scale, bias in FP16 RG)
/// using Hammersley importance sampling.
/// </summary>
public static class BrdfLutBuilder
{
    public const int DefaultResolution = 256;
    private const int SampleCount = 64;

    public static void GenerateR16G16Sfloat(Span<Half> destinationRgPairs, int resolution = DefaultResolution)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(resolution, 0);
        if (destinationRgPairs.Length < resolution * resolution * 2)
            throw new ArgumentException("Destination span must hold width * height * 2 Half values.", nameof(destinationRgPairs));

        Span<float> cosPhi = stackalloc float[SampleCount];
        Span<float> radicalInverse = stackalloc float[SampleCount];
        for (var i = 0; i < SampleCount; i++)
        {
            cosPhi[i] = MathF.Cos(2f * MathF.PI * (i / (float)SampleCount));
            radicalInverse[i] = RadicalInverseVdc((uint)i);
        }

        // The half vectors depend on roughness only, so a row shares them. Y is not needed because the view vector has none.
        Span<float> halfX = stackalloc float[SampleCount];
        Span<float> halfZ = stackalloc float[SampleCount];
        for (var y = 0; y < resolution; y++)
        {
            var roughness = Math.Clamp((y + 0.5f) / resolution, 0.02f, 1f);
            var alpha = roughness * roughness;
            var alpha2 = alpha * alpha;
            for (var i = 0; i < SampleCount; i++)
            {
                var u2 = radicalInverse[i];
                var cosTheta = MathF.Sqrt(MathF.Max((1f - u2) / MathF.Max(1f + (alpha2 - 1f) * u2, 1e-6f), 0f));
                halfX[i] = cosPhi[i] * MathF.Sqrt(MathF.Max(1f - cosTheta * cosTheta, 0f));
                halfZ[i] = cosTheta;
            }
            for (var x = 0; x < resolution; x++)
            {
                var nDotV = Math.Clamp((x + 0.5f) / resolution, 0.001f, 1f);
                var (scale, bias) = IntegrateBrdf(nDotV, alpha, halfX, halfZ);
                var offset = (y * resolution + x) * 2;
                destinationRgPairs[offset] = (Half)scale;
                destinationRgPairs[offset + 1] = (Half)bias;
            }
        }
    }

    private static (float Scale, float Bias) IntegrateBrdf(float nDotV, float alpha, ReadOnlySpan<float> halfX, ReadOnlySpan<float> halfZ)
    {
        // Split-sum IBL uses G_IBL k = roughness^2 / 2 (Karis 2013).
        var k = alpha * 0.5f;
        var g1V = nDotV / (nDotV * (1f - k) + k);
        var viewX = new Vector<float>(MathF.Sqrt(MathF.Max(1f - nDotV * nDotV, 0f)));
        var viewZ = new Vector<float>(nDotV);
        var geometryK = new Vector<float>(k);
        var geometryScale = new Vector<float>(1f - k);
        var minimum = new Vector<float>(1e-5f);
        var a = Vector<float>.Zero;
        var b = Vector<float>.Zero;
        // SampleCount is a multiple of every vector width.
        for (var i = 0; i < SampleCount; i += Vector<float>.Count)
        {
            var hX = new Vector<float>(halfX[i..]);
            var hZ = new Vector<float>(halfZ[i..]);
            var vDotH = viewX * hX + viewZ * hZ;
            var nDotL = Vector.Max(2f * vDotH * hZ - viewZ, Vector<float>.Zero);
            vDotH = Vector.Max(vDotH, Vector<float>.Zero);

            // Zero where the light is below the horizon, because nDotL is zero and k is positive.
            var g = g1V * nDotL / (nDotL * geometryScale + geometryK);
            var gVis = g * vDotH / Vector.Max(hZ * viewZ, minimum);
            var oneMinus = Vector<float>.One - vDotH;
            var squared = oneMinus * oneMinus;
            var fc = squared * squared * oneMinus;
            a += (Vector<float>.One - fc) * gVis;
            b += fc * gVis;
        }

        const float invSamples = 1f / SampleCount;
        return (Math.Clamp(Vector.Sum(a) * invSamples, 0f, 1f), Math.Clamp(Vector.Sum(b) * invSamples, 0f, 1f));
    }

    private static float RadicalInverseVdc(uint bits)
    {
        bits = (bits << 16) | (bits >> 16);
        bits = ((bits & 0x55555555u) << 1) | ((bits & 0xAAAAAAAAu) >> 1);
        bits = ((bits & 0x33333333u) << 2) | ((bits & 0xCCCCCCCCu) >> 2);
        bits = ((bits & 0x0F0F0F0Fu) << 4) | ((bits & 0xF0F0F0F0u) >> 4);
        bits = ((bits & 0x00FF00FFu) << 8) | ((bits & 0xFF00FF00u) >> 8);
        return bits * 2.3283064365386963e-10f;
    }
}

/// <summary>
/// Builds a 5-mip 64×64 prefiltered HDR sky environment cubemap (FP16 RGBA) from atmospheric horizon, sky, and ground colors.
/// </summary>
public static class PrefilteredSkyCubemapBuilder
{
    public const int BaseResolution = 64;
    public const int MipLevels = 5; // 64, 32, 16, 8, 4
    private const int PrefilterSamples = 24;

    public static int TotalHalfCount
    {
        get
        {
            var total = 0;
            var size = BaseResolution;
            for (var mip = 0; mip < MipLevels; mip++)
            {
                total += 6 * size * size * 4;
                size >>= 1;
            }
            return total;
        }
    }

    public static Vector3 GetFaceDirection(int face, float s, float t) => face switch
    {
        0 => Vector3.Normalize(new Vector3(1f, -t, -s)),
        1 => Vector3.Normalize(new Vector3(-1f, -t, s)),
        2 => Vector3.Normalize(new Vector3(s, 1f, t)),
        3 => Vector3.Normalize(new Vector3(s, -1f, -t)),
        4 => Vector3.Normalize(new Vector3(s, -t, 1f)),
        _ => Vector3.Normalize(new Vector3(-s, -t, -1f))
    };

    public static void BuildR16G16B16A16Sfloat(
        Span<Half> destinationRgbaHalfs,
        Vector3 horizonColor,
        Vector3 zenithColor,
        Vector3 skyAmbient,
        Vector3 groundAmbient,
        Vector3 sunDirection,
        Vector3 sunColor)
    {
        if (destinationRgbaHalfs.Length < TotalHalfCount)
            throw new ArgumentException("Destination span too small for prefiltered cubemap mip chain.", nameof(destinationRgbaHalfs));

        var sunDirNorm = sunDirection.LengthSquared() > 1e-6f ? Vector3.Normalize(sunDirection) : Vector3.UnitY;
        var sunElevation = Math.Clamp(sunDirNorm.Y * 2.5f, 0f, 1f);
        var cursor = 0;
        var size = BaseResolution;

        for (var mip = 0; mip < MipLevels; mip++)
        {
            var roughness = mip / (float)(MipLevels - 1);
            var alpha = roughness * roughness;
            var alpha2 = alpha * alpha;
            var invSize = 1f / size;

            for (var face = 0; face < 6; face++)
            {
                for (var y = 0; y < size; y++)
                {
                    var t = (y + 0.5f) * invSize * 2f - 1f;
                    for (var x = 0; x < size; x++)
                    {
                        var s = (x + 0.5f) * invSize * 2f - 1f;
                        var n = GetFaceDirection(face, s, t);

                        Vector3 accum;
                        if (mip == 0)
                        {
                            accum = EvaluateSkyRadiance(n, horizonColor, zenithColor, skyAmbient, groundAmbient, sunDirNorm, sunColor, sunElevation);
                        }
                        else
                        {
                            accum = PrefilterSample(n, alpha2, horizonColor, zenithColor, skyAmbient, groundAmbient, sunDirNorm, sunColor, sunElevation);
                        }

                        destinationRgbaHalfs[cursor++] = (Half)accum.X;
                        destinationRgbaHalfs[cursor++] = (Half)accum.Y;
                        destinationRgbaHalfs[cursor++] = (Half)accum.Z;
                        destinationRgbaHalfs[cursor++] = (Half)1f;
                    }
                }
            }
            size >>= 1;
        }
    }

    private static Vector3 EvaluateSkyRadiance(
        Vector3 dir,
        Vector3 horizonColor,
        Vector3 zenithColor,
        Vector3 skyAmbient,
        Vector3 groundAmbient,
        Vector3 sunDir,
        Vector3 sunColor,
        float sunElevation)
    {
        var dirXzLen = MathF.Sqrt(dir.X * dir.X + dir.Z * dir.Z);
        var sunXzLen = MathF.Sqrt(sunDir.X * sunDir.X + sunDir.Z * sunDir.Z);
        var sunAz = (dirXzLen > 1e-4f && sunXzLen > 1e-4f)
            ? MathF.Pow(MathF.Max((dir.X * sunDir.X + dir.Z * sunDir.Z) / (dirXzLen * sunXzLen), 0f), 3f)
            : 0f;

        var horizonWarm = Vector3.Lerp(horizonColor, horizonColor + sunColor * 0.12f, sunAz * sunElevation);
        var upper = Vector3.Max(skyAmbient * 1.35f, zenithColor * 0.85f);
        var skyRefl = Vector3.Lerp(horizonWarm, upper, MathF.Sqrt(MathF.Max(dir.Y, 0f)));
        var groundRefl = groundAmbient * 0.85f;
        var t = SmoothStep(-0.20f, 0.14f, dir.Y);
        return Vector3.Lerp(groundRefl, skyRefl, t);
    }

    private static Vector3 PrefilterSample(
        Vector3 n,
        float alpha2,
        Vector3 horizonColor,
        Vector3 zenithColor,
        Vector3 skyAmbient,
        Vector3 groundAmbient,
        Vector3 sunDir,
        Vector3 sunColor,
        float sunElevation)
    {
        var up = MathF.Abs(n.Z) < 0.999f ? Vector3.UnitZ : Vector3.UnitX;
        var tangent = Vector3.Normalize(Vector3.Cross(up, n));
        var bitangent = Vector3.Cross(n, tangent);

        var accumColor = Vector3.Zero;
        var totalWeight = 0f;

        for (uint i = 0; i < PrefilterSamples; i++)
        {
            var u1 = i / (float)PrefilterSamples;
            var u2 = RadicalInverse(i);
            var phi = 2f * MathF.PI * u1;
            var cosTheta = MathF.Sqrt(MathF.Max((1f - u2) / MathF.Max(1f + (alpha2 - 1f) * u2, 1e-6f), 0f));
            var sinTheta = MathF.Sqrt(MathF.Max(1f - cosTheta * cosTheta, 0f));

            var localH = new Vector3(MathF.Cos(phi) * sinTheta, MathF.Sin(phi) * sinTheta, cosTheta);
            var h = Vector3.Normalize(tangent * localH.X + bitangent * localH.Y + n * localH.Z);
            var l = Vector3.Normalize(2f * Vector3.Dot(n, h) * h - n);

            var nDotL = MathF.Max(Vector3.Dot(n, l), 0f);
            if (nDotL > 0f)
            {
                accumColor += EvaluateSkyRadiance(l, horizonColor, zenithColor, skyAmbient, groundAmbient, sunDir, sunColor, sunElevation) * nDotL;
                totalWeight += nDotL;
            }
        }

        return totalWeight > 1e-5f
            ? accumColor / totalWeight
            : EvaluateSkyRadiance(n, horizonColor, zenithColor, skyAmbient, groundAmbient, sunDir, sunColor, sunElevation);
    }

    private static float SmoothStep(float e0, float e1, float x)
    {
        var t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float RadicalInverse(uint bits)
    {
        bits = (bits << 16) | (bits >> 16);
        bits = ((bits & 0x55555555u) << 1) | ((bits & 0xAAAAAAAAu) >> 1);
        bits = ((bits & 0x33333333u) << 2) | ((bits & 0xCCCCCCCCu) >> 2);
        bits = ((bits & 0x0F0F0F0Fu) << 4) | ((bits & 0xF0F0F0F0u) >> 4);
        bits = ((bits & 0x00FF00FFu) << 8) | ((bits & 0xFF00FF00u) >> 8);
        return bits * 2.3283064365386963e-10f;
    }
}
