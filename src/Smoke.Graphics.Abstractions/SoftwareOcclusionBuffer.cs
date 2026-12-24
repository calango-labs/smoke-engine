using Smoke.Extensions;
using Smoke.Mathematics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Oriented bounding volume representing a solid world-space occluder for CPU visibility culling.
/// </summary>
public readonly record struct OccluderBox(Vector3 Center, Vector3 HalfExtents, Quaternion Rotation)
{
    public OccluderBox(Vector3 center, Vector3 halfExtents)
        : this(center, halfExtents, Quaternion.Identity)
    {
    }

    public static OccluderBox CreateValidated(Vector3 center, Vector3 halfExtents, Quaternion rotation)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(center);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(halfExtents);
        ArgumentOutOfRangeException.ThrowIfNotFinite(rotation);
        var lenSq = rotation.LengthSquared();
        var normalized = lenSq > 1e-8f ? Quaternion.Normalize(rotation) : Quaternion.Identity;
        return new OccluderBox(center, halfExtents, normalized);
    }
}

/// <summary>
/// Low-resolution CPU hierarchical depth buffer (rasterized occluder boxes + conservative max-Z mip chain)
/// for rejecting completely occluded scene instances with zero per-frame heap allocations.
/// </summary>
public sealed class SoftwareOcclusionBuffer
{
    public const int DefaultWidth = 128;
    public const int DefaultHeight = 72;

    private const float DepthBias = 1e-4f;
    private const float NearClipWEpsilon = 1e-5f;

    // Outward CCW box corner indices in [-1, 1]^3.
    private static readonly byte[] BoxTriangleIndices =
    [
        0, 3, 2, 0, 2, 1, // -Z
        4, 5, 6, 4, 6, 7, // +Z
        0, 4, 7, 0, 7, 3, // -X
        1, 2, 6, 1, 6, 5, // +X
        0, 1, 5, 0, 5, 4, // -Y
        3, 7, 6, 3, 6, 2  // +Y
    ];

    private readonly int[] _mipWidths;
    private readonly int[] _mipHeights;
    private readonly int[] _mipOffsets;
    private readonly int _mipCount;
    private readonly float[] _depthPyramid;

    public int Width { get; }
    public int Height { get; }
    public int MipCount => _mipCount;

    public SoftwareOcclusionBuffer(int width = DefaultWidth, int height = DefaultHeight)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);

        Width = width;
        Height = height;

        // Compute number of mip levels needed to reach 1x1.
        var levels = 1;
        var w = width;
        var h = height;
        while (w > 1 || h > 1)
        {
            w = (w + 1) >> 1;
            h = (h + 1) >> 1;
            levels++;
        }

        _mipCount = levels;
        _mipWidths = new int[levels];
        _mipHeights = new int[levels];
        _mipOffsets = new int[levels];

        w = width;
        h = height;
        var totalFloats = 0;
        for (var level = 0; level < levels; level++)
        {
            _mipWidths[level] = w;
            _mipHeights[level] = h;
            _mipOffsets[level] = totalFloats;
            totalFloats += w * h;
            w = (w + 1) >> 1;
            h = (h + 1) >> 1;
        }

        _depthPyramid = new float[totalFloats];
        Clear();
    }

    public ReadOnlySpan<float> BaseDepth => _depthPyramid.AsSpan(0, Width * Height);

    public ReadOnlySpan<float> GetMipDepth(int level)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(level);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(level, _mipCount);
        var count = _mipWidths[level] * _mipHeights[level];
        return _depthPyramid.AsSpan(_mipOffsets[level], count);
    }

    /// <summary>Resets mip 0 to far plane depth (1.0).</summary>
    public void Clear()
    {
        _depthPyramid.AsSpan(0, Width * Height).Fill(1f);
    }

    /// <summary>
    /// Rasterizes a solid oriented occluder box into mip 0 using conservative pixel-center coverage.
    /// Zero heap allocations.
    /// </summary>
    public void RasterizeBox(in OccluderBox box, in Matrix4x4 worldToClip)
    {
        if (box.HalfExtents.X <= 0f || box.HalfExtents.Y <= 0f || box.HalfExtents.Z <= 0f)
            return;

        var det = worldToClip.GetDeterminant();
        if (MathF.Abs(det) <= 1e-20f)
            return;
        // Vulkan Y-flipped clip projection has positive 4x4 det and negative 2D screen cross product for front faces;
        // standard unflipped Y-up perspective has negative det and positive 2D cross product for front faces.
        var frontAreaSign = det > 0f ? -1f : 1f;

        var rotation = Matrix4x4.CreateFromQuaternion(box.Rotation);
        var axisX = new Vector3(rotation.M11, rotation.M12, rotation.M13) * box.HalfExtents.X;
        var axisY = new Vector3(rotation.M21, rotation.M22, rotation.M23) * box.HalfExtents.Y;
        var axisZ = new Vector3(rotation.M31, rotation.M32, rotation.M33) * box.HalfExtents.Z;

        Span<Vector4> clipCorners = stackalloc Vector4[8];
        // Compute corners in exact BoxTriangleIndices order:
        // 0:(-,-,-), 1:(+,-,-), 2:(+,+,-), 3:(-,+,-), 4:(-,-,+), 5:(+,-,+), 6:(+,+,+), 7:(-,+,+)
        clipCorners[0] = Vector4.Transform(box.Center - axisX - axisY - axisZ, worldToClip);
        clipCorners[1] = Vector4.Transform(box.Center + axisX - axisY - axisZ, worldToClip);
        clipCorners[2] = Vector4.Transform(box.Center + axisX + axisY - axisZ, worldToClip);
        clipCorners[3] = Vector4.Transform(box.Center - axisX + axisY - axisZ, worldToClip);
        clipCorners[4] = Vector4.Transform(box.Center - axisX - axisY + axisZ, worldToClip);
        clipCorners[5] = Vector4.Transform(box.Center + axisX - axisY + axisZ, worldToClip);
        clipCorners[6] = Vector4.Transform(box.Center + axisX + axisY + axisZ, worldToClip);
        clipCorners[7] = Vector4.Transform(box.Center - axisX + axisY + axisZ, worldToClip);

        var anyInFrontOfCamera = false;
        for (var i = 0; i < 8; i++)
        {
            if (clipCorners[i].W > NearClipWEpsilon && clipCorners[i].Z >= 0f)
            {
                anyInFrontOfCamera = true;
                break;
            }
        }

        if (!anyInFrontOfCamera)
            return;

        Span<Vector4> polyIn = stackalloc Vector4[4];
        Span<Vector4> polyOut = stackalloc Vector4[4];
        var depth = _depthPyramid.AsSpan(0, Width * Height);
        var indices = BoxTriangleIndices;

        for (var t = 0; t < indices.Length; t += 3)
        {
            polyIn[0] = clipCorners[indices[t]];
            polyIn[1] = clipCorners[indices[t + 1]];
            polyIn[2] = clipCorners[indices[t + 2]];

            var clippedCount = ClipTriangleNearPlane(polyIn[..3], polyOut);
            if (clippedCount < 3)
                continue;

            var s0 = ToScreen(polyOut[0]);
            for (var fan = 1; fan + 1 < clippedCount; fan++)
            {
                var s1 = ToScreen(polyOut[fan]);
                var s2 = ToScreen(polyOut[fan + 1]);
                RasterizeScreenTriangle(s0, s1, s2, frontAreaSign, depth);
            }
        }
    }

    /// <summary>Downsamples mip 0 into the conservative max-Z mip chain.</summary>
    public void BuildHierarchy()
    {
        for (var level = 1; level < _mipCount; level++)
        {
            var prevW = _mipWidths[level - 1];
            var prevH = _mipHeights[level - 1];
            var prevOffset = _mipOffsets[level - 1];
            var curW = _mipWidths[level];
            var curH = _mipHeights[level];
            var curOffset = _mipOffsets[level];

            for (var y = 0; y < curH; y++)
            {
                var py0 = y << 1;
                var py1 = Math.Min(py0 + 1, prevH - 1);
                var prevRow0 = prevOffset + py0 * prevW;
                var prevRow1 = prevOffset + py1 * prevW;
                var curRow = curOffset + y * curW;

                for (var x = 0; x < curW; x++)
                {
                    var px0 = x << 1;
                    var px1 = Math.Min(px0 + 1, prevW - 1);
                    var z00 = _depthPyramid[prevRow0 + px0];
                    var z10 = _depthPyramid[prevRow0 + px1];
                    var z01 = _depthPyramid[prevRow1 + px0];
                    var z11 = _depthPyramid[prevRow1 + px1];
                    _depthPyramid[curRow + x] = MathF.Max(MathF.Max(z00, z10), MathF.Max(z01, z11));
                }
            }
        }
    }

    /// <summary>
    /// Conservative visibility test for an axis-aligned world-space bounding box.
    /// Returns false only when the projected screen footprint is strictly covered by closer occluder depth.
    /// </summary>
    public bool IsBoxVisible(Vector3 min, Vector3 max, in Matrix4x4 worldToClip)
    {
        var minNdcX = float.PositiveInfinity;
        var minNdcY = float.PositiveInfinity;
        var maxNdcX = float.NegativeInfinity;
        var maxNdcY = float.NegativeInfinity;
        var minNdcZ = float.PositiveInfinity;

        for (var i = 0; i < 8; i++)
        {
            var worldPoint = new Vector3(
                (i & 1) != 0 ? max.X : min.X,
                (i & 2) != 0 ? max.Y : min.Y,
                (i & 4) != 0 ? max.Z : min.Z);
            var clip = Vector4.Transform(worldPoint, worldToClip);
            // Conservatively keep any box touching or crossing the camera/near plane.
            if (clip.W <= NearClipWEpsilon || clip.Z <= 0f)
                return true;

            var invW = 1f / clip.W;
            var ndcX = clip.X * invW;
            var ndcY = clip.Y * invW;
            var ndcZ = clip.Z * invW;

            if (ndcX < minNdcX) minNdcX = ndcX;
            if (ndcX > maxNdcX) maxNdcX = ndcX;
            if (ndcY < minNdcY) minNdcY = ndcY;
            if (ndcY > maxNdcY) maxNdcY = ndcY;
            if (ndcZ < minNdcZ) minNdcZ = ndcZ;
        }

        // Completely outside clip screen bounds (defensive; frustum culling runs first).
        if (maxNdcX < -1f || minNdcX > 1f || maxNdcY < -1f || minNdcY > 1f || minNdcZ > 1f)
            return false;

        minNdcX = Math.Clamp(minNdcX, -1f, 1f);
        maxNdcX = Math.Clamp(maxNdcX, -1f, 1f);
        minNdcY = Math.Clamp(minNdcY, -1f, 1f);
        maxNdcY = Math.Clamp(maxNdcY, -1f, 1f);
        minNdcZ = Math.Clamp(minNdcZ, 0f, 1f);

        // Convert to mip-0 texel coordinates and expand by 0.5 coarse texel so edge-peeking boxes
        // always sample the uncovered background texel (1.0) adjacent to any occluder silhouette.
        var px0F = (minNdcX * 0.5f + 0.5f) * Width - 0.5f;
        var px1F = (maxNdcX * 0.5f + 0.5f) * Width + 0.5f;
        var py0F = (minNdcY * 0.5f + 0.5f) * Height - 0.5f;
        var py1F = (maxNdcY * 0.5f + 0.5f) * Height + 0.5f;

        var x0 = Math.Clamp((int)MathF.Floor(px0F), 0, Width - 1);
        var x1 = Math.Clamp((int)MathF.Floor(px1F), 0, Width - 1);
        var y0 = Math.Clamp((int)MathF.Floor(py0F), 0, Height - 1);
        var y1 = Math.Clamp((int)MathF.Floor(py1F), 0, Height - 1);

        var level = 0;
        while (level + 1 < _mipCount &&
               ((x1 >> level) - (x0 >> level) >= 2 || (y1 >> level) - (y0 >> level) >= 2))
        {
            level++;
        }

        var mipW = _mipWidths[level];
        var mipH = _mipHeights[level];
        var mipOffset = _mipOffsets[level];
        var mx0 = Math.Clamp(x0 >> level, 0, mipW - 1);
        var mx1 = Math.Clamp(x1 >> level, 0, mipW - 1);
        var my0 = Math.Clamp(y0 >> level, 0, mipH - 1);
        var my1 = Math.Clamp(y1 >> level, 0, mipH - 1);

        for (var y = my0; y <= my1; y++)
        {
            var row = mipOffset + y * mipW;
            for (var x = mx0; x <= mx1; x++)
            {
                if (minNdcZ < _depthPyramid[row + x])
                    return true;
            }
        }

        return false;
    }

    /// <summary>Conservative visibility test for an oriented transformed box.</summary>
    public bool IsBoxVisible(in ViewFrustum.TransformedBox box, in Matrix4x4 worldToClip)
    {
        box.GetAxisAlignedBounds(out var center, out var extent);
        return IsBoxVisible(center - extent, center + extent, in worldToClip);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector3 ToScreen(Vector4 clip)
    {
        var invW = 1f / MathF.Max(clip.W, NearClipWEpsilon);
        return new Vector3(
            (clip.X * invW * 0.5f + 0.5f) * Width,
            (clip.Y * invW * 0.5f + 0.5f) * Height,
            Math.Clamp(clip.Z * invW, 0f, 1f));
    }

    private static int ClipTriangleNearPlane(ReadOnlySpan<Vector4> input, Span<Vector4> output)
    {
        // Clip against near plane z >= 0 (equiv. clip.Z >= 0 in [0, w] projection).
        var outCount = 0;
        var prev = input[^1];
        var prevInside = prev.Z >= 0f && prev.W > NearClipWEpsilon;

        for (var i = 0; i < input.Length; i++)
        {
            var cur = input[i];
            var curInside = cur.Z >= 0f && cur.W > NearClipWEpsilon;

            if (curInside != prevInside)
            {
                var denom = prev.Z - cur.Z;
                var t = MathF.Abs(denom) > 1e-8f ? prev.Z / denom : 0f;
                t = Math.Clamp(t, 0f, 1f);
                var clipped = prev + (cur - prev) * t;
                if (clipped.W <= NearClipWEpsilon)
                    clipped.W = NearClipWEpsilon;
                if (outCount < output.Length)
                    output[outCount++] = clipped;
            }

            if (curInside && outCount < output.Length)
                output[outCount++] = cur;

            prev = cur;
            prevInside = curInside;
        }

        return outCount;
    }

    private void RasterizeScreenTriangle(Vector3 p0, Vector3 p1, Vector3 p2, float frontAreaSign, Span<float> depth)
    {
        var area = (p1.X - p0.X) * (p2.Y - p0.Y) - (p1.Y - p0.Y) * (p2.X - p0.X);
        if (area * frontAreaSign <= 1e-5f)
            return;

        var invArea = 1f / area;

        var minX = Math.Clamp((int)MathF.Floor(MathF.Min(p0.X, MathF.Min(p1.X, p2.X))), 0, Width - 1);
        var maxX = Math.Clamp((int)MathF.Ceiling(MathF.Max(p0.X, MathF.Max(p1.X, p2.X))), 0, Width - 1);
        var minY = Math.Clamp((int)MathF.Floor(MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y))), 0, Height - 1);
        var maxY = Math.Clamp((int)MathF.Ceiling(MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y))), 0, Height - 1);

        if (minX > maxX || minY > maxY)
            return;

        // If the 2D signed area was negative (Vulkan orientation), negate edge equations so inside tests are >= 0.
        var edgeSign = area >= 0f ? 1f : -1f;
        var absInvArea = MathF.Abs(invArea);

        for (var py = minY; py <= maxY; py++)
        {
            var cy = py + 0.5f;
            var row = py * Width;
            for (var px = minX; px <= maxX; px++)
            {
                var cx = px + 0.5f;

                var e0 = ((p2.X - p1.X) * (cy - p1.Y) - (p2.Y - p1.Y) * (cx - p1.X)) * edgeSign;
                if (e0 < 0f) continue;
                var e1 = ((p0.X - p2.X) * (cy - p2.Y) - (p0.Y - p2.Y) * (cx - p2.X)) * edgeSign;
                if (e1 < 0f) continue;
                var e2 = ((p1.X - p0.X) * (cy - p0.Y) - (p1.Y - p0.Y) * (cx - p0.X)) * edgeSign;
                if (e2 < 0f) continue;

                var w0 = e0 * absInvArea;
                var w1 = e1 * absInvArea;
                var w2 = e2 * absInvArea;
                var z = w0 * p0.Z + w1 * p1.Z + w2 * p2.Z + DepthBias;
                if (z < depth[row + px])
                    depth[row + px] = z;
            }
        }
    }
}
