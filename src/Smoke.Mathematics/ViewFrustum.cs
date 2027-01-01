using System.Numerics;

namespace Smoke.Mathematics;

/// <summary>A conservative visibility test for a row-vector clip transform with depth in [0, w].</summary>
public readonly record struct ViewFrustum
{
    private readonly Vector4 _left;
    private readonly Vector4 _right;
    private readonly Vector4 _bottom;
    private readonly Vector4 _top;
    private readonly Vector4 _near;
    private readonly Vector4 _far;

    public ViewFrustum(Matrix4x4 worldToClip)
    {
        var x = new Vector4(worldToClip.M11, worldToClip.M21, worldToClip.M31, worldToClip.M41);
        var y = new Vector4(worldToClip.M12, worldToClip.M22, worldToClip.M32, worldToClip.M42);
        var z = new Vector4(worldToClip.M13, worldToClip.M23, worldToClip.M33, worldToClip.M43);
        var w = new Vector4(worldToClip.M14, worldToClip.M24, worldToClip.M34, worldToClip.M44);
        _left = w + x;
        _right = w - x;
        _bottom = w + y;
        _top = w - y;
        _near = z;
        _far = w - z;
    }

    /// <summary>Returns false only when a clipping plane excludes the entire transformed box.</summary>
    public bool Intersects(in BoundingBox3 bounds, in Transform3 transform) =>
        Intersects(new TransformedBox(in bounds, in transform));

    /// <summary>Tests a box prepared in world space for reuse across clipping volumes.</summary>
    public bool Intersects(in TransformedBox box) =>
        !IsOutside(_left, in box) && !IsOutside(_right, in box) &&
        !IsOutside(_bottom, in box) && !IsOutside(_top, in box) &&
        !IsOutside(_near, in box) && !IsOutside(_far, in box);

    /// <summary>Returns false only when a clipping plane excludes the entire bounding sphere.</summary>
    public bool Intersects(Vector3 sphereCenter, float radius)
    {
        var r = MathF.Max(0f, radius);
        return !IsSphereOutside(_left, sphereCenter, r) &&
               !IsSphereOutside(_right, sphereCenter, r) &&
               !IsSphereOutside(_bottom, sphereCenter, r) &&
               !IsSphereOutside(_top, sphereCenter, r) &&
               !IsSphereOutside(_near, sphereCenter, r) &&
               !IsSphereOutside(_far, sphereCenter, r);
    }

    /// <summary>
    /// Evaluates frustum intersection for a Structure-of-Arrays batch of bounding spheres using portable
    /// <see cref="Vector{T}"/> SIMD lanes. Writes <c>1</c> (visible) or <c>0</c> (culled) to <paramref name="visible"/>
    /// and returns the number of visible items. Zero heap allocations.
    /// </summary>
    public int IntersectsSpheres(
        ReadOnlySpan<float> centerX,
        ReadOnlySpan<float> centerY,
        ReadOnlySpan<float> centerZ,
        ReadOnlySpan<float> radius,
        Span<byte> visible)
    {
        var count = centerX.Length;
        if (centerY.Length != count || centerZ.Length != count || radius.Length != count || visible.Length < count)
            throw new ArgumentException("All sphere SoA spans must have matching lengths and visible must be at least as long.");

        if (count == 0)
            return 0;

        // Normalize planes so plane.W and dot(N, C) are directly comparable to sphere radius.
        var p0 = NormalizePlane(_left);
        var p1 = NormalizePlane(_right);
        var p2 = NormalizePlane(_bottom);
        var p3 = NormalizePlane(_top);
        var p4 = NormalizePlane(_near);
        var p5 = NormalizePlane(_far);

        var visibleCount = 0;
        var simdWidth = Vector<float>.Count;
        var i = 0;

        if (Vector.IsHardwareAccelerated && count >= simdWidth)
        {
            var zero = Vector<float>.Zero;
            var tolScale = new Vector<float>(1e-5f);
            var one = Vector<float>.One;

            var p0x = new Vector<float>(p0.X); var p0y = new Vector<float>(p0.Y); var p0z = new Vector<float>(p0.Z); var p0w = new Vector<float>(p0.W);
            var p1x = new Vector<float>(p1.X); var p1y = new Vector<float>(p1.Y); var p1z = new Vector<float>(p1.Z); var p1w = new Vector<float>(p1.W);
            var p2x = new Vector<float>(p2.X); var p2y = new Vector<float>(p2.Y); var p2z = new Vector<float>(p2.Z); var p2w = new Vector<float>(p2.W);
            var p3x = new Vector<float>(p3.X); var p3y = new Vector<float>(p3.Y); var p3z = new Vector<float>(p3.Z); var p3w = new Vector<float>(p3.W);
            var p4x = new Vector<float>(p4.X); var p4y = new Vector<float>(p4.Y); var p4z = new Vector<float>(p4.Z); var p4w = new Vector<float>(p4.W);
            var p5x = new Vector<float>(p5.X); var p5y = new Vector<float>(p5.Y); var p5z = new Vector<float>(p5.Z); var p5w = new Vector<float>(p5.W);

            var limit = count - simdWidth;
            for (; i <= limit; i += simdWidth)
            {
                var cx = new Vector<float>(centerX.Slice(i, simdWidth));
                var cy = new Vector<float>(centerY.Slice(i, simdWidth));
                var cz = new Vector<float>(centerZ.Slice(i, simdWidth));
                var r = Vector.Max(zero, new Vector<float>(radius.Slice(i, simdWidth)));
                var tol = tolScale * (one + r);

                var m0 = Vector.GreaterThanOrEqual(cx * p0x + cy * p0y + cz * p0z + p0w + r, -tol);
                var m1 = Vector.GreaterThanOrEqual(cx * p1x + cy * p1y + cz * p1z + p1w + r, -tol);
                var m2 = Vector.GreaterThanOrEqual(cx * p2x + cy * p2y + cz * p2z + p2w + r, -tol);
                var m3 = Vector.GreaterThanOrEqual(cx * p3x + cy * p3y + cz * p3z + p3w + r, -tol);
                var m4 = Vector.GreaterThanOrEqual(cx * p4x + cy * p4y + cz * p4z + p4w + r, -tol);
                var m5 = Vector.GreaterThanOrEqual(cx * p5x + cy * p5y + cz * p5z + p5w + r, -tol);

                var inside = Vector.BitwiseAnd(
                    Vector.BitwiseAnd(Vector.BitwiseAnd(m0, m1), Vector.BitwiseAnd(m2, m3)),
                    Vector.BitwiseAnd(m4, m5));

                for (var lane = 0; lane < simdWidth; lane++)
                {
                    var isVis = inside[lane] != 0 ? (byte)1 : (byte)0;
                    visible[i + lane] = isVis;
                    visibleCount += isVis;
                }
            }
        }

        for (; i < count; i++)
        {
            var r = MathF.Max(0f, radius[i]);
            var c = new Vector3(centerX[i], centerY[i], centerZ[i]);
            var isVis = !IsNormalizedSphereOutside(p0, c, r) &&
                        !IsNormalizedSphereOutside(p1, c, r) &&
                        !IsNormalizedSphereOutside(p2, c, r) &&
                        !IsNormalizedSphereOutside(p3, c, r) &&
                        !IsNormalizedSphereOutside(p4, c, r) &&
                        !IsNormalizedSphereOutside(p5, c, r)
                ? (byte)1
                : (byte)0;
            visible[i] = isVis;
            visibleCount += isVis;
        }

        return visibleCount;
    }

    /// <summary>
    /// Evaluates frustum intersection for a Structure-of-Arrays batch of world-space axis-aligned bounding boxes
    /// (center + half-extents) using portable <see cref="Vector{T}"/> SIMD lanes. Writes <c>1</c> (visible) or
    /// <c>0</c> (culled) to <paramref name="visible"/> and returns the number of visible boxes. Zero heap allocations.
    /// </summary>
    public int IntersectsAxisAlignedBoxes(
        ReadOnlySpan<float> centerX,
        ReadOnlySpan<float> centerY,
        ReadOnlySpan<float> centerZ,
        ReadOnlySpan<float> extentX,
        ReadOnlySpan<float> extentY,
        ReadOnlySpan<float> extentZ,
        Span<byte> visible)
    {
        var count = centerX.Length;
        if (centerY.Length != count || centerZ.Length != count ||
            extentX.Length != count || extentY.Length != count || extentZ.Length != count ||
            visible.Length < count)
        {
            throw new ArgumentException("All AABB SoA spans must have matching lengths and visible must be at least as long.");
        }

        if (count == 0)
            return 0;

        var visibleCount = 0;
        var simdWidth = Vector<float>.Count;
        var i = 0;

        if (Vector.IsHardwareAccelerated && count >= simdWidth)
        {
            var tolScale = new Vector<float>(1e-5f);
            var one = Vector<float>.One;

            var limit = count - simdWidth;
            for (; i <= limit; i += simdWidth)
            {
                var cx = new Vector<float>(centerX.Slice(i, simdWidth));
                var cy = new Vector<float>(centerY.Slice(i, simdWidth));
                var cz = new Vector<float>(centerZ.Slice(i, simdWidth));
                var ex = Vector.Abs(new Vector<float>(extentX.Slice(i, simdWidth)));
                var ey = Vector.Abs(new Vector<float>(extentY.Slice(i, simdWidth)));
                var ez = Vector.Abs(new Vector<float>(extentZ.Slice(i, simdWidth)));
                var acx = Vector.Abs(cx);
                var acy = Vector.Abs(cy);
                var acz = Vector.Abs(cz);

                var m0 = IsAabbInsidePlaneSimd(_left, cx, cy, cz, acx, acy, acz, ex, ey, ez, one, tolScale);
                var m1 = IsAabbInsidePlaneSimd(_right, cx, cy, cz, acx, acy, acz, ex, ey, ez, one, tolScale);
                var m2 = IsAabbInsidePlaneSimd(_bottom, cx, cy, cz, acx, acy, acz, ex, ey, ez, one, tolScale);
                var m3 = IsAabbInsidePlaneSimd(_top, cx, cy, cz, acx, acy, acz, ex, ey, ez, one, tolScale);
                var m4 = IsAabbInsidePlaneSimd(_near, cx, cy, cz, acx, acy, acz, ex, ey, ez, one, tolScale);
                var m5 = IsAabbInsidePlaneSimd(_far, cx, cy, cz, acx, acy, acz, ex, ey, ez, one, tolScale);

                var inside = Vector.BitwiseAnd(
                    Vector.BitwiseAnd(Vector.BitwiseAnd(m0, m1), Vector.BitwiseAnd(m2, m3)),
                    Vector.BitwiseAnd(m4, m5));

                for (var lane = 0; lane < simdWidth; lane++)
                {
                    var isVis = inside[lane] != 0 ? (byte)1 : (byte)0;
                    visible[i + lane] = isVis;
                    visibleCount += isVis;
                }
            }
        }

        for (; i < count; i++)
        {
            var center = new Vector3(centerX[i], centerY[i], centerZ[i]);
            var extent = new Vector3(MathF.Abs(extentX[i]), MathF.Abs(extentY[i]), MathF.Abs(extentZ[i]));
            var isVis = !IsAabbOutside(_left, center, extent) &&
                        !IsAabbOutside(_right, center, extent) &&
                        !IsAabbOutside(_bottom, center, extent) &&
                        !IsAabbOutside(_top, center, extent) &&
                        !IsAabbOutside(_near, center, extent) &&
                        !IsAabbOutside(_far, center, extent)
                ? (byte)1
                : (byte)0;
            visible[i] = isVis;
            visibleCount += isVis;
        }

        return visibleCount;
    }

    private static Vector<int> IsAabbInsidePlaneSimd(
        Vector4 plane,
        Vector<float> cx, Vector<float> cy, Vector<float> cz,
        Vector<float> acx, Vector<float> acy, Vector<float> acz,
        Vector<float> ex, Vector<float> ey, Vector<float> ez,
        Vector<float> one, Vector<float> tolScale)
    {
        var nx = new Vector<float>(plane.X);
        var ny = new Vector<float>(plane.Y);
        var nz = new Vector<float>(plane.Z);
        var pw = new Vector<float>(plane.W);
        var anx = new Vector<float>(MathF.Abs(plane.X));
        var any = new Vector<float>(MathF.Abs(plane.Y));
        var anz = new Vector<float>(MathF.Abs(plane.Z));
        var apw = new Vector<float>(MathF.Abs(plane.W));

        var radius = anx * ex + any * ey + anz * ez;
        var distance = nx * cx + ny * cy + nz * cz + pw;
        var tolerance = tolScale * (one + anx * acx + any * acy + anz * acz + apw + radius);
        return Vector.GreaterThanOrEqual(distance + radius, -tolerance);
    }

    private static bool IsAabbOutside(Vector4 plane, Vector3 center, Vector3 extent)
    {
        var normal = new Vector3(plane.X, plane.Y, plane.Z);
        var absNormal = Vector3.Abs(normal);
        var radius = Vector3.Dot(absNormal, extent);
        var distance = Vector3.Dot(normal, center) + plane.W;
        var tolerance = 1e-5f * (1f + Vector3.Dot(absNormal, Vector3.Abs(center)) + MathF.Abs(plane.W) + radius);
        return distance + radius < -tolerance;
    }

    private static Vector4 NormalizePlane(Vector4 plane)
    {
        var lenSq = plane.X * plane.X + plane.Y * plane.Y + plane.Z * plane.Z;
        if (lenSq <= 1e-12f)
            return plane;
        return plane / MathF.Sqrt(lenSq);
    }

    private static bool IsSphereOutside(Vector4 plane, Vector3 center, float radius) =>
        IsNormalizedSphereOutside(NormalizePlane(plane), center, radius);

    private static bool IsNormalizedSphereOutside(Vector4 plane, Vector3 center, float radius)
    {
        var distance = plane.X * center.X + plane.Y * center.Y + plane.Z * center.Z + plane.W;
        var tolerance = 1e-5f * (1f + radius);
        return distance + radius < -tolerance;
    }

    /// <summary>A box center and three scaled axes in world space.</summary>
    public readonly struct TransformedBox
    {
        internal readonly Vector3 Center;
        internal readonly Vector3 X;
        internal readonly Vector3 Y;
        internal readonly Vector3 Z;

        public TransformedBox(in BoundingBox3 bounds, in Transform3 transform)
        {
            var center = bounds.Min * 0.5f + bounds.Max * 0.5f;
            var extent = (bounds.Max * 0.5f - bounds.Min * 0.5f) * Vector3.Abs(transform.Scale);
            Center = Vector3.Transform(center * transform.Scale, transform.Orientation) + transform.Position;
            var rotation = Matrix4x4.CreateFromQuaternion(transform.Orientation);
            X = new Vector3(rotation.M11, rotation.M12, rotation.M13) * extent.X;
            Y = new Vector3(rotation.M21, rotation.M22, rotation.M23) * extent.Y;
            Z = new Vector3(rotation.M31, rotation.M32, rotation.M33) * extent.Z;
        }

        /// <summary>Computes the tight world-space axis-aligned bounding box (center and half-extents) enclosing this oriented box.</summary>
        public void GetAxisAlignedBounds(out Vector3 center, out Vector3 extent)
        {
            center = Center;
            extent = Vector3.Abs(X) + Vector3.Abs(Y) + Vector3.Abs(Z);
        }
    }

    private static bool IsOutside(Vector4 plane, in TransformedBox box)
    {
        var normal = new Vector3(plane.X, plane.Y, plane.Z);
        var radius = MathF.Abs(Vector3.Dot(normal, box.X)) + MathF.Abs(Vector3.Dot(normal, box.Y)) + MathF.Abs(Vector3.Dot(normal, box.Z));
        var distance = Vector3.Dot(normal, box.Center) + plane.W;
        // Preserve boundary contact despite rounding between CPU bounds and vertex shader math.
        var tolerance = 1e-5f * (1f + Vector3.Dot(Vector3.Abs(normal), Vector3.Abs(box.Center)) + MathF.Abs(plane.W) + radius);
        return distance + radius < -tolerance;
    }
}
