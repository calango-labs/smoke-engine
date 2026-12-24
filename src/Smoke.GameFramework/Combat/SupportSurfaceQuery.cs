using Smoke.Extensions;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Combat;

/// <summary>Contact details for a held object resting on rigid horizontal cover.</summary>
public readonly record struct SupportSurfaceContact(
    bool IsBraced,
    Vector3 SupportPoint,
    Vector3 SupportNormal,
    float DistanceMeters,
    bool IsDynamicSupport)
{
    public static SupportSurfaceContact None => default;
}

/// <summary>
/// Allocation-free short-range raycast query that detects rigid horizontal cover beneath or just ahead of a
/// held object (walls, fence rails, logs, stationary vehicle hoods) within bracing distance.
/// </summary>
public static class SupportSurfaceQuery
{
    public const float DefaultMaxDistanceMeters = 0.8f;
    public const float DefaultMinUpNormalDot = 0.70710678f;
    public const float DefaultMaxDynamicSpeedMetersPerSecond = 0.35f;
    public const float DefaultMinSurfaceHeightAboveFeetMeters = 0.45f;
    public const float DefaultMaxSurfaceHeightAboveFeetMeters = 1.75f;
    public const CollisionLayer DefaultSurfaceMask = CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic;

    private const float ProbeLiftMeters = 0.10f;

    public static SupportSurfaceContact TryDetectCover(
        Vector3 origin,
        Vector3 forward,
        float feetY,
        IPhysicsReadView physicsWorld,
        CharacterController? character,
        CollisionLayer surfaceMask = DefaultSurfaceMask,
        float maxDistanceMeters = DefaultMaxDistanceMeters,
        float minUpNormalDot = DefaultMinUpNormalDot,
        float maxDynamicSpeedMetersPerSecond = DefaultMaxDynamicSpeedMetersPerSecond,
        float minSurfaceHeightAboveFeetMeters = DefaultMinSurfaceHeightAboveFeetMeters,
        float maxSurfaceHeightAboveFeetMeters = DefaultMaxSurfaceHeightAboveFeetMeters)
    {
        ArgumentNullException.ThrowIfNull(physicsWorld);
        ArgumentOutOfRangeException.ThrowIfNotFinite(origin);
        ArgumentOutOfRangeException.ThrowIfNotFinite(forward);
        ArgumentOutOfRangeException.ThrowIfNotFinite(feetY);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxDistanceMeters);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(minUpNormalDot);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(maxDynamicSpeedMetersPerSecond);
        ArgumentOutOfRangeException.ThrowIfNotFinite(minSurfaceHeightAboveFeetMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinite(maxSurfaceHeightAboveFeetMeters);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSurfaceHeightAboveFeetMeters, minSurfaceHeightAboveFeetMeters);

        if (surfaceMask == CollisionLayer.None)
            return SupportSurfaceContact.None;

        var maxDistSq = maxDistanceMeters * maxDistanceMeters;
        var maxDynSpeedSq = maxDynamicSpeedMetersPerSecond * maxDynamicSpeedMetersPerSecond;
        var probeStart = origin + Vector3.UnitY * ProbeLiftMeters;
        var downwardRayLength = maxDistanceMeters + ProbeLiftMeters;

        if (physicsWorld.Raycast(probeStart, -Vector3.UnitY, downwardRayLength, surfaceMask, character, out var directHit) &&
            TryValidateBraceHit(in directHit, origin, feetY, physicsWorld, maxDistSq, minUpNormalDot,
                maxDynSpeedSq, minSurfaceHeightAboveFeetMeters, maxSurfaceHeightAboveFeetMeters, out var contact))
        {
            return contact;
        }

        var horizForward = new Vector3(forward.X, 0f, forward.Z);
        var horizLenSq = horizForward.LengthSquared();
        if (horizLenSq <= 1e-6f)
            return SupportSurfaceContact.None;

        var forwardUnit = horizForward / MathF.Sqrt(horizLenSq);
        var forwardOffset = maxDistanceMeters * 0.45f;
        if (physicsWorld.Raycast(probeStart, forwardUnit, forwardOffset, surfaceMask, character, out _))
            return SupportSurfaceContact.None;

        var forwardOrigin = probeStart + forwardUnit * forwardOffset;
        if (physicsWorld.Raycast(forwardOrigin, -Vector3.UnitY, downwardRayLength, surfaceMask, character, out var forwardHit) &&
            TryValidateBraceHit(in forwardHit, origin, feetY, physicsWorld, maxDistSq, minUpNormalDot,
                maxDynSpeedSq, minSurfaceHeightAboveFeetMeters, maxSurfaceHeightAboveFeetMeters, out contact))
        {
            return contact;
        }

        return SupportSurfaceContact.None;
    }

    private static bool TryValidateBraceHit(
        in PhysicsRayHit hit,
        Vector3 origin,
        float feetY,
        IPhysicsReadView physicsWorld,
        float maxDistanceSq,
        float minUpNormalDot,
        float maxDynamicSpeedSq,
        float minSurfaceHeightAboveFeetMeters,
        float maxSurfaceHeightAboveFeetMeters,
        out SupportSurfaceContact contact)
    {
        if (hit.Normal.Y < minUpNormalDot)
        {
            contact = default;
            return false;
        }

        var distanceSq = Vector3.DistanceSquared(origin, hit.Position);
        if (distanceSq > maxDistanceSq)
        {
            contact = default;
            return false;
        }

        var heightAboveFeet = hit.Position.Y - feetY;
        if (heightAboveFeet < minSurfaceHeightAboveFeetMeters || heightAboveFeet > maxSurfaceHeightAboveFeetMeters)
        {
            contact = default;
            return false;
        }

        var isDynamic = hit.Body is not null;
        if (hit.Body is { } body)
        {
            var bodyState = physicsWorld.GetBodyState(body);
            if (bodyState.LinearVelocity.LengthSquared() > maxDynamicSpeedSq)
            {
                contact = default;
                return false;
            }
        }

        contact = new SupportSurfaceContact(
            IsBraced: true,
            SupportPoint: hit.Position,
            SupportNormal: hit.Normal,
            DistanceMeters: MathF.Sqrt(distanceSq),
            IsDynamicSupport: isDynamic);
        return true;
    }
}
