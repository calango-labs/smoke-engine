using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Physics;

/// <summary>Snapshot of roof cover, wall distances, and opening ratio around an acoustic origin.</summary>
public readonly record struct InteriorAcousticProbe(
    bool IsCovered,
    float CeilingDistanceMeters,
    float AverageWallDistanceMeters,
    int WallHitCount,
    float Confinement01,
    float OpenRatio01)
{
    public bool IsLargeConcreteHall =>
        IsCovered && WallHitCount >= 4 && (CeilingDistanceMeters >= 4.2f || AverageWallDistanceMeters >= 5.5f);

    public float ReflectionPressureGain => 1f + 0.45f * Confinement01;

    public float OpeningLeakFactor01 =>
        IsCovered ? Math.Clamp(0.25f + 0.75f * OpenRatio01, 0.25f, 1f) : 1f;
}

/// <summary>Samples physical obstruction and enclosure geometry between an audio listener and source.</summary>
public static class SpatialAudioOcclusion
{
    private const int HorizontalProbeCount = 8;
    private static readonly Vector3[] s_horizontalProbeDirections =
    [
        new(1f, 0f, 0f),
        new(0.70710677f, 0f, 0.70710677f),
        new(0f, 0f, 1f),
        new(-0.70710677f, 0f, 0.70710677f),
        new(-1f, 0f, 0f),
        new(-0.70710677f, 0f, -0.70710677f),
        new(0f, 0f, -1f),
        new(0.70710677f, 0f, -0.70710677f)
    ];

    public static float Evaluate(IRaycastSource? physicsWorld, Vector3 listenerPosition, Vector3 sourcePosition, float nearDistance, float sourceMargin, float blockedAmount)
    {
        if (physicsWorld is null)
            return 0f;
        var toSource = sourcePosition - listenerPosition;
        var dist = toSource.Length();
        if (dist <= nearDistance)
            return 0f;
        var dir = toSource / dist;
        return physicsWorld.Raycast(listenerPosition, dir, dist - sourceMargin, out _) ? blockedAmount : 0f;
    }

    /// <summary>
    /// Evaluates static occlusion along the direct line of sight and probes adjacent lateral openings
    /// so sound leaks through open doorways or windows with reduced muffling.
    /// </summary>
    public static float EvaluateWithOpenings(
        IRaycastSource? physicsWorld,
        Vector3 listenerPosition,
        Vector3 sourcePosition,
        float nearDistance,
        float sourceMargin,
        float blockedAmount,
        float portalProbeOffsetMeters = 1.1f)
    {
        if (physicsWorld is null)
            return 0f;

        var toSource = sourcePosition - listenerPosition;
        var dist = toSource.Length();
        if (dist <= nearDistance)
            return 0f;

        var rayDist = dist - sourceMargin;
        if (rayDist <= 0.05f)
            return 0f;

        var dir = toSource / dist;
        if (!physicsWorld.Raycast(listenerPosition, dir, rayDist, out var directHit))
            return 0f;

        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(portalProbeOffsetMeters);
        const CollisionLayer DefaultMask = CollisionLayer.All & ~CollisionLayer.Character & ~CollisionLayer.Trigger;
        if (HasLateralOpeningBypass(physicsWorld, listenerPosition, sourcePosition, dir, directHit.Distance, directHit.Position, portalProbeOffsetMeters, sourceMargin, DefaultMask))
            return blockedAmount * 0.45f;

        return blockedAmount;
    }

    /// <summary>
    /// Returns true when either horizontal side around the line between <paramref name="origin"/> and
    /// <paramref name="target"/> has a clear two-segment acoustic path around an adjacent opening.
    /// </summary>
    public static bool HasLateralOpeningBypass(
        IRaycastSource physicsWorld,
        Vector3 origin,
        Vector3 target,
        Vector3 unitDir,
        float hitDistance,
        Vector3 hitPosition,
        float portalProbeOffsetMeters,
        float targetMargin,
        CollisionLayer occlusionMask)
    {
        ArgumentNullException.ThrowIfNull(physicsWorld);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(portalProbeOffsetMeters);

        var toTarget = target - origin;
        var horiz = new Vector3(toTarget.X, 0f, toTarget.Z);
        var horizLenSq = horiz.LengthSquared();
        if (horizLenSq <= 1e-4f)
            return false;

        var perp = new Vector3(-horiz.Z, 0f, horiz.X) / MathF.Sqrt(horizLenSq);
        var sideOffset = perp * portalProbeOffsetMeters;
        return HasSideBypass(physicsWorld, origin, target, unitDir, hitDistance, hitPosition, sideOffset, targetMargin, occlusionMask) ||
               HasSideBypass(physicsWorld, origin, target, unitDir, hitDistance, hitPosition, -sideOffset, targetMargin, occlusionMask);
    }

    /// <summary>True when static world geometry sits within <paramref name="probeMeters"/> straight above the listener.</summary>
    public static bool IsCovered(IRaycastSource? physicsWorld, Vector3 listenerPosition, float probeMeters) =>
        physicsWorld is not null &&
        physicsWorld.Raycast(listenerPosition, Vector3.UnitY, probeMeters, CollisionLayer.WorldStatic, out _);

    /// <summary>
    /// Probes ceiling height and 8 horizontal static-geometry rays around <paramref name="origin"/>
    /// to quantify interior confinement, open-portal ratio, and room vs. hall geometry without heap allocations.
    /// </summary>
    public static InteriorAcousticProbe SampleInteriorConfinement(
        IRaycastSource? physicsWorld,
        Vector3 origin,
        float ceilingProbeMeters = 8f,
        float wallProbeMeters = 14f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(origin);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(ceilingProbeMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(wallProbeMeters);

        if (physicsWorld is null)
            return new InteriorAcousticProbe(false, ceilingProbeMeters, wallProbeMeters, 0, 0f, 1f);

        var isCovered = physicsWorld.Raycast(origin, Vector3.UnitY, ceilingProbeMeters, CollisionLayer.WorldStatic, out var ceilingHit);
        var ceilingDist = isCovered ? ceilingHit.Distance : ceilingProbeMeters;

        var wallHits = 0;
        var hitDistSum = 0f;
        var directions = s_horizontalProbeDirections;
        for (var i = 0; i < directions.Length; i++)
        {
            if (physicsWorld.Raycast(origin, directions[i], wallProbeMeters, CollisionLayer.WorldStatic, out var wallHit))
            {
                wallHits++;
                hitDistSum += wallHit.Distance;
            }
        }

        var openRatio = (HorizontalProbeCount - wallHits) / (float)HorizontalProbeCount;
        var avgWallDist = wallHits > 0 ? hitDistSum / wallHits : wallProbeMeters;
        var closeness = wallHits > 0 ? Math.Clamp(1f - (avgWallDist / wallProbeMeters), 0f, 1f) : 0f;
        var wallCoverage = wallHits / (float)HorizontalProbeCount;
        var confinement01 = isCovered
            ? Math.Clamp(0.45f + 0.35f * wallCoverage + 0.20f * closeness, 0f, 1f)
            : Math.Clamp(0.30f * wallCoverage * closeness, 0f, 0.35f);

        return new InteriorAcousticProbe(
            isCovered,
            ceilingDist,
            avgWallDist,
            wallHits,
            confinement01,
            openRatio);
    }

    private static bool HasSideBypass(
        IRaycastSource physicsWorld,
        Vector3 origin,
        Vector3 target,
        Vector3 unitDir,
        float hitDistance,
        Vector3 hitPosition,
        Vector3 sideOffset,
        float targetMargin,
        CollisionLayer occlusionMask)
    {
        if (hitDistance > 0.25f)
        {
            var portalNearWall = hitPosition - unitDir * 0.15f + sideOffset;
            if (IsSegmentClear(physicsWorld, origin, portalNearWall, 0.05f, occlusionMask) &&
                IsSegmentClear(physicsWorld, portalNearWall, target, targetMargin, occlusionMask))
            {
                return true;
            }
        }

        var originSide = origin + sideOffset;
        if (IsSegmentClear(physicsWorld, origin, originSide, 0.05f, occlusionMask) &&
            IsSegmentClear(physicsWorld, originSide, target, targetMargin, occlusionMask))
        {
            return true;
        }

        var targetSide = target + sideOffset;
        return IsSegmentClear(physicsWorld, origin, targetSide, targetMargin, occlusionMask) &&
               IsSegmentClear(physicsWorld, targetSide, target, 0.05f, occlusionMask);
    }

    private static bool IsSegmentClear(
        IRaycastSource physicsWorld,
        Vector3 start,
        Vector3 end,
        float endMargin,
        CollisionLayer occlusionMask)
    {
        var delta = end - start;
        var dist = delta.Length();
        var maxDist = dist - endMargin;
        if (maxDist <= 0.05f)
            return true;
        return !physicsWorld.Raycast(start, delta / dist, maxDist, occlusionMask, out _);
    }
}
