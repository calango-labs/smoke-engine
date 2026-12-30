using Smoke.Extensions;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Combat;

/// <summary>One target collected by a multi-target melee arc sweep, ordered from closest to furthest.</summary>
public readonly record struct MeleeSweepHit(int TargetIndex, float DistanceSquared, float ArcAlignment);

/// <summary>
/// Allocation-free multi-target melee arc sweep built on <see cref="MeleeArcQuery"/> and <see cref="MeleeContact"/>.
/// Collects up to <c>maxTargets</c> unoccluded living targets sorted by planar distance ascending.
/// </summary>
public static class MeleeSweepQuery
{
    public static int CollectHits(
        in MeleeArcQuery arc,
        IRaycastSource physicsWorld,
        Vector3 attackerFeet,
        ReadOnlySpan<Vector3> targetFeetPositions,
        ReadOnlySpan<bool> targetAlive,
        Span<MeleeSweepHit> destination,
        int maxTargets,
        float rayHeightMeters = 1.1f,
        float targetRadiusMeters = 0.05f)
    {
        ArgumentNullException.ThrowIfNull(physicsWorld);
        ArgumentOutOfRangeException.ThrowIfNotFinite(attackerFeet);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(rayHeightMeters);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(targetRadiusMeters);

        if (maxTargets <= 0 || destination.IsEmpty)
            return 0;

        var limit = Math.Min(maxTargets, destination.Length);
        var count = Math.Min(targetFeetPositions.Length, targetAlive.Length);
        var hitCount = 0;

        for (var i = 0; i < count; i++)
        {
            if (!targetAlive[i])
                continue;

            var targetFeet = targetFeetPositions[i];
            if (!MeleeContact.CanHit(in arc, physicsWorld, attackerFeet, targetFeet, rayHeightMeters, targetRadiusMeters))
                continue;

            var offset = targetFeet - attackerFeet;
            var distSq = MeleeArcQuery.DistanceSquared(offset);
            if (hitCount == limit && distSq >= destination[hitCount - 1].DistanceSquared)
                continue;

            var alignment = 1f;
            if (distSq > 1e-8f)
            {
                var invDist = 1f / MathF.Sqrt(distSq);
                alignment = Vector2.Dot(arc.Direction, new Vector2(offset.X * invDist, offset.Z * invDist));
            }

            var candidate = new MeleeSweepHit(i, distSq, alignment);
            var insertAt = hitCount < limit ? hitCount++ : limit - 1;
            while (insertAt > 0 && destination[insertAt - 1].DistanceSquared > distSq)
            {
                destination[insertAt] = destination[insertAt - 1];
                insertAt--;
            }

            destination[insertAt] = candidate;
        }

        return hitCount;
    }
}

/// <summary>
/// Opt-in, fixed-capacity deduplication tracker for multi-step melee sweeps.
/// Separates geometric contact detection from consumer damage application so a single swing
/// does not inadvertently apply duplicate hits across consecutive simulation steps or adjacent volumes.
/// </summary>
public sealed class MeleeContactTracker
{
    private readonly long[] _targetIds;
    private readonly int[] _regionIds;
    private int _count;

    public MeleeContactTracker(int capacity = 16)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _targetIds = new long[capacity];
        _regionIds = new int[capacity];
    }

    public int Capacity => _targetIds.Length;
    public int Count => _count;

    /// <summary>Resets all recorded contacts at the start or end of a swing.</summary>
    public void Reset() => _count = 0;

    /// <summary>
    /// Attempts to record a contact. When <paramref name="deduplicatePerRegion"/> is <c>false</c>,
    /// each <paramref name="targetId"/> is accepted at most once per swing; when <c>true</c>, each
    /// <c>(targetId, regionId)</c> pair is accepted at most once.
    /// </summary>
    public bool TryRegister(long targetId, int regionId = 0, bool deduplicatePerRegion = false)
    {
        for (var i = 0; i < _count; i++)
        {
            if (_targetIds[i] == targetId && (!deduplicatePerRegion || _regionIds[i] == regionId))
                return false;
        }

        if (_count == _targetIds.Length)
            return false;

        _targetIds[_count] = targetId;
        _regionIds[_count] = regionId;
        _count++;
        return true;
    }

    /// <summary>
    /// Filters swept skeletal hits into <paramref name="accepted"/>, registering each newly contacted
    /// target (or target-region pair) and skipping already-contacted entries.
    /// </summary>
    public int FilterNewContacts(
        ReadOnlySpan<SkeletalHitResult> candidates,
        Span<SkeletalHitResult> accepted,
        bool deduplicatePerRegion = false)
    {
        var written = 0;
        for (var i = 0; i < candidates.Length && written < accepted.Length; i++)
        {
            ref readonly var hit = ref candidates[i];
            if (TryRegister(hit.TargetId, hit.RegionId, deduplicatePerRegion))
                accepted[written++] = hit;
        }
        return written;
    }
}
