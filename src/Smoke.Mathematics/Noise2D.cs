using Smoke.Extensions;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Mathematics;

/// <summary>
/// Deterministic, zero-allocation 2D gradient noise, fractional Brownian motion (FBM),
/// and spatial cell hashing with portable <see cref="Vector{T}"/> SIMD batch and grid evaluation.
/// </summary>
public static class Noise2D
{
    private const uint PrimeX = 0x9E3779B1u;
    private const uint PrimeY = 0x85EBCA77u;
    private const uint PrimeSeed = 0xC2B2AE3Du;
    private const uint MixMul1 = 0x27D4EB2Fu;
    private const uint MixMul2 = 0x165667B1u;

    private const float InvSqrt2 = 0.70710678f;
    private const float Sqrt2 = 1.41421356f;
    private const float Uint24ToUnitFloat = 1f / 16777216f;

    /// <summary>Returns a deterministic 32-bit hash for integer 2D grid coordinates and a seed.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint HashCell(int x, int y, int seed = 0)
    {
        unchecked
        {
            var h = ((uint)x * PrimeX) ^ ((uint)y * PrimeY) ^ ((uint)seed * PrimeSeed);
            h ^= h >> 15;
            h *= MixMul1;
            h ^= h >> 13;
            h *= MixMul2;
            h ^= h >> 16;
            return h;
        }
    }

    /// <summary>Returns a deterministic uniform value in [0, 1) for integer 2D grid coordinates.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float HashCell01(int x, int y, int seed = 0) =>
        (HashCell(x, y, seed) >> 8) * Uint24ToUnitFloat;

    /// <summary>
    /// Returns a deterministic 2D offset in [0, 1) × [0, 1) for stratified/jittered cell scatter
    /// (foliage, rocks, debris).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector2 HashCellVector2(int x, int y, int seed = 0)
    {
        var h0 = HashCell(x, y, seed);
        var h1 = HashCell(x, y, unchecked(seed + 0x517CC1B7));
        return new Vector2((h0 >> 8) * Uint24ToUnitFloat, (h1 >> 8) * Uint24ToUnitFloat);
    }

    /// <summary>Evaluates 2D unit-gradient Perlin noise normalized to [-1, 1].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Sample(float x, float y, int seed = 0)
    {
        var fx = MathF.Floor(x);
        var fy = MathF.Floor(y);
        var x0 = (int)fx;
        var y0 = (int)fy;
        var x1 = unchecked(x0 + 1);
        var y1 = unchecked(y0 + 1);

        var dx0 = x - fx;
        var dy0 = y - fy;
        var dx1 = dx0 - 1f;
        var dy1 = dy0 - 1f;

        var u = Fade(dx0);
        var v = Fade(dy0);

        var n00 = GradientDot(HashCell(x0, y0, seed), dx0, dy0);
        var n10 = GradientDot(HashCell(x1, y0, seed), dx1, dy0);
        var n01 = GradientDot(HashCell(x0, y1, seed), dx0, dy1);
        var n11 = GradientDot(HashCell(x1, y1, seed), dx1, dy1);

        var nx0 = n00 + u * (n10 - n00);
        var nx1 = n01 + u * (n11 - n01);
        return (nx0 + v * (nx1 - nx0)) * Sqrt2;
    }

    /// <summary>Evaluates 2D gradient noise remapped to [0, 1].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Sample01(float x, float y, int seed = 0) =>
        Math.Clamp(Sample(x, y, seed) * 0.5f + 0.5f, 0f, 1f);

    /// <summary>Evaluates normalized 2D fractional Brownian motion (FBM) in [-1, 1].</summary>
    public static float Fbm(
        float x,
        float y,
        int seed = 0,
        int octaves = 4,
        float lacunarity = 2f,
        float gain = 0.5f)
    {
        ValidateFbmParameters(octaves, lacunarity, gain);

        var sum = 0f;
        var amplitude = 1f;
        var maxAmplitude = 0f;
        var frequency = 1f;

        for (var o = 0; o < octaves; o++)
        {
            sum += Sample(x * frequency, y * frequency, unchecked(seed + o * 1013)) * amplitude;
            maxAmplitude += amplitude;
            frequency *= lacunarity;
            amplitude *= gain;
        }

        return sum / maxAmplitude;
    }

    /// <summary>Evaluates normalized 2D fractional Brownian motion (FBM) remapped to [0, 1].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Fbm01(
        float x,
        float y,
        int seed = 0,
        int octaves = 4,
        float lacunarity = 2f,
        float gain = 0.5f) =>
        Math.Clamp(Fbm(x, y, seed, octaves, lacunarity, gain) * 0.5f + 0.5f, 0f, 1f);

    /// <summary>
    /// Evaluates 2D gradient noise for arbitrary coordinate pairs using portable SIMD (<see cref="Vector{T}"/>)
    /// with a scalar tail. Output values lie in [-1, 1].
    /// </summary>
    public static void SampleBatch(
        ReadOnlySpan<float> xs,
        ReadOnlySpan<float> ys,
        Span<float> destination,
        int seed = 0)
    {
        if (xs.Length != ys.Length)
            throw new ArgumentException("Coordinate spans must have the same length.", nameof(ys));
        if (destination.Length < xs.Length)
            throw new ArgumentException("Destination span is shorter than the coordinate spans.", nameof(destination));

        var count = xs.Length;
        var i = 0;

        if (Vector.IsHardwareAccelerated && count >= Vector<float>.Count)
        {
            var simdWidth = Vector<float>.Count;
            var limit = count - simdWidth;
            var vSeed = new Vector<uint>((uint)seed);

            for (; i <= limit; i += simdWidth)
            {
                var vx = new Vector<float>(xs.Slice(i, simdWidth));
                var vy = new Vector<float>(ys.Slice(i, simdWidth));
                SampleVector(vx, vy, vSeed).CopyTo(destination.Slice(i, simdWidth));
            }
        }

        for (; i < count; i++)
            destination[i] = Sample(xs[i], ys[i], seed);
    }

    /// <summary>
    /// Evaluates normalized 2D FBM for arbitrary coordinate pairs using portable SIMD (<see cref="Vector{T}"/>)
    /// with a scalar tail. Output values lie in [-1, 1].
    /// </summary>
    public static void FbmBatch(
        ReadOnlySpan<float> xs,
        ReadOnlySpan<float> ys,
        Span<float> destination,
        int seed = 0,
        int octaves = 4,
        float lacunarity = 2f,
        float gain = 0.5f)
    {
        if (xs.Length != ys.Length)
            throw new ArgumentException("Coordinate spans must have the same length.", nameof(ys));
        if (destination.Length < xs.Length)
            throw new ArgumentException("Destination span is shorter than the coordinate spans.", nameof(destination));
        ValidateFbmParameters(octaves, lacunarity, gain);

        var count = xs.Length;
        var i = 0;

        if (Vector.IsHardwareAccelerated && count >= Vector<float>.Count)
        {
            var simdWidth = Vector<float>.Count;
            var limit = count - simdWidth;
            var invMaxAmplitude = new Vector<float>(1f / ComputeMaxAmplitude(octaves, gain));

            for (; i <= limit; i += simdWidth)
            {
                var vx = new Vector<float>(xs.Slice(i, simdWidth));
                var vy = new Vector<float>(ys.Slice(i, simdWidth));
                var vSum = Vector<float>.Zero;
                var amplitude = 1f;
                var frequency = 1f;

                for (var o = 0; o < octaves; o++)
                {
                    var vFreq = new Vector<float>(frequency);
                    var vAmp = new Vector<float>(amplitude);
                    var vSeed = new Vector<uint>(unchecked((uint)(seed + o * 1013)));
                    vSum += SampleVector(vx * vFreq, vy * vFreq, vSeed) * vAmp;
                    frequency *= lacunarity;
                    amplitude *= gain;
                }

                (vSum * invMaxAmplitude).CopyTo(destination.Slice(i, simdWidth));
            }
        }

        for (; i < count; i++)
            destination[i] = Fbm(xs[i], ys[i], seed, octaves, lacunarity, gain);
    }

    /// <summary>
    /// Evaluates 2D gradient noise over a regular row-major grid into <paramref name="destination"/>
    /// without requiring caller coordinate buffers. Output values lie in [-1, 1].
    /// </summary>
    public static void SampleGrid(
        float originX,
        float originY,
        float stepX,
        float stepY,
        int width,
        int height,
        Span<float> destination,
        int seed = 0)
    {
        ValidateGridParameters(originX, originY, stepX, stepY, width, height, destination.Length);
        if (width == 0 || height == 0)
            return;

        var simdWidth = Vector<float>.Count;
        var useSimd = Vector.IsHardwareAccelerated && width >= simdWidth;
        var laneOffsets = useSimd ? CreateLaneOffsets(stepX) : Vector<float>.Zero;
        var vStepChunk = useSimd ? new Vector<float>(stepX * simdWidth) : Vector<float>.Zero;
        var vSeed = useSimd ? new Vector<uint>((uint)seed) : Vector<uint>.Zero;

        for (var row = 0; row < height; row++)
        {
            var y = originY + row * stepY;
            var rowSpan = destination.Slice(row * width, width);
            var col = 0;

            if (useSimd)
            {
                var vy = new Vector<float>(y);
                var vx = new Vector<float>(originX) + laneOffsets;
                var limit = width - simdWidth;

                for (; col <= limit; col += simdWidth)
                {
                    SampleVector(vx, vy, vSeed).CopyTo(rowSpan.Slice(col, simdWidth));
                    vx += vStepChunk;
                }
            }

            for (; col < width; col++)
                rowSpan[col] = Sample(originX + col * stepX, y, seed);
        }
    }

    /// <summary>
    /// Evaluates normalized 2D FBM over a regular row-major grid into <paramref name="destination"/>
    /// without requiring caller coordinate buffers. Output values lie in [-1, 1].
    /// </summary>
    public static void FbmGrid(
        float originX,
        float originY,
        float stepX,
        float stepY,
        int width,
        int height,
        Span<float> destination,
        int seed = 0,
        int octaves = 4,
        float lacunarity = 2f,
        float gain = 0.5f)
    {
        ValidateGridParameters(originX, originY, stepX, stepY, width, height, destination.Length);
        ValidateFbmParameters(octaves, lacunarity, gain);
        if (width == 0 || height == 0)
            return;

        var simdWidth = Vector<float>.Count;
        var useSimd = Vector.IsHardwareAccelerated && width >= simdWidth;
        var laneOffsets = useSimd ? CreateLaneOffsets(stepX) : Vector<float>.Zero;
        var vStepChunk = useSimd ? new Vector<float>(stepX * simdWidth) : Vector<float>.Zero;
        var invMaxAmplitude = useSimd ? new Vector<float>(1f / ComputeMaxAmplitude(octaves, gain)) : Vector<float>.Zero;

        for (var row = 0; row < height; row++)
        {
            var y = originY + row * stepY;
            var rowSpan = destination.Slice(row * width, width);
            var col = 0;

            if (useSimd)
            {
                var vy = new Vector<float>(y);
                var vx = new Vector<float>(originX) + laneOffsets;
                var limit = width - simdWidth;

                for (; col <= limit; col += simdWidth)
                {
                    var vSum = Vector<float>.Zero;
                    var amplitude = 1f;
                    var frequency = 1f;

                    for (var o = 0; o < octaves; o++)
                    {
                        var vFreq = new Vector<float>(frequency);
                        var vAmp = new Vector<float>(amplitude);
                        var vSeed = new Vector<uint>(unchecked((uint)(seed + o * 1013)));
                        vSum += SampleVector(vx * vFreq, vy * vFreq, vSeed) * vAmp;
                        frequency *= lacunarity;
                        amplitude *= gain;
                    }

                    (vSum * invMaxAmplitude).CopyTo(rowSpan.Slice(col, simdWidth));
                    vx += vStepChunk;
                }
            }

            for (; col < width; col++)
                rowSpan[col] = Fbm(originX + col * stepX, y, seed, octaves, lacunarity, gain);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Fade(float t) => t * t * t * (t * (t * 6f - 15f) + 10f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> FadeVector(Vector<float> t)
    {
        var six = new Vector<float>(6f);
        var fifteen = new Vector<float>(15f);
        var ten = new Vector<float>(10f);
        return t * t * t * (t * (t * six - fifteen) + ten);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float GradientDot(uint hash, float dx, float dy)
    {
        var signX = (hash & 1u) != 0u ? -dx : dx;
        var signY = (hash & 2u) != 0u ? -dy : dy;
        var diag = (signX + signY) * InvSqrt2;

        var axisVal = (hash & 2u) != 0u ? dy : dx;
        var axis = (hash & 1u) != 0u ? -axisVal : axisVal;

        return (hash & 4u) != 0u ? axis : diag;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<uint> HashVector(Vector<uint> x, Vector<uint> y, Vector<uint> seed)
    {
        var h = (x * new Vector<uint>(PrimeX)) ^ (y * new Vector<uint>(PrimeY)) ^ (seed * new Vector<uint>(PrimeSeed));
        h ^= Vector.ShiftRightLogical(h, 15);
        h *= new Vector<uint>(MixMul1);
        h ^= Vector.ShiftRightLogical(h, 13);
        h *= new Vector<uint>(MixMul2);
        h ^= Vector.ShiftRightLogical(h, 16);
        return h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> GradientDotVector(Vector<uint> hash, Vector<float> dx, Vector<float> dy)
    {
        var bit0 = Vector.As<uint, float>(Vector.Equals(hash & Vector<uint>.One, Vector<uint>.One));
        var bit1Mask = new Vector<uint>(2u);
        var bit1 = Vector.As<uint, float>(Vector.Equals(hash & bit1Mask, bit1Mask));
        var bit2Mask = new Vector<uint>(4u);
        var bit2 = Vector.As<uint, float>(Vector.Equals(hash & bit2Mask, bit2Mask));

        var signX = Vector.ConditionalSelect(bit0, -dx, dx);
        var signY = Vector.ConditionalSelect(bit1, -dy, dy);
        var diag = (signX + signY) * new Vector<float>(InvSqrt2);

        var axisVal = Vector.ConditionalSelect(bit1, dy, dx);
        var axis = Vector.ConditionalSelect(bit0, -axisVal, axisVal);

        return Vector.ConditionalSelect(bit2, axis, diag);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> SampleVector(Vector<float> x, Vector<float> y, Vector<uint> seed)
    {
        var fx = Vector.Floor(x);
        var fy = Vector.Floor(y);

        var ix0 = Vector.ConvertToInt32(fx);
        var iy0 = Vector.ConvertToInt32(fy);
        var x0 = Vector.AsVectorUInt32(ix0);
        var y0 = Vector.AsVectorUInt32(iy0);
        var x1 = x0 + Vector<uint>.One;
        var y1 = y0 + Vector<uint>.One;

        var dx0 = x - fx;
        var dy0 = y - fy;
        var dx1 = dx0 - Vector<float>.One;
        var dy1 = dy0 - Vector<float>.One;

        var u = FadeVector(dx0);
        var v = FadeVector(dy0);

        var n00 = GradientDotVector(HashVector(x0, y0, seed), dx0, dy0);
        var n10 = GradientDotVector(HashVector(x1, y0, seed), dx1, dy0);
        var n01 = GradientDotVector(HashVector(x0, y1, seed), dx0, dy1);
        var n11 = GradientDotVector(HashVector(x1, y1, seed), dx1, dy1);

        var nx0 = n00 + u * (n10 - n00);
        var nx1 = n01 + u * (n11 - n01);
        return (nx0 + v * (nx1 - nx0)) * new Vector<float>(Sqrt2);
    }

    private static Vector<float> CreateLaneOffsets(float stepX)
    {
        Span<float> offsets = stackalloc float[Vector<float>.Count];
        for (var lane = 0; lane < offsets.Length; lane++)
            offsets[lane] = lane * stepX;
        return new Vector<float>(offsets);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ComputeMaxAmplitude(int octaves, float gain)
    {
        var amplitude = 1f;
        var maxAmplitude = 0f;
        for (var o = 0; o < octaves; o++)
        {
            maxAmplitude += amplitude;
            amplitude *= gain;
        }

        return maxAmplitude;
    }

    private static void ValidateFbmParameters(int octaves, float lacunarity, float gain)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(octaves, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(octaves, 16);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(lacunarity);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(gain);
    }

    private static void ValidateGridParameters(
        float originX,
        float originY,
        float stepX,
        float stepY,
        int width,
        int height,
        int destinationLength)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(originX);
        ArgumentOutOfRangeException.ThrowIfNotFinite(originY);
        ArgumentOutOfRangeException.ThrowIfNotFinite(stepX);
        ArgumentOutOfRangeException.ThrowIfNotFinite(stepY);
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);

        var required = (long)width * height;
        if (destinationLength < required)
            throw new ArgumentException("Destination span is smaller than width * height.", nameof(destinationLength));
    }
}
