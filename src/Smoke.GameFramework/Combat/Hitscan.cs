using Smoke.Physics;
using System.Numerics;

namespace Smoke.Combat;

public readonly record struct HitscanResult(Vector3 Direction, Vector3 EndPoint, bool Hit, PhysicsRayHit Contact);

/// <summary>Kind of surface contacted by a localized hitscan or projectile query.</summary>
public enum LocalizedHitKind : byte
{
    None = 0,
    WorldPhysics = 1,
    SkeletalVolume = 2
}

/// <summary>Result of a localized hitscan trace resolving world occluders and skeletal hit volumes together.</summary>
public readonly record struct LocalizedHitscanResult(
    Vector3 Direction,
    Vector3 EndPoint,
    Vector3 Normal,
    float Distance,
    LocalizedHitKind Kind,
    PhysicsRayHit PhysicsContact,
    SkeletalHitResult SkeletalHit)
{
    public bool Hit => Kind != LocalizedHitKind.None;
}

public static class Hitscan
{
    /// <summary>Traces from the muzzle, excluding the firing character.</summary>
    public static HitscanResult Trace(IRaycastSource world, Vector3 muzzle, Vector3 direction,
        Vector3 fallbackDirection, float range, CollisionLayer mask, CharacterController? shooter)
    {
        direction = Vector3.Normalize(direction.LengthSquared() > 1e-8f ? direction : fallbackDirection);
        var hit = world.Raycast(muzzle, direction, range, mask, shooter, out var contact);
        return new(direction, hit ? contact.Position : muzzle + direction * range, hit, contact);
    }

    /// <summary>
    /// Traces from <paramref name="muzzle"/> against world occluders, optional skeletal hitbox sets, and an optional
    /// fallback physics mask (for targets without skeletal hitboxes). World geometry in <paramref name="worldOccluderMask"/>
    /// blocks shots in front of targets without allowing a character's movement capsule to shadow its skeletal hitboxes.
    /// </summary>
    public static LocalizedHitscanResult TraceLocalized(
        IRaycastSource world,
        Vector3 muzzle,
        Vector3 direction,
        Vector3 fallbackDirection,
        float range,
        CollisionLayer worldOccluderMask,
        CharacterController? shooter,
        ReadOnlySpan<SkeletalHitboxSet> targets,
        long excludedTargetId = 0,
        uint hitboxLayerMask = uint.MaxValue,
        int? requiredRegionId = null,
        CollisionLayer fallbackPhysicsMask = CollisionLayer.None)
    {
        ArgumentNullException.ThrowIfNull(world);
        var chosen = direction.LengthSquared() > 1e-8f ? direction : fallbackDirection;
        var lenSq = chosen.LengthSquared();
        if (!float.IsFinite(range) || range <= 0f || !float.IsFinite(lenSq) || lenSq <= 1e-12f)
            return new LocalizedHitscanResult(Vector3.Zero, muzzle, Vector3.Zero, 0f, LocalizedHitKind.None, default, default);

        var unitDir = chosen / MathF.Sqrt(lenSq);

        PhysicsRayHit worldContact = default;
        var hitWorld = worldOccluderMask != CollisionLayer.None &&
            world.Raycast(muzzle, unitDir, range, worldOccluderMask, shooter, out worldContact);
        var effectiveRange = hitWorld ? worldContact.Distance : range;

        SkeletalHitResult skeletalHit = default;
        var hitSkeletal = !targets.IsEmpty &&
            SkeletalHitQuery.TryRaycast(targets, muzzle, unitDir, effectiveRange, out skeletalHit,
                excludedTargetId, hitboxLayerMask, requiredRegionId);

        if (hitSkeletal)
        {
            return new LocalizedHitscanResult(
                unitDir,
                skeletalHit.Position,
                skeletalHit.Normal,
                skeletalHit.Distance,
                LocalizedHitKind.SkeletalVolume,
                default,
                skeletalHit);
        }

        if (fallbackPhysicsMask != CollisionLayer.None &&
            world.Raycast(muzzle, unitDir, effectiveRange, fallbackPhysicsMask, shooter, out var fallbackContact))
        {
            return new LocalizedHitscanResult(
                unitDir,
                fallbackContact.Position,
                fallbackContact.Normal,
                fallbackContact.Distance,
                LocalizedHitKind.WorldPhysics,
                fallbackContact,
                default);
        }

        if (hitWorld)
        {
            return new LocalizedHitscanResult(
                unitDir,
                worldContact.Position,
                worldContact.Normal,
                worldContact.Distance,
                LocalizedHitKind.WorldPhysics,
                worldContact,
                default);
        }

        return new LocalizedHitscanResult(
            unitDir,
            muzzle + unitDir * range,
            Vector3.Zero,
            range,
            LocalizedHitKind.None,
            default,
            default);
    }
}
