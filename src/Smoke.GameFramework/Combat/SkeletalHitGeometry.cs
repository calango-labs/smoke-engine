using Smoke.Mathematics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Combat;

/// <summary>
/// Internal analytical intersection primitives for <see cref="SkeletalHitQuery"/>.
/// Uses double-precision intermediates on numerically sensitive discriminants and slabs
/// to avoid catastrophic cancellation at long combat ranges or far world coordinates.
/// </summary>
internal static class SkeletalHitGeometry
{
    private static readonly Quaternion EdgeAxisXRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI * 0.5f);
    private static readonly Quaternion EdgeAxisZRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI * 0.5f);

    public static bool RayIntersectsAabbBroadphase(Vector3 origin, Vector3 dir, BoundingBox3 bounds, float maxDist)
    {
        var tMin = 0.0;
        var tMax = (double)maxDist;
        if (!SlabRange(origin.X, dir.X, bounds.Min.X, bounds.Max.X, ref tMin, ref tMax)) return false;
        if (!SlabRange(origin.Y, dir.Y, bounds.Min.Y, bounds.Max.Y, ref tMin, ref tMax)) return false;
        if (!SlabRange(origin.Z, dir.Z, bounds.Min.Z, bounds.Max.Z, ref tMin, ref tMax)) return false;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SlabRange(double o, double d, double min, double max, ref double tMin, ref double tMax)
    {
        if (Math.Abs(d) < 1e-12)
            return o >= min - 1e-6 && o <= max + 1e-6;

        var inv = 1.0 / d;
        var t1 = (min - o) * inv;
        var t2 = (max - o) * inv;
        if (t1 > t2) (t1, t2) = (t2, t1);
        if (t1 > tMin) tMin = t1;
        if (t2 < tMax) tMax = t2;
        return tMin <= tMax + 1e-6 * Math.Max(1.0, Math.Abs(tMax));
    }

    public static bool RayIntersectsVolume(
        Vector3 origin,
        Vector3 dir,
        float maxDist,
        in WorldHitVolume vol,
        out float distance,
        out Vector3 normal)
    {
        return vol.Shape switch
        {
            HitVolumeShapeKind.Sphere => RayIntersectsSphere(origin, dir, maxDist, vol.Center, vol.Dimensions.X, out distance, out normal),
            HitVolumeShapeKind.Capsule => RayIntersectsCapsule(origin, dir, maxDist, vol.Center, vol.Orientation, vol.Dimensions.X, vol.Dimensions.Y, out distance, out normal),
            _ => RayIntersectsOrientedBox(origin, dir, maxDist, vol.Center, vol.Orientation, vol.Dimensions, out distance, out normal)
        };
    }

    public static bool RayIntersectsSphere(
        Vector3 origin,
        Vector3 dir,
        float maxDist,
        Vector3 center,
        float radius,
        out float distance,
        out Vector3 normal)
    {
        var ocX = (double)origin.X - center.X;
        var ocY = (double)origin.Y - center.Y;
        var ocZ = (double)origin.Z - center.Z;
        var r = (double)radius;
        var rSq = r * r;
        var ocSq = ocX * ocX + ocY * ocY + ocZ * ocZ;
        if (ocSq <= rSq)
        {
            distance = 0f;
            normal = -dir;
            return true;
        }

        var dx = (double)dir.X;
        var dy = (double)dir.Y;
        var dz = (double)dir.Z;
        var b = ocX * dx + ocY * dy + ocZ * dz;
        if (b > 0.0)
        {
            distance = 0f;
            normal = default;
            return false;
        }

        // Numerically stable perpendicular-distance discriminant: eliminates catastrophic cancellation at long range.
        var qx = ocX - b * dx;
        var qy = ocY - b * dy;
        var qz = ocZ - b * dz;
        var disc = rSq - (qx * qx + qy * qy + qz * qz);
        if (disc < -1e-9 * rSq)
        {
            distance = 0f;
            normal = default;
            return false;
        }

        var t = -b - Math.Sqrt(Math.Max(0.0, disc));
        if (t < 0.0) t = 0.0;
        if (t > maxDist)
        {
            distance = 0f;
            normal = default;
            return false;
        }

        distance = (float)t;
        var nx = (float)(ocX + dx * t);
        var ny = (float)(ocY + dy * t);
        var nz = (float)(ocZ + dz * t);
        var n = new Vector3(nx, ny, nz);
        var nLenSq = n.LengthSquared();
        normal = nLenSq > 1e-12f ? n / MathF.Sqrt(nLenSq) : -dir;
        return true;
    }

    public static bool RayIntersectsCapsule(
        Vector3 origin,
        Vector3 dir,
        float maxDist,
        Vector3 center,
        Quaternion orientation,
        float radius,
        float halfLen,
        out float distance,
        out Vector3 normal)
    {
        if (halfLen <= 1e-6f)
            return RayIntersectsSphere(origin, dir, maxDist, center, radius, out distance, out normal);

        var invQ = Quaternion.Conjugate(orientation);
        var lo = Vector3.Transform(origin - center, invQ);
        var ld = Vector3.Transform(dir, invQ);

        // Check origin inside capsule.
        var clampedY = Math.Clamp(lo.Y, -halfLen, halfLen);
        var closestAxis = new Vector3(0f, clampedY, 0f);
        if (Vector3.DistanceSquared(lo, closestAxis) <= radius * radius)
        {
            distance = 0f;
            normal = -dir;
            return true;
        }

        var bestT = float.PositiveInfinity;
        var bestLocalNormal = Vector3.Zero;

        // 1. Infinite cylinder x^2 + z^2 = r^2, clamped to y in [-halfLen, +halfLen].
        var ldx = (double)ld.X;
        var ldz = (double)ld.Z;
        var lox = (double)lo.X;
        var loz = (double)lo.Z;
        var r = (double)radius;
        var a = ldx * ldx + ldz * ldz;
        if (a > 1e-14)
        {
            var b = lox * ldx + loz * ldz;
            var c = lox * lox + loz * loz - r * r;
            var disc = b * b - a * c;
            if (disc >= -1e-9 * a * r * r)
            {
                var t = (-b - Math.Sqrt(Math.Max(0.0, disc))) / a;
                if (t >= 0.0 && t <= maxDist && t < bestT)
                {
                    var hy = lo.Y + ld.Y * t;
                    if (hy >= -halfLen && hy <= halfLen)
                    {
                        var hx = (float)(lox + ldx * t);
                        var hz = (float)(loz + ldz * t);
                        var n = new Vector3(hx, 0f, hz);
                        var nLen = n.Length();
                        bestT = (float)t;
                        bestLocalNormal = nLen > 1e-6f ? n / nLen : -ld;
                    }
                }
            }
        }

        // 2. Top cap sphere at (0, +halfLen, 0).
        if (RayIntersectsSphere(lo, ld, MathF.Min(maxDist, bestT), new Vector3(0f, halfLen, 0f), radius, out var tTop, out var nTop) &&
            tTop < bestT)
        {
            bestT = tTop;
            bestLocalNormal = nTop;
        }

        // 3. Bottom cap sphere at (0, -halfLen, 0).
        if (RayIntersectsSphere(lo, ld, MathF.Min(maxDist, bestT), new Vector3(0f, -halfLen, 0f), radius, out var tBot, out var nBot) &&
            tBot < bestT)
        {
            bestT = tBot;
            bestLocalNormal = nBot;
        }

        if (!float.IsFinite(bestT))
        {
            distance = 0f;
            normal = default;
            return false;
        }

        distance = bestT;
        normal = Vector3.Normalize(Vector3.Transform(bestLocalNormal, orientation));
        return true;
    }

    public static bool RayIntersectsOrientedBox(
        Vector3 origin,
        Vector3 dir,
        float maxDist,
        Vector3 center,
        Quaternion orientation,
        Vector3 halfExtents,
        out float distance,
        out Vector3 normal)
    {
        var invQ = Quaternion.Conjugate(orientation);
        var lo = Vector3.Transform(origin - center, invQ);
        var ld = Vector3.Transform(dir, invQ);

        if (!RayIntersectsLocalAabb(lo, ld, halfExtents, maxDist, out distance, out var localNormal))
        {
            normal = default;
            return false;
        }

        normal = distance == 0f
            ? -dir
            : Vector3.Normalize(Vector3.Transform(localNormal, orientation));
        return true;
    }

    private static bool RayIntersectsLocalAabb(
        Vector3 origin,
        Vector3 dir,
        Vector3 halfExtents,
        float maxDist,
        out float distance,
        out Vector3 localNormal)
    {
        var tMin = double.NegativeInfinity;
        var tMax = double.PositiveInfinity;
        var hitAxis = -1;
        var hitSign = 0f;

        if (!SlabAxis(origin.X, dir.X, -halfExtents.X, halfExtents.X, 0, ref tMin, ref tMax, ref hitAxis, ref hitSign) ||
            !SlabAxis(origin.Y, dir.Y, -halfExtents.Y, halfExtents.Y, 1, ref tMin, ref tMax, ref hitAxis, ref hitSign) ||
            !SlabAxis(origin.Z, dir.Z, -halfExtents.Z, halfExtents.Z, 2, ref tMin, ref tMax, ref hitAxis, ref hitSign))
        {
            distance = 0f;
            localNormal = default;
            return false;
        }

        if (tMax < 0.0 || tMin > maxDist)
        {
            distance = 0f;
            localNormal = default;
            return false;
        }

        if (tMin <= 0.0)
        {
            distance = 0f;
            localNormal = -dir;
            return true;
        }

        distance = (float)tMin;
        localNormal = hitAxis switch
        {
            0 => new Vector3(hitSign, 0f, 0f),
            1 => new Vector3(0f, hitSign, 0f),
            2 => new Vector3(0f, 0f, hitSign),
            _ => -dir
        };
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SlabAxis(
        double origin, double dir, double min, double max, int axis,
        ref double tMin, ref double tMax, ref int hitAxis, ref float hitSign)
    {
        if (Math.Abs(dir) < 1e-12)
            return origin >= min - 1e-6 && origin <= max + 1e-6;

        var inv = 1.0 / dir;
        var t1 = (min - origin) * inv;
        var t2 = (max - origin) * inv;
        var sign = -1f;
        if (t1 > t2)
        {
            (t1, t2) = (t2, t1);
            sign = 1f;
        }

        if (t1 > tMin)
        {
            tMin = t1;
            hitAxis = axis;
            hitSign = sign;
        }
        if (t2 < tMax)
            tMax = t2;

        return tMin <= tMax + 1e-7 * Math.Max(1.0, Math.Abs(tMax));
    }

    public static bool SphereOverlapsVolume(
        Vector3 center,
        float radius,
        in WorldHitVolume vol,
        out float distance,
        out Vector3 contactPos,
        out Vector3 normal)
    {
        switch (vol.Shape)
        {
            case HitVolumeShapeKind.Sphere:
            {
                var diff = center - vol.Center;
                var distSq = diff.LengthSquared();
                var sum = radius + vol.Dimensions.X;
                if (distSq > sum * sum)
                {
                    distance = 0f; contactPos = default; normal = default;
                    return false;
                }
                var dist = MathF.Sqrt(distSq);
                normal = dist > 1e-6f ? diff / dist : Vector3.UnitY;
                distance = MathF.Max(0f, dist - vol.Dimensions.X);
                contactPos = vol.Center + normal * MathF.Min(dist, vol.Dimensions.X);
                return true;
            }
            case HitVolumeShapeKind.Capsule:
            {
                var invQ = Quaternion.Conjugate(vol.Orientation);
                var localCenter = Vector3.Transform(center - vol.Center, invQ);
                var clampedY = Math.Clamp(localCenter.Y, -vol.Dimensions.Y, vol.Dimensions.Y);
                var axisPt = new Vector3(0f, clampedY, 0f);
                var diff = localCenter - axisPt;
                var distSq = diff.LengthSquared();
                var sum = radius + vol.Dimensions.X;
                if (distSq > sum * sum)
                {
                    distance = 0f; contactPos = default; normal = default;
                    return false;
                }
                var dist = MathF.Sqrt(distSq);
                var localNormal = dist > 1e-6f ? diff / dist : Vector3.UnitY;
                var localContact = axisPt + localNormal * MathF.Min(dist, vol.Dimensions.X);
                normal = Vector3.Normalize(Vector3.Transform(localNormal, vol.Orientation));
                contactPos = vol.Center + Vector3.Transform(localContact, vol.Orientation);
                distance = MathF.Max(0f, dist - vol.Dimensions.X);
                return true;
            }
            default: // OrientedBox
            {
                var invQ = Quaternion.Conjugate(vol.Orientation);
                var localCenter = Vector3.Transform(center - vol.Center, invQ);
                var clamped = Vector3.Clamp(localCenter, -vol.Dimensions, vol.Dimensions);
                var diff = localCenter - clamped;
                var distSq = diff.LengthSquared();
                if (distSq > radius * radius)
                {
                    distance = 0f; contactPos = default; normal = default;
                    return false;
                }
                var dist = MathF.Sqrt(distSq);
                Vector3 localNormal;
                if (dist > 1e-6f)
                {
                    localNormal = diff / dist;
                }
                else
                {
                    // Center is inside box: push out along nearest face.
                    var dx = vol.Dimensions.X - MathF.Abs(localCenter.X);
                    var dy = vol.Dimensions.Y - MathF.Abs(localCenter.Y);
                    var dz = vol.Dimensions.Z - MathF.Abs(localCenter.Z);
                    if (dx <= dy && dx <= dz)
                        localNormal = new Vector3(localCenter.X >= 0f ? 1f : -1f, 0f, 0f);
                    else if (dy <= dz)
                        localNormal = new Vector3(0f, localCenter.Y >= 0f ? 1f : -1f, 0f);
                    else
                        localNormal = new Vector3(0f, 0f, localCenter.Z >= 0f ? 1f : -1f);
                }
                normal = Vector3.Normalize(Vector3.Transform(localNormal, vol.Orientation));
                contactPos = vol.Center + Vector3.Transform(clamped, vol.Orientation);
                distance = dist;
                return true;
            }
        }
    }

    public static bool SweepSphereAgainstVolume(
        Vector3 start,
        Vector3 dir,
        float length,
        float sweepRadius,
        in WorldHitVolume vol,
        out float distance,
        out Vector3 contactPos,
        out Vector3 normal)
    {
        if (sweepRadius <= 1e-6f)
        {
            if (RayIntersectsVolume(start, dir, length, in vol, out distance, out normal))
            {
                contactPos = start + dir * distance;
                return true;
            }
            contactPos = default;
            return false;
        }

        switch (vol.Shape)
        {
            case HitVolumeShapeKind.Sphere:
            {
                if (!RayIntersectsSphere(start, dir, length, vol.Center, vol.Dimensions.X + sweepRadius, out distance, out normal))
                {
                    contactPos = default;
                    return false;
                }
                contactPos = start + dir * distance - normal * sweepRadius;
                return true;
            }
            case HitVolumeShapeKind.Capsule:
            {
                if (!RayIntersectsCapsule(start, dir, length, vol.Center, vol.Orientation,
                    vol.Dimensions.X + sweepRadius, vol.Dimensions.Y, out distance, out normal))
                {
                    contactPos = default;
                    return false;
                }
                contactPos = start + dir * distance - normal * sweepRadius;
                return true;
            }
            default: // OrientedBox: exact ray vs Minkowski-rounded OBB
            {
                var invQ = Quaternion.Conjugate(vol.Orientation);
                var lo = Vector3.Transform(start - vol.Center, invQ);
                var ld = Vector3.Transform(dir, invQ);
                var he = vol.Dimensions;

                // Initial overlap test.
                var initClamped = Vector3.Clamp(lo, -he, he);
                if (Vector3.DistanceSquared(lo, initClamped) <= sweepRadius * sweepRadius)
                {
                    distance = 0f;
                    normal = -dir;
                    contactPos = vol.Center + Vector3.Transform(initClamped, vol.Orientation);
                    return true;
                }

                // Broad test against expanded AABB (he + sweepRadius).
                var expanded = he + new Vector3(sweepRadius);
                if (!RayIntersectsLocalAabb(lo, ld, expanded, length, out var tBox, out var boxNormal))
                {
                    distance = 0f; contactPos = default; normal = default;
                    return false;
                }

                // Check if expanded-box entry lies strictly on a flat face (tBox > 0 and at most 1 coordinate outside [-he, he]).
                if (tBox > 0f)
                {
                    var hitLocal = lo + ld * tBox;
                    var outX = MathF.Abs(hitLocal.X) > he.X + 1e-5f;
                    var outY = MathF.Abs(hitLocal.Y) > he.Y + 1e-5f;
                    var outZ = MathF.Abs(hitLocal.Z) > he.Z + 1e-5f;
                    var outsideAxes = (outX ? 1 : 0) + (outY ? 1 : 0) + (outZ ? 1 : 0);

                    if (outsideAxes <= 1)
                    {
                        distance = tBox;
                        normal = Vector3.Normalize(Vector3.Transform(boxNormal, vol.Orientation));
                        contactPos = vol.Center + Vector3.Transform(Vector3.Clamp(hitLocal, -he, he), vol.Orientation);
                        return true;
                    }
                }

                // Hit entered an edge/corner Voronoi region: test exact rounded edges & corners.
                var bestT = float.PositiveInfinity;
                var bestLocalNormal = Vector3.Zero;
                var bestLocalContact = Vector3.Zero;

                // Test 12 box edges as capsules of radius sweepRadius (which also include all 8 corner spheres).
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(-he.X, -he.Y, 0f), EdgeAxisZRotation, he.Z, ref bestT, ref bestLocalNormal, ref bestLocalContact);
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(he.X, -he.Y, 0f), EdgeAxisZRotation, he.Z, ref bestT, ref bestLocalNormal, ref bestLocalContact);
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(-he.X, he.Y, 0f), EdgeAxisZRotation, he.Z, ref bestT, ref bestLocalNormal, ref bestLocalContact);
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(he.X, he.Y, 0f), EdgeAxisZRotation, he.Z, ref bestT, ref bestLocalNormal, ref bestLocalContact);

                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(-he.X, 0f, -he.Z), Quaternion.Identity, he.Y, ref bestT, ref bestLocalNormal, ref bestLocalContact);
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(he.X, 0f, -he.Z), Quaternion.Identity, he.Y, ref bestT, ref bestLocalNormal, ref bestLocalContact);
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(-he.X, 0f, he.Z), Quaternion.Identity, he.Y, ref bestT, ref bestLocalNormal, ref bestLocalContact);
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(he.X, 0f, he.Z), Quaternion.Identity, he.Y, ref bestT, ref bestLocalNormal, ref bestLocalContact);

                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(0f, -he.Y, -he.Z), EdgeAxisXRotation, he.X, ref bestT, ref bestLocalNormal, ref bestLocalContact);
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(0f, he.Y, -he.Z), EdgeAxisXRotation, he.X, ref bestT, ref bestLocalNormal, ref bestLocalContact);
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(0f, -he.Y, he.Z), EdgeAxisXRotation, he.X, ref bestT, ref bestLocalNormal, ref bestLocalContact);
                TestEdgeCapsule(lo, ld, length, sweepRadius, new Vector3(0f, he.Y, he.Z), EdgeAxisXRotation, he.X, ref bestT, ref bestLocalNormal, ref bestLocalContact);

                if (!float.IsFinite(bestT))
                {
                    distance = 0f; contactPos = default; normal = default;
                    return false;
                }

                distance = bestT;
                normal = Vector3.Normalize(Vector3.Transform(bestLocalNormal, vol.Orientation));
                contactPos = vol.Center + Vector3.Transform(bestLocalContact, vol.Orientation);
                return true;
            }
        }
    }

    private static void TestEdgeCapsule(
        Vector3 lo, Vector3 ld, float maxDist, float radius,
        Vector3 edgeCenter, Quaternion edgeRotation, float halfLen,
        ref float bestT, ref Vector3 bestNormal, ref Vector3 bestContact)
    {
        var limit = MathF.Min(maxDist, bestT);
        if (RayIntersectsCapsule(lo, ld, limit, edgeCenter, edgeRotation, radius, halfLen, out var t, out var n) && t < bestT)
        {
            bestT = t;
            bestNormal = n;
            bestContact = lo + ld * t - n * radius;
        }
    }
}
