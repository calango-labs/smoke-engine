using Smoke.Physics;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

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
    /// blocks shots in front of targets. Keep movement proxies out of that mask. When using character
    /// fallback, assign each <see cref="SkeletalHitboxSet.MovementProxy"/> so its capsule is skipped during
    /// candidate selection when <paramref name="world"/> implements <see cref="IFilteredRaycastSource"/> (such as
    /// <see cref="PhysicsWorld"/>).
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
            skeletalHit = skeletalHit with { Fraction = Math.Clamp(skeletalHit.Distance / range, 0f, 1f) };

        var fallbackRange = hitSkeletal ? skeletalHit.Distance : effectiveRange;
        if (fallbackRange > 0f && fallbackPhysicsMask != CollisionLayer.None &&
            TryFallbackRaycast(world, muzzle, unitDir, fallbackRange, fallbackPhysicsMask, shooter, targets, out var fallbackContact) &&
            (!hitSkeletal || fallbackContact.Distance < skeletalHit.Distance))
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

    private static bool TryFallbackRaycast(
        IRaycastSource world,
        Vector3 muzzle,
        Vector3 unitDir,
        float fallbackRange,
        CollisionLayer fallbackPhysicsMask,
        CharacterController? shooter,
        ReadOnlySpan<SkeletalHitboxSet> targets,
        out PhysicsRayHit contact)
    {
        if (world is IFilteredRaycastSource filteredWorld && !targets.IsEmpty)
        {
            InlineCharacter16 inlineProxies = default;
            CharacterController?[]? rentedProxies = null;
            var count = 0;

            try
            {
                for (var i = 0; i < targets.Length; i++)
                {
                    var proxy = targets[i]?.MovementProxy;
                    if (proxy is null)
                        continue;

                    if (rentedProxies is null)
                    {
                        if (count < InlineCharacter16.Length)
                        {
                            inlineProxies[count++] = proxy;
                            continue;
                        }

                        rentedProxies = ArrayPool<CharacterController?>.Shared.Rent(Math.Max(32, targets.Length));
                        for (var j = 0; j < count; j++)
                            rentedProxies[j] = inlineProxies[j];
                    }
                    else if (count == rentedProxies.Length)
                    {
                        var grown = ArrayPool<CharacterController?>.Shared.Rent(rentedProxies.Length * 2);
                        Array.Copy(rentedProxies, grown, count);
                        ArrayPool<CharacterController?>.Shared.Return(rentedProxies, clearArray: true);
                        rentedProxies = grown;
                    }

                    rentedProxies[count++] = proxy;
                }

                ReadOnlySpan<CharacterController?> ignoredSpan = rentedProxies is not null
                    ? rentedProxies.AsSpan(0, count)
                    : ((ReadOnlySpan<CharacterController?>)inlineProxies)[..count];

                if (!filteredWorld.Raycast(muzzle, unitDir, fallbackRange, fallbackPhysicsMask, shooter, ignoredSpan, out contact))
                    return false;

                return !IsMovementProxy(contact.Character, targets);
            }
            finally
            {
                if (rentedProxies is not null)
                    ArrayPool<CharacterController?>.Shared.Return(rentedProxies, clearArray: true);
            }
        }

        if (!world.Raycast(muzzle, unitDir, fallbackRange, fallbackPhysicsMask, shooter, out contact))
            return false;

        return !IsMovementProxy(contact.Character, targets);
    }

    [InlineArray(Length)]
    private struct InlineCharacter16
    {
        public const int Length = 16;
        private CharacterController? _element0;
    }

    private static bool IsMovementProxy(CharacterController? character, ReadOnlySpan<SkeletalHitboxSet> targets)
    {
        if (character is null) return false;
        foreach (var target in targets)
            if (ReferenceEquals(target?.MovementProxy, character))
                return true;
        return false;
    }
}
