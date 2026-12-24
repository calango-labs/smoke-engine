using Smoke.Extensions;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Combat;

/// <summary>Contact details for a weapon barrel/fore-end resting on rigid horizontal cover.</summary>
public readonly record struct WeaponBraceContact(
    bool IsBraced,
    Vector3 SupportPoint,
    Vector3 SupportNormal,
    float DistanceMeters,
    bool IsDynamicSupport)
{
    public static WeaponBraceContact None => default;
}

/// <summary>Recoil, sway, bloom, and muscular fatigue attenuation multipliers produced by <see cref="WeaponBracingController"/>.</summary>
public readonly record struct WeaponBraceState(
    bool IsBraced,
    float VerticalRecoilMultiplier,
    float HorizontalRecoilMultiplier,
    float BreathSwayMultiplier,
    float FatigueAttenuation,
    float BloomMultiplier,
    WeaponBraceContact Contact)
{
    public static WeaponBraceState Unbraced => new(
        IsBraced: false,
        VerticalRecoilMultiplier: 1f,
        HorizontalRecoilMultiplier: 1f,
        BreathSwayMultiplier: 1f,
        FatigueAttenuation: 0f,
        BloomMultiplier: 1f,
        Contact: WeaponBraceContact.None);
}

/// <summary>
/// Allocation-free short-range raycast query that detects rigid horizontal cover beneath or just ahead of a
/// weapon barrel (walls, fence rails, logs, stationary vehicle hoods) within bracing distance.
/// </summary>
public static class WeaponBraceQuery
{
    public const float DefaultMaxDistanceMeters = 0.8f;
    public const float DefaultMinUpNormalDot = 0.70710678f;
    public const float DefaultMaxDynamicSpeedMetersPerSecond = 0.35f;
    public const float DefaultMinSurfaceHeightAboveFeetMeters = 0.45f;
    public const float DefaultMaxSurfaceHeightAboveFeetMeters = 1.75f;
    public const CollisionLayer DefaultSurfaceMask = CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic;

    private const float ProbeLiftMeters = 0.10f;

    public static WeaponBraceContact TryDetectCover(
        Vector3 muzzlePosition,
        Vector3 aimForward,
        float shooterFeetY,
        IPhysicsReadView physicsWorld,
        CharacterController? shooter,
        CollisionLayer surfaceMask = DefaultSurfaceMask,
        float maxDistanceMeters = DefaultMaxDistanceMeters,
        float minUpNormalDot = DefaultMinUpNormalDot,
        float maxDynamicSpeedMetersPerSecond = DefaultMaxDynamicSpeedMetersPerSecond,
        float minSurfaceHeightAboveFeetMeters = DefaultMinSurfaceHeightAboveFeetMeters,
        float maxSurfaceHeightAboveFeetMeters = DefaultMaxSurfaceHeightAboveFeetMeters)
    {
        ArgumentNullException.ThrowIfNull(physicsWorld);
        ArgumentOutOfRangeException.ThrowIfNotFinite(muzzlePosition);
        ArgumentOutOfRangeException.ThrowIfNotFinite(aimForward);
        ArgumentOutOfRangeException.ThrowIfNotFinite(shooterFeetY);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxDistanceMeters);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(minUpNormalDot);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(maxDynamicSpeedMetersPerSecond);
        ArgumentOutOfRangeException.ThrowIfNotFinite(minSurfaceHeightAboveFeetMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinite(maxSurfaceHeightAboveFeetMeters);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSurfaceHeightAboveFeetMeters, minSurfaceHeightAboveFeetMeters);

        if (surfaceMask == CollisionLayer.None)
            return WeaponBraceContact.None;

        var maxDistSq = maxDistanceMeters * maxDistanceMeters;
        var maxDynSpeedSq = maxDynamicSpeedMetersPerSecond * maxDynamicSpeedMetersPerSecond;
        var probeStart = muzzlePosition + Vector3.UnitY * ProbeLiftMeters;
        var downwardRayLength = maxDistanceMeters + ProbeLiftMeters;

        if (physicsWorld.Raycast(probeStart, -Vector3.UnitY, downwardRayLength, surfaceMask, shooter, out var directHit) &&
            TryValidateBraceHit(in directHit, muzzlePosition, shooterFeetY, physicsWorld, maxDistSq, minUpNormalDot,
                maxDynSpeedSq, minSurfaceHeightAboveFeetMeters, maxSurfaceHeightAboveFeetMeters, out var contact))
        {
            return contact;
        }

        var horizForward = new Vector3(aimForward.X, 0f, aimForward.Z);
        var horizLenSq = horizForward.LengthSquared();
        if (horizLenSq <= 1e-6f)
            return WeaponBraceContact.None;

        var forwardUnit = horizForward / MathF.Sqrt(horizLenSq);
        var forwardOffset = maxDistanceMeters * 0.45f;
        if (physicsWorld.Raycast(probeStart, forwardUnit, forwardOffset, surfaceMask, shooter, out _))
            return WeaponBraceContact.None;

        var forwardOrigin = probeStart + forwardUnit * forwardOffset;
        if (physicsWorld.Raycast(forwardOrigin, -Vector3.UnitY, downwardRayLength, surfaceMask, shooter, out var forwardHit) &&
            TryValidateBraceHit(in forwardHit, muzzlePosition, shooterFeetY, physicsWorld, maxDistSq, minUpNormalDot,
                maxDynSpeedSq, minSurfaceHeightAboveFeetMeters, maxSurfaceHeightAboveFeetMeters, out contact))
        {
            return contact;
        }

        return WeaponBraceContact.None;
    }

    private static bool TryValidateBraceHit(
        in PhysicsRayHit hit,
        Vector3 muzzlePosition,
        float shooterFeetY,
        IPhysicsReadView physicsWorld,
        float maxDistanceSq,
        float minUpNormalDot,
        float maxDynamicSpeedSq,
        float minSurfaceHeightAboveFeetMeters,
        float maxSurfaceHeightAboveFeetMeters,
        out WeaponBraceContact contact)
    {
        if (hit.Normal.Y < minUpNormalDot)
        {
            contact = default;
            return false;
        }

        var distanceSq = Vector3.DistanceSquared(muzzlePosition, hit.Position);
        if (distanceSq > maxDistanceSq)
        {
            contact = default;
            return false;
        }

        var heightAboveFeet = hit.Position.Y - shooterFeetY;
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

        contact = new WeaponBraceContact(
            IsBraced: true,
            SupportPoint: hit.Position,
            SupportNormal: hit.Normal,
            DistanceMeters: MathF.Sqrt(distanceSq),
            IsDynamicSupport: isDynamic);
        return true;
    }
}

/// <summary>
/// Allocation-free state tracker that applies recoil, breath sway, bloom, and extended-aim fatigue attenuation
/// when a firearm is braced against rigid horizontal cover.
/// </summary>
public struct WeaponBracingController
{
    public const float BracedVerticalRecoilMultiplier = 0.35f;
    public const float BracedHorizontalRecoilMultiplier = 0.55f;
    public const float BracedBreathSwayMultiplier = 0.08f;
    public const float BracedBloomMultiplier = 0.45f;
    public const float FatigueAttenuationRampSeconds = 3.0f;
    public const float FatigueAttenuationDecayPerSecond = 1.2f;

    public bool IsBraced { get; private set; }
    public float BracedDurationSeconds { get; private set; }
    public float FatigueAttenuation { get; private set; }
    public WeaponBraceContact LastContact { get; private set; }

    public WeaponBraceState Step(bool canBrace, in WeaponBraceContact contact, float deltaSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);

        if (canBrace && contact.IsBraced)
        {
            IsBraced = true;
            LastContact = contact;
            BracedDurationSeconds += deltaSeconds;
            FatigueAttenuation = Math.Clamp(
                FatigueAttenuation + deltaSeconds / FatigueAttenuationRampSeconds,
                0f,
                1f);
            return new WeaponBraceState(
                IsBraced: true,
                VerticalRecoilMultiplier: BracedVerticalRecoilMultiplier,
                HorizontalRecoilMultiplier: BracedHorizontalRecoilMultiplier,
                BreathSwayMultiplier: BracedBreathSwayMultiplier,
                FatigueAttenuation: FatigueAttenuation,
                BloomMultiplier: BracedBloomMultiplier,
                Contact: contact);
        }

        IsBraced = false;
        BracedDurationSeconds = 0f;
        LastContact = WeaponBraceContact.None;
        FatigueAttenuation = MathF.Max(0f, FatigueAttenuation - deltaSeconds * FatigueAttenuationDecayPerSecond);
        return new WeaponBraceState(
            IsBraced: false,
            VerticalRecoilMultiplier: 1f,
            HorizontalRecoilMultiplier: 1f,
            BreathSwayMultiplier: 1f,
            FatigueAttenuation: FatigueAttenuation,
            BloomMultiplier: 1f,
            Contact: WeaponBraceContact.None);
    }

    public void Reset()
    {
        IsBraced = false;
        BracedDurationSeconds = 0f;
        FatigueAttenuation = 0f;
        LastContact = WeaponBraceContact.None;
    }
}
