using Smoke.Core;
using Smoke.Physics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Combat;

/// <summary>Directional quadrant of an impact relative to a target's facing vector.</summary>
public enum ImpactDirectionQuadrant : byte
{
    Front = 0,
    Back = 1,
    Left = 2,
    Right = 3
}

/// <summary>Typed target or occluder volume used in allocation-free impact resolution.</summary>
public readonly record struct ImpactTargetVolume(
    long TargetId,
    int RegionId,
    int MaterialId,
    Vector3 Center,
    Vector3 HalfExtents,
    int Priority = 0);

/// <summary>Parameters for a directional impact query.</summary>
public readonly record struct ImpactQuery(
    Vector3 Origin,
    Vector3 Direction,
    float MaxDistance,
    long InstigatorTargetId,
    float BaseMagnitude,
    float BasePostureImpulse);

/// <summary>Resolved impact contact produced by <see cref="ImpactResolver"/>.</summary>
public readonly record struct ImpactResolutionResult(
    long TargetId,
    int RegionId,
    int MaterialId,
    float Distance,
    Vector3 Point,
    Vector3 Normal,
    Vector3 IncomingDirection,
    float ResolvedMagnitude,
    float ResolvedPostureImpulse);

/// <summary>Directional reaction and posture interrupt summary for consumer feedback.</summary>
public readonly record struct ImpactReactionResponse(
    ImpactDirectionQuadrant Quadrant,
    bool PostureBroken,
    float BuildupRatio,
    float AppliedPostureImpulse);

/// <summary>Consumer-supplied callback mapping typed region and material IDs to magnitude and posture multipliers.</summary>
public delegate void ImpactCoefficientResolver(
    int regionId,
    int materialId,
    out float magnitudeMultiplier,
    out float postureMultiplier);

/// <summary>
/// Allocation-free, deterministic impact query resolver supporting occlusion (including real
/// <see cref="IRaycastSource"/> physics), instigator exclusion, multi-volume targets, stable tie-breaking,
/// buffer saturation reporting, and non-finite input guards.
/// </summary>
public static class ImpactResolver
{
    /// <summary>
    /// Resolves a ray query against <paramref name="targets"/> occluded by <paramref name="occluders"/>
    /// into caller-provided <paramref name="results"/> with zero heap allocations.
    /// </summary>
    public static int ResolveRay(
        in ImpactQuery query,
        ReadOnlySpan<ImpactTargetVolume> targets,
        ReadOnlySpan<ImpactTargetVolume> occluders,
        Span<ImpactResolutionResult> results,
        out bool truncated,
        ImpactCoefficientResolver? resolveCoefficients = null,
        float externalOccluderDistance = float.PositiveInfinity)
    {
        truncated = false;
        if (!ValidateQuery(in query, out var dir) || results.IsEmpty)
            return 0;

        float maxDist = MathF.Min(query.MaxDistance, externalOccluderDistance);
        if (!float.IsFinite(maxDist) || maxDist < 0f)
            return 0;

        // 1. Find closest occluder hit.
        for (int i = 0; i < occluders.Length; i++)
        {
            ref readonly var occ = ref occluders[i];
            if (occ.TargetId == query.InstigatorTargetId)
                continue;
            if (RayIntersectsAabb(query.Origin, dir, occ.Center, occ.HalfExtents, maxDist, out float t, out _))
            {
                if (t < maxDist)
                    maxDist = t;
            }
        }

        // 2. Collect closest valid hit per unique TargetId, sorted deterministically by (Distance, -Priority, TargetId, RegionId).
        int count = 0;
        for (int i = 0; i < targets.Length; i++)
        {
            ref readonly var vol = ref targets[i];
            if (vol.TargetId == query.InstigatorTargetId)
                continue;
            if (!IsValidBox(vol.Center, vol.HalfExtents))
                continue;
            if (!RayIntersectsAabb(query.Origin, dir, vol.Center, vol.HalfExtents, maxDist, out float t, out var normal))
                continue;

            float magMult = 1f;
            float posMult = 1f;
            if (resolveCoefficients is not null)
            {
                resolveCoefficients(vol.RegionId, vol.MaterialId, out magMult, out posMult);
                if (!float.IsFinite(magMult) || magMult < 0f) magMult = 0f;
                if (!float.IsFinite(posMult) || posMult < 0f) posMult = 0f;
            }

            var candidate = new ImpactResolutionResult(
                vol.TargetId,
                vol.RegionId,
                vol.MaterialId,
                t,
                query.Origin + dir * t,
                normal,
                dir,
                query.BaseMagnitude * magMult,
                query.BasePostureImpulse * posMult);

            // Check if this TargetId already has a recorded hit; keep the better one deterministically.
            int existingIdx = -1;
            for (int k = 0; k < count; k++)
            {
                if (results[k].TargetId == candidate.TargetId)
                {
                    existingIdx = k;
                    break;
                }
            }

            if (existingIdx >= 0)
            {
                if (CompareHits(in candidate, vol.Priority, in results[existingIdx], FindPriority(targets, results[existingIdx])) < 0)
                {
                    results[existingIdx] = candidate;
                    SortResults(results.Slice(0, count), targets);
                }
                continue;
            }

            if (count < results.Length)
            {
                results[count++] = candidate;
                SortResults(results.Slice(0, count), targets);
            }
            else
            {
                // Buffer saturated: replace worst entry only if candidate sorts strictly earlier.
                truncated = true;
                int last = count - 1;
                if (CompareHits(in candidate, vol.Priority, in results[last], FindPriority(targets, results[last])) < 0)
                {
                    results[last] = candidate;
                    SortResults(results.Slice(0, count), targets);
                }
            }
        }

        return count;
    }

    /// <summary>
    /// Resolves a ray query using a real <see cref="IRaycastSource"/> physics world as the static/dynamic occluder.
    /// </summary>
    public static int ResolveRayWithPhysics(
        IRaycastSource physicsWorld,
        in ImpactQuery query,
        CollisionLayer occluderMask,
        CharacterController? excludedCharacter,
        ReadOnlySpan<ImpactTargetVolume> targets,
        Span<ImpactResolutionResult> results,
        out bool truncated,
        ImpactCoefficientResolver? resolveCoefficients = null)
    {
        ArgumentNullException.ThrowIfNull(physicsWorld);
        truncated = false;
        if (!ValidateQuery(in query, out var dir))
            return 0;

        float physicsOccluderDist = query.MaxDistance;
        if (physicsWorld.Raycast(query.Origin, dir, query.MaxDistance, occluderMask, excludedCharacter, out var contact))
            physicsOccluderDist = contact.Distance;

        return ResolveRay(
            in query,
            targets,
            ReadOnlySpan<ImpactTargetVolume>.Empty,
            results,
            out truncated,
            resolveCoefficients,
            externalOccluderDistance: physicsOccluderDist);
    }

    private static bool ValidateQuery(in ImpactQuery query, out Vector3 normalizedDirection)
    {
        normalizedDirection = default;
        if (!IsFiniteVector(query.Origin) || !IsFiniteVector(query.Direction) ||
            !float.IsFinite(query.MaxDistance) || query.MaxDistance < 0f ||
            !float.IsFinite(query.BaseMagnitude) || query.BaseMagnitude < 0f ||
            !float.IsFinite(query.BasePostureImpulse) || query.BasePostureImpulse < 0f)
            return false;

        float lenSq = query.Direction.LengthSquared();
        if (lenSq < 1e-12f || !float.IsFinite(lenSq))
            return false;

        normalizedDirection = query.Direction / MathF.Sqrt(lenSq);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFiniteVector(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsValidBox(Vector3 center, Vector3 halfExtents) =>
        IsFiniteVector(center) && IsFiniteVector(halfExtents) &&
        halfExtents.X >= 0f && halfExtents.Y >= 0f && halfExtents.Z >= 0f;

    private static bool RayIntersectsAabb(
        Vector3 origin,
        Vector3 dir,
        Vector3 center,
        Vector3 halfExtents,
        float maxDist,
        out float hitDistance,
        out Vector3 hitNormal)
    {
        var min = center - halfExtents;
        var max = center + halfExtents;

        float tMin = float.NegativeInfinity;
        float tMax = float.PositiveInfinity;
        int hitAxis = -1;
        float hitSign = 0f;

        if (!SlabAxis(origin.X, dir.X, min.X, max.X, 0, ref tMin, ref tMax, ref hitAxis, ref hitSign) ||
            !SlabAxis(origin.Y, dir.Y, min.Y, max.Y, 1, ref tMin, ref tMax, ref hitAxis, ref hitSign) ||
            !SlabAxis(origin.Z, dir.Z, min.Z, max.Z, 2, ref tMin, ref tMax, ref hitAxis, ref hitSign))
        {
            hitDistance = 0f;
            hitNormal = default;
            return false;
        }

        if (tMax < 0f || tMin > maxDist)
        {
            hitDistance = 0f;
            hitNormal = default;
            return false;
        }

        if (tMin <= 0f)
        {
            // Origin is inside or on the surface of the volume.
            hitDistance = 0f;
            hitNormal = -dir;
            return true;
        }

        hitDistance = tMin;
        hitNormal = hitAxis switch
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
        float origin,
        float dir,
        float min,
        float max,
        int axis,
        ref float tMin,
        ref float tMax,
        ref int hitAxis,
        ref float hitSign)
    {
        if (MathF.Abs(dir) < 1e-8f)
            return origin >= min && origin <= max;

        float inv = 1f / dir;
        float t1 = (min - origin) * inv;
        float t2 = (max - origin) * inv;
        float sign = -1f;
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

        return tMin <= tMax + 1e-6f;
    }

    private static int FindPriority(ReadOnlySpan<ImpactTargetVolume> targets, in ImpactResolutionResult hit)
    {
        for (int i = 0; i < targets.Length; i++)
        {
            if (targets[i].TargetId == hit.TargetId && targets[i].RegionId == hit.RegionId)
                return targets[i].Priority;
        }
        return 0;
    }

    private static int CompareHits(in ImpactResolutionResult a, int prioA, in ImpactResolutionResult b, int prioB)
    {
        const float distEps = 1e-5f;
        float diff = a.Distance - b.Distance;
        if (MathF.Abs(diff) > distEps)
            return diff < 0f ? -1 : 1;

        int prioCmp = prioB.CompareTo(prioA); // higher priority first
        if (prioCmp != 0)
            return prioCmp;

        int targetCmp = a.TargetId.CompareTo(b.TargetId);
        if (targetCmp != 0)
            return targetCmp;

        return a.RegionId.CompareTo(b.RegionId);
    }

    private static void SortResults(Span<ImpactResolutionResult> span, ReadOnlySpan<ImpactTargetVolume> targets)
    {
        // Insertion sort for tiny hit buffers: zero allocations, strictly stable.
        for (int i = 1; i < span.Length; i++)
        {
            var key = span[i];
            int keyPrio = FindPriority(targets, in key);
            int j = i - 1;
            while (j >= 0 && CompareHits(in key, keyPrio, in span[j], FindPriority(targets, in span[j])) < 0)
            {
                span[j + 1] = span[j];
                j--;
            }
            span[j + 1] = key;
        }
    }
}

/// <summary>
/// Configurable posture/interrupt meter with <see cref="SimulationTime"/> recovery delay, optional
/// vulnerability window tracking, and directional reaction classification.
/// </summary>
public struct PostureMeter
{
    private readonly float _threshold;
    private readonly long _recoveryDelayMicroseconds;
    private readonly float _recoveryPerSecond;
    private readonly long _vulnerabilityDurationMicroseconds;
    private float _buildup;
    private long _lastImpactTimeMicroseconds;
    private long _vulnerabilityRemainingMicroseconds;
    private bool _hasImpact;

    public PostureMeter(float threshold, long recoveryDelayMicroseconds, float recoveryPerSecond)
        : this(threshold, recoveryDelayMicroseconds, recoveryPerSecond, vulnerabilityDurationMicroseconds: 0)
    {
    }

    public PostureMeter(
        float threshold,
        long recoveryDelayMicroseconds,
        float recoveryPerSecond,
        long vulnerabilityDurationMicroseconds)
    {
        if (!float.IsFinite(threshold) || threshold <= 0f)
            throw new ArgumentOutOfRangeException(nameof(threshold));
        ArgumentOutOfRangeException.ThrowIfNegative(recoveryDelayMicroseconds);
        if (!float.IsFinite(recoveryPerSecond) || recoveryPerSecond < 0f)
            throw new ArgumentOutOfRangeException(nameof(recoveryPerSecond));
        ArgumentOutOfRangeException.ThrowIfNegative(vulnerabilityDurationMicroseconds);

        _threshold = threshold;
        _recoveryDelayMicroseconds = recoveryDelayMicroseconds;
        _recoveryPerSecond = recoveryPerSecond;
        _vulnerabilityDurationMicroseconds = vulnerabilityDurationMicroseconds;
        _buildup = 0f;
        _lastImpactTimeMicroseconds = 0;
        _vulnerabilityRemainingMicroseconds = 0;
        _hasImpact = false;
    }

    public readonly float Threshold => _threshold;
    public readonly float CurrentBuildup => _buildup;
    public readonly float BuildupRatio => Math.Clamp(_buildup / _threshold, 0f, 1f);
    public readonly bool IsVulnerable => _vulnerabilityRemainingMicroseconds > 0;
    public readonly long VulnerabilityRemainingMicroseconds => _vulnerabilityRemainingMicroseconds;

    /// <summary>Clears accumulated buildup, impact history, and any active vulnerability window.</summary>
    public void Reset()
    {
        _buildup = 0f;
        _lastImpactTimeMicroseconds = 0;
        _vulnerabilityRemainingMicroseconds = 0;
        _hasImpact = false;
    }

    public ImpactReactionResponse ApplyImpact(
        float postureImpulse,
        Vector3 incomingDirection,
        Vector3 targetForward,
        SimulationTime now)
    {
        if (!float.IsFinite(postureImpulse) || postureImpulse < 0f)
            postureImpulse = 0f;

        var quadrant = ClassifyQuadrant(incomingDirection, targetForward);
        if (_vulnerabilityRemainingMicroseconds > 0)
        {
            // Prevent duplicate posture-break transitions while an active vulnerability window is open.
            return new ImpactReactionResponse(quadrant, PostureBroken: false, BuildupRatio: 1f, AppliedPostureImpulse: 0f);
        }

        _buildup += postureImpulse;
        _lastImpactTimeMicroseconds = now.Microseconds;
        _hasImpact = true;

        bool broken = _buildup >= _threshold;
        if (broken)
        {
            _buildup = 0f;
            _vulnerabilityRemainingMicroseconds = _vulnerabilityDurationMicroseconds;
        }

        return new ImpactReactionResponse(quadrant, broken, broken ? 1f : BuildupRatio, postureImpulse);
    }

    public void StepRecovery(long deltaMicroseconds, SimulationTime now)
    {
        if (deltaMicroseconds <= 0)
            return;

        if (_vulnerabilityRemainingMicroseconds > 0)
        {
            _vulnerabilityRemainingMicroseconds = Math.Max(0, _vulnerabilityRemainingMicroseconds - deltaMicroseconds);
            return;
        }

        if (_buildup <= 0f || !_hasImpact)
            return;

        var sinceImpact = now.Microseconds - _lastImpactTimeMicroseconds;
        if (sinceImpact <= _recoveryDelayMicroseconds)
            return;

        float dt = Math.Min(deltaMicroseconds, sinceImpact - _recoveryDelayMicroseconds) * 1e-6f;
        _buildup = MathF.Max(0f, _buildup - _recoveryPerSecond * dt);
    }

    public static ImpactDirectionQuadrant ClassifyQuadrant(Vector3 incomingDirection, Vector3 targetForward)
    {
        // Incoming vector points FROM attacker TO target; impact comes from -incomingDirection.
        var fromHit = new Vector2(-incomingDirection.X, -incomingDirection.Z);
        var fwd = new Vector2(targetForward.X, targetForward.Z);
        if (fromHit.LengthSquared() < 1e-8f || fwd.LengthSquared() < 1e-8f)
            return ImpactDirectionQuadrant.Front;

        fromHit = Vector2.Normalize(fromHit);
        fwd = Vector2.Normalize(fwd);
        float dot = Vector2.Dot(fwd, fromHit);
        // Right-handed XZ plane: right = (-fwd.Y, fwd.X)
        float cross = fwd.X * fromHit.Y - fwd.Y * fromHit.X;

        if (MathF.Abs(dot) >= MathF.Abs(cross))
            return dot >= 0f ? ImpactDirectionQuadrant.Front : ImpactDirectionQuadrant.Back;
        return cross >= 0f ? ImpactDirectionQuadrant.Right : ImpactDirectionQuadrant.Left;
    }
}
