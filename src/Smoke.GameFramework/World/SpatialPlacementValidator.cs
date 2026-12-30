using System.Numerics;
using Smoke.Extensions;

namespace Smoke.World;

/// <summary>Reason why a candidate 3D spatial placement was rejected.</summary>
public enum SpatialPlacementFailureReason : byte
{
    None = 0,
    InvalidPose = 1,
    InsufficientSupport = 2,
    ExcessiveSlope = 3,
    UnevenSupport = 4,
    BlockedOverlap = 5
}

/// <summary>Consumer-supplied thresholds for validating a 3D station or object placement.</summary>
public readonly record struct SpatialPlacementRules(
    float MaxSlopeRadians = 0.5235988f, // 30 degrees
    float MinSupportRatio = 0.8f,
    float MaxSupportHeightDeltaMeters = 0.35f,
    float ClearanceMarginMeters = 0.05f,
    bool SnapToSurface = true);

/// <summary>Samples ground height and surface normal below a world-space support point.</summary>
public delegate bool TrySamplePlacementGround(
    Vector3 worldPoint,
    ulong selfExclusionId,
    out float groundY,
    out Vector3 surfaceNormal);

/// <summary>Tests whether an oriented 3D clearance volume overlaps any blocking geometry other than <paramref name="selfExclusionId"/>.</summary>
public delegate bool HasPlacementOverlap(
    Vector3 center,
    Vector3 halfExtents,
    Quaternion rotation,
    ulong selfExclusionId);

/// <summary>Read-only result of validating a candidate 3D placement without mutating the scene.</summary>
public readonly record struct SpatialPlacementResult(
    bool IsValid,
    SpatialPlacementFailureReason FailureReason,
    Vector3 ResolvedPosition,
    Quaternion ResolvedRotation,
    float SupportRatio,
    float MaxObservedSlopeRadians);

/// <summary>
/// Allocation-free 3D spatial placement validator that checks footprint support area, surface slope,
/// height unevenness, optional surface snapping, and clearance overlap with explicit self-exclusion
/// without mutating scene state.
/// </summary>
public static class SpatialPlacementValidator
{
    private const float BoundaryEpsilon = 1e-5f;

    public static SpatialPlacementResult Validate(
        Vector3 candidatePosition,
        Quaternion candidateRotation,
        Vector3 halfExtents,
        in SpatialPlacementRules rules,
        TrySamplePlacementGround trySampleGround,
        HasPlacementOverlap? hasOverlap = null,
        ulong selfExclusionId = 0)
    {
        ArgumentNullException.ThrowIfNull(trySampleGround);

        if (!IsFinite(candidatePosition) || !IsFinite(halfExtents) ||
            halfExtents.X <= 0f || halfExtents.Y <= 0f || halfExtents.Z <= 0f ||
            !float.IsFinite(candidateRotation.X) || !float.IsFinite(candidateRotation.Y) ||
            !float.IsFinite(candidateRotation.Z) || !float.IsFinite(candidateRotation.W) ||
            candidateRotation.LengthSquared() < 1e-12f)
        {
            return new SpatialPlacementResult(false, SpatialPlacementFailureReason.InvalidPose, candidatePosition, Quaternion.Identity, 0f, 0f);
        }

        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(rules.MaxSlopeRadians);
        ArgumentOutOfRangeException.ThrowIfNotFinite(rules.MinSupportRatio);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(rules.MaxSupportHeightDeltaMeters);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(rules.ClearanceMarginMeters);

        var rotation = Quaternion.Normalize(candidateRotation);

        // 5-point footprint: center + 4 rotated base corners in local XZ at local bottom (-halfExtents.Y).
        Span<Vector3> localOffsets =
        [
            new(0f, -halfExtents.Y, 0f),
            new(-halfExtents.X, -halfExtents.Y, -halfExtents.Z),
            new(halfExtents.X, -halfExtents.Y, -halfExtents.Z),
            new(halfExtents.X, -halfExtents.Y, halfExtents.Z),
            new(-halfExtents.X, -halfExtents.Y, halfExtents.Z)
        ];

        var supportedCount = 0;
        var minGroundY = float.PositiveInfinity;
        var maxGroundY = float.NegativeInfinity;
        var sumGroundY = 0f;
        var maxSlope = 0f;

        for (var i = 0; i < localOffsets.Length; i++)
        {
            var worldPt = candidatePosition + Vector3.Transform(localOffsets[i], rotation);
            if (!trySampleGround(worldPt, selfExclusionId, out var groundY, out var normal))
                continue;

            if (!float.IsFinite(groundY) || !IsFinite(normal) || normal.LengthSquared() < 1e-8f)
                continue;

            normal = Vector3.Normalize(normal);
            var slope = MathF.Acos(Math.Clamp(normal.Y, -1f, 1f));
            if (slope > maxSlope)
                maxSlope = slope;

            supportedCount++;
            sumGroundY += groundY;
            if (groundY < minGroundY)
                minGroundY = groundY;
            if (groundY > maxGroundY)
                maxGroundY = groundY;
        }

        var supportRatio = supportedCount / (float)localOffsets.Length;
        if (supportRatio + BoundaryEpsilon < rules.MinSupportRatio || supportedCount == 0)
        {
            return new SpatialPlacementResult(
                false,
                SpatialPlacementFailureReason.InsufficientSupport,
                candidatePosition,
                rotation,
                supportRatio,
                maxSlope);
        }

        if (maxSlope > rules.MaxSlopeRadians + BoundaryEpsilon)
        {
            return new SpatialPlacementResult(
                false,
                SpatialPlacementFailureReason.ExcessiveSlope,
                candidatePosition,
                rotation,
                supportRatio,
                maxSlope);
        }

        if (maxGroundY - minGroundY > rules.MaxSupportHeightDeltaMeters + BoundaryEpsilon)
        {
            return new SpatialPlacementResult(
                false,
                SpatialPlacementFailureReason.UnevenSupport,
                candidatePosition,
                rotation,
                supportRatio,
                maxSlope);
        }

        var resolvedPosition = rules.SnapToSurface
            ? new Vector3(candidatePosition.X, (sumGroundY / supportedCount) + halfExtents.Y, candidatePosition.Z)
            : candidatePosition;

        if (hasOverlap is not null)
        {
            var expanded = halfExtents + new Vector3(rules.ClearanceMarginMeters);
            if (hasOverlap(resolvedPosition, expanded, rotation, selfExclusionId))
            {
                return new SpatialPlacementResult(
                    false,
                    SpatialPlacementFailureReason.BlockedOverlap,
                    resolvedPosition,
                    rotation,
                    supportRatio,
                    maxSlope);
            }
        }

        return new SpatialPlacementResult(
            true,
            SpatialPlacementFailureReason.None,
            resolvedPosition,
            rotation,
            supportRatio,
            maxSlope);
    }

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
