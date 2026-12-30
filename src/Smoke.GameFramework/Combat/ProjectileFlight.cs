using Smoke.Physics;
using System.Numerics;

namespace Smoke.Combat;

/// <summary>Impact summary produced by <see cref="ProjectileFlight.StepLocalized"/>.</summary>
public readonly record struct LocalizedProjectileImpact(
    Vector3 Position,
    Vector3 Normal,
    LocalizedHitKind Kind,
    PhysicsRayHit PhysicsContact,
    SkeletalHitResult SkeletalHit);

/// <summary>A swept parabolic flight. Advance on the simulation clock or use a copy to predict the impact.</summary>
public struct ProjectileFlight(Vector3 origin, Vector3 velocity, float gravity,
    float duration, float groundY, float elapsed = 0f)
{
    public const float PredictionStepSeconds = 1f / 60f;
    public readonly Vector3 Origin = origin;
    public readonly Vector3 InitialVelocity = velocity;
    public readonly float Gravity = gravity;
    public readonly float Duration = duration;
    public readonly float GroundY = groundY;
    public float Elapsed { get; private set; } = elapsed;
    public readonly Vector3 Position => Sample(Elapsed);
    public readonly bool IsInFlight => float.IsFinite(Duration) && Elapsed >= 0f && Elapsed < Duration;

    public readonly Vector3 Sample(float seconds) => ParabolicArc.Sample(Origin, InitialVelocity, seconds, Gravity);

    /// <summary>Returns true once, on the step that contacts a collider or reaches the flight limit.</summary>
    public bool Step(float seconds, IRaycastSource? world, CharacterController? thrower, CollisionLayer mask,
        out Vector3 impact)
    {
        impact = default;
        if (!IsInFlight || !float.IsFinite(seconds) || seconds <= 0f)
            return false;

        var start = Position;
        var next = MathF.Min(Elapsed + seconds, Duration);
        if (next <= Elapsed)
            return false;
        Elapsed = next;
        var end = Position;
        var delta = end - start;
        var distance = delta.Length();
        if (world is not null && distance > 1e-4f && world.Raycast(start, delta, distance, mask, thrower, out var hit))
        {
            Elapsed = Duration;
            impact = hit.Position;
            return true;
        }
        if (IsInFlight)
            return false;

        if (end.Y <= GroundY + 1e-3f)
            end.Y = GroundY;
        impact = end;
        return true;
    }

    /// <summary>
    /// Advances the projectile along its step segment with continuous detection against world occluders
    /// and skeletal hit volumes so fast projectiles do not tunnel through targets.
    /// </summary>
    public bool StepLocalized(
        float seconds,
        IRaycastSource? world,
        CharacterController? thrower,
        CollisionLayer worldOccluderMask,
        ReadOnlySpan<SkeletalHitboxSet> targets,
        out LocalizedProjectileImpact impact,
        long excludedTargetId = 0,
        float sweepRadius = 0f,
        uint hitboxLayerMask = uint.MaxValue)
    {
        impact = default;
        if (!IsInFlight || !float.IsFinite(seconds) || seconds <= 0f)
            return false;
        if (!float.IsFinite(sweepRadius) || sweepRadius < 0f)
            sweepRadius = 0f;

        var start = Position;
        var next = MathF.Min(Elapsed + seconds, Duration);
        if (next <= Elapsed)
            return false;
        var end = Sample(next);
        var delta = end - start;
        var distance = delta.Length();
        var useSphereSweep = sweepRadius > 1e-5f;

        if (useSphereSweep)
        {
            PhysicsRayHit worldHit = default;
            var hitWorld = false;
            if (world is not null && worldOccluderMask != CollisionLayer.None)
            {
                if (world is not ISphereSweepSource sweepSource)
                    throw new NotSupportedException("Positive sweepRadius with a non-empty worldOccluderMask requires an ISphereSweepSource such as PhysicsWorld.");

                hitWorld = sweepSource.SweepSphere(start, sweepRadius, delta, worldOccluderMask, thrower, out worldHit);
            }

            if (hitWorld && worldHit.Distance <= 0f)
            {
                Elapsed = Duration;
                impact = new LocalizedProjectileImpact(
                    worldHit.Position, worldHit.Normal, LocalizedHitKind.WorldPhysics, worldHit, default);
                return true;
            }

            var effectiveDistance = hitWorld ? worldHit.Distance : distance;
            if (!targets.IsEmpty)
            {
                var cappedEnd = distance > 1e-6f ? start + (delta / distance) * effectiveDistance : start;
                Span<SkeletalHitResult> closest = stackalloc SkeletalHitResult[1];
                if (SkeletalHitQuery.SweepSphere(targets, start, cappedEnd, sweepRadius, closest, out _,
                    deduplicateByTarget: true, excludedTargetId, hitboxLayerMask) > 0 &&
                    (!hitWorld || closest[0].Distance <= worldHit.Distance))
                {
                    var hit = closest[0];
                    if (distance > 1e-6f)
                        hit = hit with { Fraction = Math.Clamp(hit.Distance / distance, 0f, 1f) };
                    Elapsed = Duration;
                    impact = new LocalizedProjectileImpact(
                        hit.Position, hit.Normal, LocalizedHitKind.SkeletalVolume, default, hit);
                    return true;
                }
            }

            if (hitWorld)
            {
                Elapsed = Duration;
                impact = new LocalizedProjectileImpact(
                    worldHit.Position, worldHit.Normal, LocalizedHitKind.WorldPhysics, worldHit, default);
                return true;
            }
        }
        else if (distance > 1e-6f)
        {
            PhysicsRayHit worldHit = default;
            var hitWorld = world is not null && worldOccluderMask != CollisionLayer.None &&
                world.Raycast(start, delta, distance, worldOccluderMask, thrower, out worldHit);
            var effectiveDistance = hitWorld ? worldHit.Distance : distance;

            if (!targets.IsEmpty &&
                SkeletalHitQuery.TryRaycast(targets, start, delta, effectiveDistance, out var skeletalHit,
                    excludedTargetId, hitboxLayerMask))
            {
                skeletalHit = skeletalHit with { Fraction = Math.Clamp(skeletalHit.Distance / distance, 0f, 1f) };
                Elapsed = Duration;
                impact = new LocalizedProjectileImpact(
                    skeletalHit.Position, skeletalHit.Normal, LocalizedHitKind.SkeletalVolume, default, skeletalHit);
                return true;
            }

            if (hitWorld)
            {
                Elapsed = Duration;
                impact = new LocalizedProjectileImpact(
                    worldHit.Position, worldHit.Normal, LocalizedHitKind.WorldPhysics, worldHit, default);
                return true;
            }
        }

        Elapsed = next;
        if (IsInFlight)
            return false;

        if (end.Y <= GroundY + 1e-3f)
            end.Y = GroundY;
        impact = new LocalizedProjectileImpact(end, Vector3.UnitY, LocalizedHitKind.None, default, default);
        return true;
    }

    public readonly Vector3 PredictImpact(IRaycastSource? world, CharacterController? thrower, CollisionLayer mask)
    {
        var flight = this;
        while (flight.IsInFlight && flight.Elapsed + PredictionStepSeconds > flight.Elapsed)
        {
            if (flight.Step(PredictionStepSeconds, world, thrower, mask, out var impact))
                return impact;
        }
        return flight.Position;
    }
}
