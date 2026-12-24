using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.Intrinsics;

namespace Smoke.Assets;

public sealed partial class CookedTexture
{
    private static readonly int[] Bc7Weight4 = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

    private static void CompressBc7(ReadOnlySpan<byte> rgba, int width, int height, Span<byte> dst)
    {
        var blocksX = Math.Max(1, (width + 3) / 4);
        var blocksY = Math.Max(1, (height + 3) / 4);
        var blockOffset = 0;
        Span<Vector128<float>> pixels = stackalloc Vector128<float>[16];
        Span<byte> indices = stackalloc byte[16];

        for (var by = 0; by < blocksY; by++)
        {
            for (var bx = 0; bx < blocksX; bx++)
            {
                for (var py = 0; py < 4; py++)
                {
                    var sy = Math.Min(by * 4 + py, height - 1);
                    for (var px = 0; px < 4; px++)
                    {
                        var sx = Math.Min(bx * 4 + px, width - 1);
                        var srcIdx = (sy * width + sx) * 4;
                        pixels[py * 4 + px] = Vector128.Create(
                            (float)rgba[srcIdx],
                            (float)rgba[srcIdx + 1],
                            (float)rgba[srcIdx + 2],
                            (float)rgba[srcIdx + 3]);
                    }
                }

                CompressBc7Mode6Block(pixels, indices, dst.Slice(blockOffset, 16));
                blockOffset += 16;
            }
        }
    }

    private static void CompressBc7Mode6Block(ReadOnlySpan<Vector128<float>> pixels, Span<byte> indices, Span<byte> dst)
    {
        // SIMD bounding box across all 16 RGBA texels in the 4x4 block.
        var minV = pixels[0];
        var maxV = pixels[0];
        var sumV = pixels[0];
        for (var i = 1; i < 16; i++)
        {
            var p = pixels[i];
            minV = Vector128.Min(minV, p);
            maxV = Vector128.Max(maxV, p);
            sumV += p;
        }

        // Principal-direction refinement along the dominant RGBA covariance vector around the block mean.
        var meanV = sumV * (1f / 16f);
        var axis = maxV - minV;
        var diagLenSq = Vector128.Dot(axis, axis);
        if (diagLenSq > 1e-4f)
        {
            var refDir = axis;
            var covAccum = Vector128<float>.Zero;
            for (var i = 0; i < 16; i++)
            {
                var d = pixels[i] - meanV;
                var sign = Vector128.Dot(d, refDir) >= 0f ? 1f : -1f;
                covAccum += d * sign;
            }
            if (Vector128.Dot(covAccum, covAccum) > 1e-4f)
                axis = covAccum;
        }

        // Project all 16 texels onto axis to pick tight endpoints e0..e1.
        var axisLenSq = Vector128.Dot(axis, axis);
        Vector128<float> e0;
        Vector128<float> e1;
        if (axisLenSq <= 1e-4f)
        {
            e0 = minV;
            e1 = maxV;
        }
        else
        {
            var minT = float.PositiveInfinity;
            var maxT = float.NegativeInfinity;
            var minIdx = 0;
            var maxIdx = 0;
            for (var i = 0; i < 16; i++)
            {
                var t = Vector128.Dot(pixels[i] - meanV, axis);
                if (t < minT) { minT = t; minIdx = i; }
                if (t > maxT) { maxT = t; maxIdx = i; }
            }
            e0 = pixels[minIdx];
            e1 = pixels[maxIdx];

            // Two least-squares endpoint refinement steps along the current 4-bit projection weights.
            for (var iter = 0; iter < 2; iter++)
            {
                var spanVec = e1 - e0;
                var lenSq = Vector128.Dot(spanVec, spanVec);
                if (lenSq <= 1e-4f)
                    break;

                float a00 = 0f, a01 = 0f, a11 = 0f;
                var rhs0 = Vector128<float>.Zero;
                var rhs1 = Vector128<float>.Zero;
                for (var i = 0; i < 16; i++)
                {
                    var t = Math.Clamp(Vector128.Dot(pixels[i] - e0, spanVec) / lenSq, 0f, 1f);
                    var q = MathF.Round(t * 15f) * (1f / 15f);
                    var iq = 1f - q;
                    a00 += iq * iq;
                    a01 += iq * q;
                    a11 += q * q;
                    rhs0 += pixels[i] * iq;
                    rhs1 += pixels[i] * q;
                }
                var det = a00 * a11 - a01 * a01;
                if (MathF.Abs(det) <= 1e-4f)
                    break;
                var invDet = 1f / det;
                e0 = (rhs0 * a11 - rhs1 * a01) * invDet;
                e1 = (rhs1 * a00 - rhs0 * a01) * invDet;
            }
        }

        // Ensure anchor texel 0 has index in [0..7] (anchor MSB == 0).
        var span = e1 - e0;
        var spanLenSq = Vector128.Dot(span, span);
        if (spanLenSq > 1e-4f)
        {
            var t0 = Vector128.Dot(pixels[0] - e0, span) / spanLenSq;
            if (t0 > 0.5f)
                (e0, e1) = (e1, e0);
        }

        var zero = Vector128<float>.Zero;
        var maxByte = Vector128.Create(255f);
        e0 = Vector128.Clamp(e0, zero, maxByte);
        e1 = Vector128.Clamp(e1, zero, maxByte);

        var r0 = (byte)MathF.Round(e0[0]);
        var g0 = (byte)MathF.Round(e0[1]);
        var b0 = (byte)MathF.Round(e0[2]);
        var a0 = (byte)MathF.Round(e0[3]);

        var r1 = (byte)MathF.Round(e1[0]);
        var g1 = (byte)MathF.Round(e1[1]);
        var b1 = (byte)MathF.Round(e1[2]);
        var a1 = (byte)MathF.Round(e1[3]);

        // Mode 6 uses 7-bit endpoints + 1 p-bit per endpoint -> exact 8-bit endpoints when paired: (e7 << 1) | p.
        // Because all 4 channels of endpoint 0 share p0 (and endpoint 1 share p1), pick the p-bit maximizing majority LSB parity.
        var p0 = ((r0 & 1) + (g0 & 1) + (b0 & 1) + (a0 & 1)) >= 2 ? 1 : 0;
        var p1 = ((r1 & 1) + (g1 & 1) + (b1 & 1) + (a1 & 1)) >= 2 ? 1 : 0;

        byte qR0 = (byte)(r0 >> 1), qG0 = (byte)(g0 >> 1), qB0 = (byte)(b0 >> 1), qA0 = (byte)(a0 >> 1);
        byte qR1 = (byte)(r1 >> 1), qG1 = (byte)(g1 >> 1), qB1 = (byte)(b1 >> 1), qA1 = (byte)(a1 >> 1);

        var rec0 = Vector128.Create((float)((qR0 << 1) | p0), (float)((qG0 << 1) | p0), (float)((qB0 << 1) | p0), (float)((qA0 << 1) | p0));
        var rec1 = Vector128.Create((float)((qR1 << 1) | p1), (float)((qG1 << 1) | p1), (float)((qB1 << 1) | p1), (float)((qA1 << 1) | p1));

        // Build 16 interpolated palette colors and assign nearest index via SIMD distance check.
        Span<Vector128<float>> palette = stackalloc Vector128<float>[16];
        for (var k = 0; k < 16; k++)
        {
            var w = Bc7Weight4[k];
            var invW = 64 - w;
            palette[k] = Vector128.Create(
                (float)((invW * ((qR0 << 1) | p0) + w * ((qR1 << 1) | p1) + 32) >> 6),
                (float)((invW * ((qG0 << 1) | p0) + w * ((qG1 << 1) | p1) + 32) >> 6),
                (float)((invW * ((qB0 << 1) | p0) + w * ((qB1 << 1) | p1) + 32) >> 6),
                (float)((invW * ((qA0 << 1) | p0) + w * ((qA1 << 1) | p1) + 32) >> 6));
        }

        var deltaRec = rec1 - rec0;
        var deltaLenSq = Vector128.Dot(deltaRec, deltaRec);
        for (var i = 0; i < 16; i++)
        {
            var px = pixels[i];
            byte bestIdx = 0;
            if (deltaLenSq > 1e-4f)
            {
                var proj = Math.Clamp(Vector128.Dot(px - rec0, deltaRec) / deltaLenSq, 0f, 1f);
                var center = (int)MathF.Round(proj * 15f);
                var startK = Math.Max(0, center - 2);
                var endK = Math.Min(15, center + 2);
                var bestErr = float.PositiveInfinity;
                for (var k = startK; k <= endK; k++)
                {
                    var diff = px - palette[k];
                    var err = Vector128.Dot(diff, diff);
                    if (err < bestErr)
                    {
                        bestErr = err;
                        bestIdx = (byte)k;
                    }
                }
            }
            indices[i] = bestIdx;
        }

        // Guarantee anchor index[0] < 8 by swapping endpoints and flipping indices if needed.
        if (indices[0] >= 8)
        {
            (qR0, qR1) = (qR1, qR0);
            (qG0, qG1) = (qG1, qG0);
            (qB0, qB1) = (qB1, qB0);
            (qA0, qA1) = (qA1, qA0);
            (p0, p1) = (p1, p0);
            for (var i = 0; i < 16; i++)
                indices[i] = (byte)(15 - indices[i]);
        }

        // Pack 128-bit BC7 Mode 6 block (LSB-first).
        ulong lo = 0;
        ulong hi = 0;
        var bit = 0;

        WriteBits(ref lo, ref hi, ref bit, 0b1000000u, 7); // Mode 6
        WriteBits(ref lo, ref hi, ref bit, qR0, 7);
        WriteBits(ref lo, ref hi, ref bit, qR1, 7);
        WriteBits(ref lo, ref hi, ref bit, qG0, 7);
        WriteBits(ref lo, ref hi, ref bit, qG1, 7);
        WriteBits(ref lo, ref hi, ref bit, qB0, 7);
        WriteBits(ref lo, ref hi, ref bit, qB1, 7);
        WriteBits(ref lo, ref hi, ref bit, qA0, 7);
        WriteBits(ref lo, ref hi, ref bit, qA1, 7);
        WriteBits(ref lo, ref hi, ref bit, (uint)p0, 1);
        WriteBits(ref lo, ref hi, ref bit, (uint)p1, 1);
        WriteBits(ref lo, ref hi, ref bit, (uint)(indices[0] & 0x7), 3); // anchor texel 0: 3 bits
        for (var i = 1; i < 16; i++)
            WriteBits(ref lo, ref hi, ref bit, (uint)(indices[i] & 0xF), 4);

        BinaryPrimitives.WriteUInt64LittleEndian(dst, lo);
        BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(8), hi);
    }

    private static byte[] DecompressBc7(ReadOnlySpan<byte> bc7, int width, int height)
    {
        var rgba = new byte[width * height * 4];
        var blocksX = Math.Max(1, (width + 3) / 4);
        var blocksY = Math.Max(1, (height + 3) / 4);
        var blockOffset = 0;
        Span<byte> blockRgba = stackalloc byte[16 * 4];

        for (var by = 0; by < blocksY; by++)
        {
            for (var bx = 0; bx < blocksX; bx++)
            {
                DecompressBc7Block(bc7.Slice(blockOffset, 16), blockRgba);
                blockOffset += 16;
                for (var py = 0; py < 4; py++)
                {
                    var y = by * 4 + py;
                    if (y >= height) continue;
                    for (var px = 0; px < 4; px++)
                    {
                        var x = bx * 4 + px;
                        if (x >= width) continue;
                        var src = (py * 4 + px) * 4;
                        var dst = (y * width + x) * 4;
                        rgba[dst] = blockRgba[src];
                        rgba[dst + 1] = blockRgba[src + 1];
                        rgba[dst + 2] = blockRgba[src + 2];
                        rgba[dst + 3] = blockRgba[src + 3];
                    }
                }
            }
        }

        return rgba;
    }

    private static void DecompressBc7Block(ReadOnlySpan<byte> src, Span<byte> dstRgba)
    {
        var lo = BinaryPrimitives.ReadUInt64LittleEndian(src);
        var hi = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(8));
        var mode = BitOperations.TrailingZeroCount(lo);
        if (mode != 6)
            throw new NotSupportedException($"CPU BC7 decompression only implements Mode 6 blocks; encountered mode {mode}.");

        var bit = 7;
        var r0 = ReadBits(lo, hi, ref bit, 7);
        var r1 = ReadBits(lo, hi, ref bit, 7);
        var g0 = ReadBits(lo, hi, ref bit, 7);
        var g1 = ReadBits(lo, hi, ref bit, 7);
        var b0 = ReadBits(lo, hi, ref bit, 7);
        var b1 = ReadBits(lo, hi, ref bit, 7);
        var a0 = ReadBits(lo, hi, ref bit, 7);
        var a1 = ReadBits(lo, hi, ref bit, 7);
        var p0 = ReadBits(lo, hi, ref bit, 1);
        var p1 = ReadBits(lo, hi, ref bit, 1);

        var c0R = (int)((r0 << 1) | p0);
        var c0G = (int)((g0 << 1) | p0);
        var c0B = (int)((b0 << 1) | p0);
        var c0A = (int)((a0 << 1) | p0);
        var c1R = (int)((r1 << 1) | p1);
        var c1G = (int)((g1 << 1) | p1);
        var c1B = (int)((b1 << 1) | p1);
        var c1A = (int)((a1 << 1) | p1);

        for (var i = 0; i < 16; i++)
        {
            var idx = (int)ReadBits(lo, hi, ref bit, i == 0 ? 3 : 4);
            var w = Bc7Weight4[idx];
            var invW = 64 - w;
            var dst = i * 4;
            dstRgba[dst] = (byte)((invW * c0R + w * c1R + 32) >> 6);
            dstRgba[dst + 1] = (byte)((invW * c0G + w * c1G + 32) >> 6);
            dstRgba[dst + 2] = (byte)((invW * c0B + w * c1B + 32) >> 6);
            dstRgba[dst + 3] = (byte)((invW * c0A + w * c1A + 32) >> 6);
        }
    }

    private static void WriteBits(ref ulong lo, ref ulong hi, ref int bitOffset, uint value, int bitCount)
    {
        var masked = (ulong)value & ((1UL << bitCount) - 1UL);
        if (bitOffset < 64)
        {
            lo |= masked << bitOffset;
            var spill = bitOffset + bitCount - 64;
            if (spill > 0)
                hi |= masked >> (bitCount - spill);
        }
        else
        {
            hi |= masked << (bitOffset - 64);
        }
        bitOffset += bitCount;
    }

    private static uint ReadBits(ulong lo, ulong hi, ref int bitOffset, int bitCount)
    {
        ulong result;
        if (bitOffset < 64)
        {
            result = lo >> bitOffset;
            var spill = bitOffset + bitCount - 64;
            if (spill > 0)
                result |= hi << (bitCount - spill);
        }
        else
        {
            result = hi >> (bitOffset - 64);
        }
        bitOffset += bitCount;
        return (uint)(result & ((1UL << bitCount) - 1UL));
    }
}
