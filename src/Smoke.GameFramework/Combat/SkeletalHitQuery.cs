using Smoke.Mathematics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Combat;

/// <summary>
/// Allocation-free, deterministic geometric queries (raycast, sphere overlap, sphere sweep)
/// against <see cref="SkeletalHitboxSet"/>s and <see cref="WorldHitVolume"/> buffers.
/// </summary>
public static class SkeletalHitQuery
{
    /// <summary>Finds the closest valid hit along a ray against a span of evaluated volumes.</summary>
    public static bool TryRaycast(
        ReadOnlySpan<WorldHitVolume> volumes,
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        out SkeletalHitResult hit,
        long excludedTargetId = 0,
        uint layerMask = uint.MaxValue,
        int? requiredRegionId = null)
    {
        hit = default;
        if (!ValidateRay(origin, direction, maxDistance, out var dir) || volumes.IsEmpty)
            return false;

        return TryRaycastUnit(volumes, origin, dir, maxDistance, out hit, excludedTargetId, layerMask, requiredRegionId);
    }

    /// <summary>Finds the closest valid hit along a ray across multiple <see cref="SkeletalHitboxSet"/>s using aggregate AABB broadphase.</summary>
    public static bool TryRaycast(
        ReadOnlySpan<SkeletalHitboxSet> sets,
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        out SkeletalHitResult hit,
        long excludedTargetId = 0,
        uint layerMask = uint.MaxValue,
        int? requiredRegionId = null)
    {
        hit = default;
        if (!ValidateRay(origin, direction, maxDistance, out var dir) || sets.IsEmpty)
            return false;

        var hasHit = false;
        var best = default(SkeletalHitResult);
        var limit = maxDistance;

        for (var s = 0; s < sets.Length; s++)
        {
            var set = sets[s];
            if (set is null || !set.HasActiveVolumes)
                continue;
            if (excludedTargetId != 0 && set.TargetId == excludedTargetId)
                continue;
            if (!SkeletalHitGeometry.RayIntersectsAabbBroadphase(origin, dir, set.AggregateBounds, limit))
                continue;

            if (TryRaycastUnit(set.WorldVolumes, origin, dir, limit,
                out var candidate, excludedTargetId, layerMask, requiredRegionId))
            {
                if (candidate.Distance <= maxDistance && (!hasHit || CompareResults(in candidate, in best) < 0))
                {
                    best = candidate;
                    hasHit = true;
                    limit = best.Distance;
                }
            }
        }

        if (!hasHit)
            return false;

        // Recompute fraction against caller's maxDistance since inner limit may have tightened.
        var fraction = maxDistance > 0f ? Math.Clamp(best.Distance / maxDistance, 0f, 1f) : 0f;
        hit = best with { Fraction = fraction };
        return true;
    }

    private static bool TryRaycastUnit(
        ReadOnlySpan<WorldHitVolume> volumes,
        Vector3 origin,
        Vector3 unitDir,
        float maxDistance,
        out SkeletalHitResult hit,
        long excludedTargetId,
        uint layerMask,
        int? requiredRegionId)
    {
        var hasHit = false;
        var best = default(SkeletalHitResult);
        var limit = maxDistance;

        for (var i = 0; i < volumes.Length; i++)
        {
            ref readonly var vol = ref volumes[i];
            if (!MatchesFilter(in vol, excludedTargetId, layerMask, requiredRegionId))
                continue;
            if (!SkeletalHitGeometry.RayIntersectsAabbBroadphase(origin, unitDir, vol.Bounds, limit))
                continue;
            if (!SkeletalHitGeometry.RayIntersectsVolume(origin, unitDir, limit, in vol, out var t, out var normal))
                continue;
            if (t > maxDistance)
                continue;

            var fraction = maxDistance > 0f ? Math.Clamp(t / maxDistance, 0f, 1f) : 0f;
            var candidate = new SkeletalHitResult(
                vol.TargetId, vol.VolumeId, vol.JointIndex, vol.RegionId,
                t, fraction, origin + unitDir * t, normal, vol.Priority);

            if (!hasHit || CompareResults(in candidate, in best) < 0)
            {
                best = candidate;
                hasHit = true;
                limit = best.Distance;
            }
        }

        if (!hasHit)
        {
            hit = default;
            return false;
        }
        hit = best;
        return true;
    }

    /// <summary>
    /// Collects all valid hits along a ray into <paramref name="destination"/>, sorted deterministically by
    /// <c>(Distance, -Priority, TargetId, RegionId, VolumeId)</c>.
    /// </summary>
    public static int RaycastAll(
        ReadOnlySpan<SkeletalHitboxSet> sets,
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        Span<SkeletalHitResult> destination,
        out bool truncated,
        bool deduplicateByTarget = true,
        long excludedTargetId = 0,
        uint layerMask = uint.MaxValue,
        int? requiredRegionId = null)
    {
        truncated = false;
        if (!ValidateRay(origin, direction, maxDistance, out var dir) || sets.IsEmpty)
            return 0;

        var count = 0;
        for (var s = 0; s < sets.Length; s++)
        {
            var set = sets[s];
            if (set is null || !set.HasActiveVolumes)
                continue;
            if (excludedTargetId != 0 && set.TargetId == excludedTargetId)
                continue;
            if (!SkeletalHitGeometry.RayIntersectsAabbBroadphase(origin, dir, set.AggregateBounds, maxDistance))
                continue;

            var volumes = set.WorldVolumes;
            for (var i = 0; i < volumes.Length; i++)
            {
                ref readonly var vol = ref volumes[i];
                if (!MatchesFilter(in vol, excludedTargetId, layerMask, requiredRegionId))
                    continue;
                if (!SkeletalHitGeometry.RayIntersectsAabbBroadphase(origin, dir, vol.Bounds, maxDistance))
                    continue;
                if (!SkeletalHitGeometry.RayIntersectsVolume(origin, dir, maxDistance, in vol, out var t, out var normal))
                    continue;

                var fraction = maxDistance > 0f ? Math.Clamp(t / maxDistance, 0f, 1f) : 0f;
                var candidate = new SkeletalHitResult(
                    vol.TargetId, vol.VolumeId, vol.JointIndex, vol.RegionId,
                    t, fraction, origin + dir * t, normal, vol.Priority);

                InsertResult(in candidate, destination, ref count, ref truncated, deduplicateByTarget);
            }
        }

        return count;
    }

    /// <summary>Finds skeletal volumes overlapping a world-space sphere, sorted deterministically.</summary>
    public static int OverlapSphere(
        ReadOnlySpan<SkeletalHitboxSet> sets,
        Vector3 center,
        float radius,
        Span<SkeletalHitResult> destination,
        out bool truncated,
        bool deduplicateByTarget = false,
        long excludedTargetId = 0,
        uint layerMask = uint.MaxValue,
        int? requiredRegionId = null) =>
        CollectOverlaps(sets, center, radius, destination, out truncated, deduplicateByTarget,
            excludedTargetId, layerMask, requiredRegionId, stationarySweep: false);

    private static int CollectOverlaps(
        ReadOnlySpan<SkeletalHitboxSet> sets, Vector3 center, float radius,
        Span<SkeletalHitResult> destination, out bool truncated, bool deduplicateByTarget,
        long excludedTargetId, uint layerMask, int? requiredRegionId, bool stationarySweep)
    {
        truncated = false;
        if (!IsFiniteVector(center) || !float.IsFinite(radius) || radius < 0f || sets.IsEmpty)
            return 0;

        var sphere = new BoundingSphere(center, radius);
        var count = 0;

        for (var s = 0; s < sets.Length; s++)
        {
            var set = sets[s];
            if (set is null || !set.HasActiveVolumes)
                continue;
            if (excludedTargetId != 0 && set.TargetId == excludedTargetId)
                continue;
            if (!sphere.Intersects(set.AggregateBounds))
                continue;

            var volumes = set.WorldVolumes;
            for (var i = 0; i < volumes.Length; i++)
            {
                ref readonly var vol = ref volumes[i];
                if (!MatchesFilter(in vol, excludedTargetId, layerMask, requiredRegionId))
                    continue;
                if (!sphere.Intersects(vol.Bounds))
                    continue;
                if (!SkeletalHitGeometry.SphereOverlapsVolume(center, radius, in vol, out var dist, out var contactPos, out var normal))
                    continue;

                var candidate = new SkeletalHitResult(
                    vol.TargetId, vol.VolumeId, vol.JointIndex, vol.RegionId,
                    stationarySweep ? 0f : dist, 0f, contactPos, normal, vol.Priority);

                InsertResult(in candidate, destination, ref count, ref truncated, deduplicateByTarget);
            }
        }

        return count;
    }

    /// <summary>
    /// Sweeps a sphere of <paramref name="radius"/> continuously from <paramref name="start"/> to <paramref name="end"/>
    /// against skeletal hit volumes, writing contacts sorted deterministically into <paramref name="destination"/>.
    /// </summary>
    public static int SweepSphere(
        ReadOnlySpan<SkeletalHitboxSet> sets,
        Vector3 start,
        Vector3 end,
        float radius,
        Span<SkeletalHitResult> destination,
        out bool truncated,
        bool deduplicateByTarget = true,
        long excludedTargetId = 0,
        uint layerMask = uint.MaxValue,
        int? requiredRegionId = null)
    {
        truncated = false;
        if (!IsFiniteVector(start) || !IsFiniteVector(end) || !float.IsFinite(radius) || radius < 0f ||
            sets.IsEmpty)
            return 0;

        var delta = end - start;
        var length = delta.Length();
        if (length <= 1e-6f)
        {
            // All initial contacts tie on travel distance before sorting and deduplication.
            return CollectOverlaps(sets, start, radius, destination, out truncated,
                deduplicateByTarget, excludedTargetId, layerMask, requiredRegionId, stationarySweep: true);
        }

        var dir = delta / length;
        var pad = new Vector3(radius);
        var sweepBounds = new BoundingBox3(Vector3.Min(start, end) - pad, Vector3.Max(start, end) + pad);
        var count = 0;

        for (var s = 0; s < sets.Length; s++)
        {
            var set = sets[s];
            if (set is null || !set.HasActiveVolumes)
                continue;
            if (excludedTargetId != 0 && set.TargetId == excludedTargetId)
                continue;
            if (!sweepBounds.Intersects(set.AggregateBounds))
                continue;

            var volumes = set.WorldVolumes;
            for (var i = 0; i < volumes.Length; i++)
            {
                ref readonly var vol = ref volumes[i];
                if (!MatchesFilter(in vol, excludedTargetId, layerMask, requiredRegionId))
                    continue;
                if (!sweepBounds.Intersects(vol.Bounds))
                    continue;
                if (!SkeletalHitGeometry.SweepSphereAgainstVolume(start, dir, length, radius, in vol, out var t, out var contactPos, out var normal))
                    continue;

                var fraction = Math.Clamp(t / length, 0f, 1f);
                var candidate = new SkeletalHitResult(
                    vol.TargetId, vol.VolumeId, vol.JointIndex, vol.RegionId,
                    t, fraction, contactPos, normal, vol.Priority);

                InsertResult(in candidate, destination, ref count, ref truncated, deduplicateByTarget);
            }
        }

        return count;
    }

    private static void InsertResult(
        in SkeletalHitResult candidate,
        Span<SkeletalHitResult> destination,
        ref int count,
        ref bool truncated,
        bool deduplicateByTarget)
    {
        if (deduplicateByTarget)
        {
            for (var k = 0; k < count; k++)
            {
                if (destination[k].TargetId == candidate.TargetId)
                {
                    if (CompareResults(in candidate, in destination[k]) < 0)
                    {
                        destination[k] = candidate;
                        SortResults(destination[..count]);
                    }
                    return;
                }
            }
        }

        if (count < destination.Length)
        {
            destination[count++] = candidate;
            SortResults(destination[..count]);
        }
        else
        {
            truncated = true;
            if (count == 0) return;
            var last = count - 1;
            if (CompareResults(in candidate, in destination[last]) < 0)
            {
                destination[last] = candidate;
                SortResults(destination[..count]);
            }
        }
    }

    internal static int CompareResults(in SkeletalHitResult a, in SkeletalHitResult b)
    {
        var distance = a.Distance.CompareTo(b.Distance);
        if (distance != 0)
            return distance;

        var prioCmp = b.Priority.CompareTo(a.Priority);
        if (prioCmp != 0)
            return prioCmp;

        var targetCmp = a.TargetId.CompareTo(b.TargetId);
        if (targetCmp != 0)
            return targetCmp;

        var regionCmp = a.RegionId.CompareTo(b.RegionId);
        if (regionCmp != 0)
            return regionCmp;

        return a.VolumeId.CompareTo(b.VolumeId);
    }

    private static void SortResults(Span<SkeletalHitResult> span)
    {
        for (var i = 1; i < span.Length; i++)
        {
            var key = span[i];
            var j = i - 1;
            while (j >= 0 && CompareResults(in key, in span[j]) < 0)
            {
                span[j + 1] = span[j];
                j--;
            }
            span[j + 1] = key;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MatchesFilter(in WorldHitVolume vol, long excludedTargetId, uint layerMask, int? requiredRegionId)
    {
        if (!vol.Active)
            return false;
        if (excludedTargetId != 0 && vol.TargetId == excludedTargetId)
            return false;
        if ((vol.LayerMask & layerMask) == 0u)
            return false;
        if (requiredRegionId.HasValue && vol.RegionId != requiredRegionId.Value)
            return false;
        return true;
    }

    private static bool ValidateRay(Vector3 origin, Vector3 direction, float maxDistance, out Vector3 unitDir)
    {
        unitDir = default;
        if (!IsFiniteVector(origin) || !IsFiniteVector(direction) ||
            !float.IsFinite(maxDistance) || maxDistance < 0f)
            return false;
        var lenSq = direction.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq < 1e-12f)
            return false;
        unitDir = direction / MathF.Sqrt(lenSq);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFiniteVector(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
