using Smoke.Extensions;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Nine L2 real spherical-harmonic RGB irradiance coefficients (bands 0 to 2), using the same axis order
/// (<c>L00, L1-1 (y), L10 (z), L11 (x), L2-2 (xy), L2-1 (yz), L20 (3z²-1), L21 (xz), L22 (x²-y²)</c>)
/// and pre-applied cosine-lobe factors (<c>1, 2/3, 1/4</c>) as <see cref="SkyIrradiance"/>.
/// Evaluating for a unit normal returns diffuse irradiance divided by π.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly struct SphericalHarmonicsL2 : IEquatable<SphericalHarmonicsL2>
{
    /// <summary>Number of RGB SH coefficients (bands 0 to 2).</summary>
    public const int CoefficientCount = SkyIrradiance.CoefficientCount;

    private const float Y00 = 0.282095f;
    private const float Y1 = 0.488603f;
    private const float Y2M2 = 1.092548f;
    private const float Y2M1 = 1.092548f;
    private const float Y20 = 0.315392f;
    private const float Y21 = 1.092548f;
    private const float Y22 = 0.546274f;

    public readonly Vector3 C0;
    public readonly Vector3 C1;
    public readonly Vector3 C2;
    public readonly Vector3 C3;
    public readonly Vector3 C4;
    public readonly Vector3 C5;
    public readonly Vector3 C6;
    public readonly Vector3 C7;
    public readonly Vector3 C8;

    public SphericalHarmonicsL2(
        Vector3 c0, Vector3 c1, Vector3 c2,
        Vector3 c3, Vector3 c4, Vector3 c5,
        Vector3 c6, Vector3 c7, Vector3 c8)
    {
        C0 = c0;
        C1 = c1;
        C2 = c2;
        C3 = c3;
        C4 = c4;
        C5 = c5;
        C6 = c6;
        C7 = c7;
        C8 = c8;
    }

    public static SphericalHarmonicsL2 Zero => default;

    public Vector3 this[int index] => index switch
    {
        0 => C0,
        1 => C1,
        2 => C2,
        3 => C3,
        4 => C4,
        5 => C5,
        6 => C6,
        7 => C7,
        8 => C8,
        _ => throw new ArgumentOutOfRangeException(nameof(index), $"SH coefficient index must lie in [0, {CoefficientCount - 1}].")
    };

    /// <summary>Creates an isotropic L0 probe whose <see cref="Evaluate"/> returns <paramref name="color"/> for every normal.</summary>
    public static SphericalHarmonicsL2 FromConstant(Vector3 color)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(color);
        return new SphericalHarmonicsL2(color / Y00, default, default, default, default, default, default, default, default);
    }

    /// <summary>Creates an SH probe from a span of at least nine RGB coefficients.</summary>
    public static SphericalHarmonicsL2 FromSpan(ReadOnlySpan<Vector3> coefficients)
    {
        if (coefficients.Length < CoefficientCount)
            throw new ArgumentException($"Nine SH coefficients are required, got {coefficients.Length}.", nameof(coefficients));

        return new SphericalHarmonicsL2(
            coefficients[0], coefficients[1], coefficients[2],
            coefficients[3], coefficients[4], coefficients[5],
            coefficients[6], coefficients[7], coefficients[8]);
    }

    /// <summary>Projects the procedural sky and sun model from <see cref="SkyIrradiance"/> into an L2 SH probe.</summary>
    public static SphericalHarmonicsL2 FromSkyIrradiance(ViewportAtmosphere atmosphere, in DirectionalLight light)
    {
        Span<Vector3> coeffs = stackalloc Vector3[CoefficientCount];
        SkyIrradiance.Compute(atmosphere, in light, coeffs);
        return FromSpan(coeffs);
    }

    /// <summary>Copies the nine RGB coefficients into <paramref name="destination"/>.</summary>
    public void CopyTo(Span<Vector3> destination)
    {
        if (destination.Length < CoefficientCount)
            throw new ArgumentException($"Destination span must hold at least {CoefficientCount} Vector3 values.", nameof(destination));

        destination[0] = C0;
        destination[1] = C1;
        destination[2] = C2;
        destination[3] = C3;
        destination[4] = C4;
        destination[5] = C5;
        destination[6] = C6;
        destination[7] = C7;
        destination[8] = C8;
    }

    /// <summary>Writes the nine real L2 SH basis values for a unit direction into <paramref name="basis"/>.</summary>
    public static void EvaluateBasis(Vector3 direction, Span<float> basis)
    {
        if (basis.Length < CoefficientCount)
            throw new ArgumentException($"Basis span must hold at least {CoefficientCount} floats.", nameof(basis));

        basis[0] = Y00;
        basis[1] = Y1 * direction.Y;
        basis[2] = Y1 * direction.Z;
        basis[3] = Y1 * direction.X;
        basis[4] = Y2M2 * direction.X * direction.Y;
        basis[5] = Y2M1 * direction.Y * direction.Z;
        basis[6] = Y20 * (3f * direction.Z * direction.Z - 1f);
        basis[7] = Y21 * direction.X * direction.Z;
        basis[8] = Y22 * (direction.X * direction.X - direction.Y * direction.Y);
    }

    /// <summary>Returns the cosine-lobe convolution factor divided by π for SH coefficient index 0..8.</summary>
    public static float CosineLobe(int coefficient) => coefficient switch
    {
        0 => 1f,
        < 4 => 2f / 3f,
        _ => 0.25f
    };

    /// <summary>
    /// Evaluates diffuse irradiance divided by π for a unit surface normal, clamped to non-negative RGB. Allocation-free.
    /// </summary>
    public Vector3 Evaluate(Vector3 normal) => Vector3.Max(EvaluateUnclamped(normal), Vector3.Zero);

    /// <summary>Evaluates the raw L2 SH sum for a unit surface normal without clamping negative ringing.</summary>
    public Vector3 EvaluateUnclamped(Vector3 normal)
    {
        return C0 * Y00
             + C1 * (Y1 * normal.Y)
             + C2 * (Y1 * normal.Z)
             + C3 * (Y1 * normal.X)
             + C4 * (Y2M2 * normal.X * normal.Y)
             + C5 * (Y2M1 * normal.Y * normal.Z)
             + C6 * (Y20 * (3f * normal.Z * normal.Z - 1f))
             + C7 * (Y21 * normal.X * normal.Z)
             + C8 * (Y22 * (normal.X * normal.X - normal.Y * normal.Y));
    }

    /// <summary>
    /// Projects a radiance sample coming from unit direction <paramref name="direction"/> covering
    /// <paramref name="solidAngle"/> steradians and adds it to this probe with cosine-lobe convolution applied.
    /// </summary>
    public SphericalHarmonicsL2 AddSample(Vector3 direction, Vector3 radiance, float solidAngle) =>
        AddDirectionalImpulse(direction, radiance * solidAngle);

    /// <summary>
    /// Projects an impulse of integrated radiance (<c>radiance * solidAngle</c>) from unit direction
    /// <paramref name="direction"/> and adds it to this probe with cosine-lobe convolution applied.
    /// </summary>
    public SphericalHarmonicsL2 AddDirectionalImpulse(Vector3 direction, Vector3 irradiance)
    {
        var w0 = irradiance * (Y00 * 1f);
        var w1 = irradiance * (Y1 * (2f / 3f));
        var w2 = irradiance * 0.25f;
        return new SphericalHarmonicsL2(
            C0 + w0,
            C1 + w1 * direction.Y,
            C2 + w1 * direction.Z,
            C3 + w1 * direction.X,
            C4 + w2 * (Y2M2 * direction.X * direction.Y),
            C5 + w2 * (Y2M1 * direction.Y * direction.Z),
            C6 + w2 * (Y20 * (3f * direction.Z * direction.Z - 1f)),
            C7 + w2 * (Y21 * direction.X * direction.Z),
            C8 + w2 * (Y22 * (direction.X * direction.X - direction.Y * direction.Y)));
    }

    public static SphericalHarmonicsL2 Add(in SphericalHarmonicsL2 a, in SphericalHarmonicsL2 b) => new(
        a.C0 + b.C0, a.C1 + b.C1, a.C2 + b.C2,
        a.C3 + b.C3, a.C4 + b.C4, a.C5 + b.C5,
        a.C6 + b.C6, a.C7 + b.C7, a.C8 + b.C8);

    public static SphericalHarmonicsL2 Scale(in SphericalHarmonicsL2 sh, float factor) => new(
        sh.C0 * factor, sh.C1 * factor, sh.C2 * factor,
        sh.C3 * factor, sh.C4 * factor, sh.C5 * factor,
        sh.C6 * factor, sh.C7 * factor, sh.C8 * factor);

    public static SphericalHarmonicsL2 Lerp(in SphericalHarmonicsL2 a, in SphericalHarmonicsL2 b, float t) => new(
        Vector3.Lerp(a.C0, b.C0, t),
        Vector3.Lerp(a.C1, b.C1, t),
        Vector3.Lerp(a.C2, b.C2, t),
        Vector3.Lerp(a.C3, b.C3, t),
        Vector3.Lerp(a.C4, b.C4, t),
        Vector3.Lerp(a.C5, b.C5, t),
        Vector3.Lerp(a.C6, b.C6, t),
        Vector3.Lerp(a.C7, b.C7, t),
        Vector3.Lerp(a.C8, b.C8, t));

    public static SphericalHarmonicsL2 operator +(SphericalHarmonicsL2 left, SphericalHarmonicsL2 right) => Add(in left, in right);
    public static SphericalHarmonicsL2 operator *(SphericalHarmonicsL2 sh, float factor) => Scale(in sh, factor);
    public static SphericalHarmonicsL2 operator *(float factor, SphericalHarmonicsL2 sh) => Scale(in sh, factor);

    public bool Equals(SphericalHarmonicsL2 other) =>
        C0 == other.C0 && C1 == other.C1 && C2 == other.C2 &&
        C3 == other.C3 && C4 == other.C4 && C5 == other.C5 &&
        C6 == other.C6 && C7 == other.C7 && C8 == other.C8;

    public override bool Equals(object? obj) => obj is SphericalHarmonicsL2 other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(C0);
        hash.Add(C1);
        hash.Add(C2);
        hash.Add(C3);
        hash.Add(C4);
        hash.Add(C5);
        hash.Add(C6);
        hash.Add(C7);
        hash.Add(C8);
        return hash.ToHashCode();
    }

    public static bool operator ==(SphericalHarmonicsL2 left, SphericalHarmonicsL2 right) => left.Equals(right);
    public static bool operator !=(SphericalHarmonicsL2 left, SphericalHarmonicsL2 right) => !left.Equals(right);
}

/// <summary>
/// Regular 3D world-space grid of L2 spherical-harmonic light probes providing diffuse global illumination
/// via trilinear interpolation and smooth box-boundary blending. Portable and usable headlessly.
/// </summary>
public sealed class LightProbeVolume
{
    /// <summary>Maximum number of probes supported in a single volume (<c>CountX * CountY * CountZ</c>).</summary>
    public const int MaxProbes = 4096;

    private readonly SphericalHarmonicsL2[] _probes;

    public LightProbeVolume(
        Vector3 boundsMin,
        Vector3 boundsMax,
        int countX,
        int countY,
        int countZ,
        ReadOnlySpan<SphericalHarmonicsL2> probes,
        float intensity = 1f,
        float blendDistance = 2f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(boundsMin);
        ArgumentOutOfRangeException.ThrowIfNotFinite(boundsMax);
        ArgumentOutOfRangeException.ThrowIfLessThan(countX, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(countY, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(countZ, 1);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(intensity);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(blendDistance);

        var totalLong = (long)countX * countY * countZ;
        if (totalLong > MaxProbes)
            throw new ArgumentOutOfRangeException(nameof(probes), $"A light probe volume supports at most {MaxProbes} probes, got {totalLong}.");

        var total = (int)totalLong;
        if (probes.Length != total)
            throw new ArgumentException($"Expected {total} probes ({countX}x{countY}x{countZ}), got {probes.Length}.", nameof(probes));

        BoundsMin = Vector3.Min(boundsMin, boundsMax);
        BoundsMax = Vector3.Max(boundsMin, boundsMax);
        CountX = countX;
        CountY = countY;
        CountZ = countZ;
        Intensity = intensity;
        BlendDistance = blendDistance;
        _probes = probes.ToArray();
    }

    public Vector3 BoundsMin { get; }
    public Vector3 BoundsMax { get; }
    public int CountX { get; }
    public int CountY { get; }
    public int CountZ { get; }
    public float Intensity { get; }
    public float BlendDistance { get; }
    public int ProbeCount => _probes.Length;
    public ReadOnlySpan<SphericalHarmonicsL2> Probes => _probes;

    /// <summary>Returns the flat probe index for grid coordinates (<paramref name="x"/>, <paramref name="y"/>, <paramref name="z"/>).</summary>
    public int ProbeIndex(int x, int y, int z)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(x);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(x, CountX);
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(y, CountY);
        ArgumentOutOfRangeException.ThrowIfNegative(z);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(z, CountZ);
        return x + CountX * (y + CountY * z);
    }

    /// <summary>Returns the world-space position of grid probe (<paramref name="x"/>, <paramref name="y"/>, <paramref name="z"/>).</summary>
    public Vector3 GetProbePosition(int x, int y, int z)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(x);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(x, CountX);
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(y, CountY);
        ArgumentOutOfRangeException.ThrowIfNegative(z);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(z, CountZ);
        return ComputeProbePosition(BoundsMin, BoundsMax, CountX, CountY, CountZ, x, y, z);
    }

    /// <summary>Computes the world-space position of a probe cell without requiring an allocated volume.</summary>
    public static Vector3 ComputeProbePosition(
        Vector3 boundsMin,
        Vector3 boundsMax,
        int countX,
        int countY,
        int countZ,
        int x,
        int y,
        int z)
    {
        var tx = countX > 1 ? x / (float)(countX - 1) : 0.5f;
        var ty = countY > 1 ? y / (float)(countY - 1) : 0.5f;
        var tz = countZ > 1 ? z / (float)(countZ - 1) : 0.5f;
        return new Vector3(
            boundsMin.X + (boundsMax.X - boundsMin.X) * tx,
            boundsMin.Y + (boundsMax.Y - boundsMin.Y) * ty,
            boundsMin.Z + (boundsMax.Z - boundsMin.Z) * tz);
    }

    /// <summary>
    /// Evaluates the smooth influence weight in <c>[0, 1]</c> inside <c>[BoundsMin, BoundsMax]</c>,
    /// fading linearly over <see cref="BlendDistance"/> from the outer boundary. Allocation-free.
    /// </summary>
    public float ComputeWeight(Vector3 worldPosition)
    {
        if (BlendDistance <= 1e-4f)
        {
            return worldPosition.X >= BoundsMin.X && worldPosition.X <= BoundsMax.X &&
                   worldPosition.Y >= BoundsMin.Y && worldPosition.Y <= BoundsMax.Y &&
                   worldPosition.Z >= BoundsMin.Z && worldPosition.Z <= BoundsMax.Z
                ? 1f
                : 0f;
        }

        return ReflectionProbe.ComputeBoxWeight(worldPosition, BoundsMin, BoundsMax, BlendDistance);
    }

    /// <summary>
    /// Trilinearly interpolates the eight surrounding grid probes at <paramref name="worldPosition"/>,
    /// clamping coordinates to the volume boundaries. Allocation-free.
    /// </summary>
    public SphericalHarmonicsL2 SampleSh(Vector3 worldPosition)
    {
        var extent = Vector3.Max(BoundsMax - BoundsMin, new Vector3(1e-5f));
        var uvw = Vector3.Clamp((worldPosition - BoundsMin) / extent, Vector3.Zero, Vector3.One);

        var gx = uvw.X * (CountX - 1);
        var gy = uvw.Y * (CountY - 1);
        var gz = uvw.Z * (CountZ - 1);

        var x0 = (int)MathF.Floor(gx);
        var y0 = (int)MathF.Floor(gy);
        var z0 = (int)MathF.Floor(gz);

        var x1 = Math.Min(x0 + 1, CountX - 1);
        var y1 = Math.Min(y0 + 1, CountY - 1);
        var z1 = Math.Min(z0 + 1, CountZ - 1);

        var fx = gx - x0;
        var fy = gy - y0;
        var fz = gz - z0;

        var cxy = CountX * CountY;
        var probes = _probes;
        ref readonly var p000 = ref probes[x0 + CountX * y0 + cxy * z0];
        ref readonly var p100 = ref probes[x1 + CountX * y0 + cxy * z0];
        ref readonly var p010 = ref probes[x0 + CountX * y1 + cxy * z0];
        ref readonly var p110 = ref probes[x1 + CountX * y1 + cxy * z0];
        ref readonly var p001 = ref probes[x0 + CountX * y0 + cxy * z1];
        ref readonly var p101 = ref probes[x1 + CountX * y0 + cxy * z1];
        ref readonly var p011 = ref probes[x0 + CountX * y1 + cxy * z1];
        ref readonly var p111 = ref probes[x1 + CountX * y1 + cxy * z1];

        var c00 = SphericalHarmonicsL2.Lerp(in p000, in p100, fx);
        var c10 = SphericalHarmonicsL2.Lerp(in p010, in p110, fx);
        var c01 = SphericalHarmonicsL2.Lerp(in p001, in p101, fx);
        var c11 = SphericalHarmonicsL2.Lerp(in p011, in p111, fx);
        var c0 = SphericalHarmonicsL2.Lerp(in c00, in c10, fy);
        var c1 = SphericalHarmonicsL2.Lerp(in c01, in c11, fy);
        return SphericalHarmonicsL2.Lerp(in c0, in c1, fz);
    }

    /// <summary>
    /// Evaluates scaled diffuse irradiance divided by π at <paramref name="worldPosition"/> for a unit
    /// <paramref name="normal"/>, clamped to volume boundaries. Allocation-free.
    /// </summary>
    public Vector3 EvaluateIrradiance(Vector3 worldPosition, Vector3 normal) =>
        SampleSh(worldPosition).Evaluate(normal) * Intensity;

    /// <summary>
    /// Samples diffuse irradiance and its smooth box blend weight at <paramref name="worldPosition"/>.
    /// Returns <see langword="false"/> with zero weight when outside the volume. Allocation-free.
    /// </summary>
    public bool TrySample(Vector3 worldPosition, Vector3 normal, out Vector3 irradiance, out float weight)
    {
        weight = ComputeWeight(worldPosition);
        if (weight <= 0f)
        {
            irradiance = Vector3.Zero;
            return false;
        }

        irradiance = EvaluateIrradiance(worldPosition, normal);
        return true;
    }

    /// <summary>
    /// Blends diffuse irradiance across one or more overlapping volumes with <paramref name="fallbackIrradiance"/>
    /// (for example outdoor sky irradiance). Allocation-free.
    /// </summary>
    public static Vector3 EvaluateBlended(
        ReadOnlySpan<LightProbeVolume> volumes,
        Vector3 worldPosition,
        Vector3 normal,
        Vector3 fallbackIrradiance)
    {
        var weightedSum = Vector3.Zero;
        var totalWeight = 0f;
        for (var i = 0; i < volumes.Length; i++)
        {
            if (volumes[i].TrySample(worldPosition, normal, out var irr, out var w))
            {
                weightedSum += irr * w;
                totalWeight += w;
            }
        }

        if (totalWeight <= 0f)
            return fallbackIrradiance;

        var blendedProbes = weightedSum / totalWeight;
        return totalWeight >= 1f
            ? blendedProbes
            : Vector3.Lerp(fallbackIrradiance, blendedProbes, totalWeight);
    }
}
