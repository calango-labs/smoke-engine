using System.Numerics;

namespace Smoke.Physics;

/// <summary>Closest-hit queries in world metres. Directions may be non-unit but must be nonzero.</summary>
public interface IRaycastSource
{
    bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, CollisionLayer layerMask,
        CharacterController? ignoredCharacter, out PhysicsRayHit hit);

    bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, CollisionLayer layerMask, out PhysicsRayHit hit) =>
        Raycast(origin, direction, maxDistance, layerMask, null, out hit);

    bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out PhysicsRayHit hit) =>
        Raycast(origin, direction, maxDistance, CollisionLayer.All & ~CollisionLayer.Character & ~CollisionLayer.Trigger, out hit);
}

/// <summary>Read-only collision probes. No simulation step, body mutation or world ownership.</summary>
public interface ICollisionQueries : IRaycastSource
{
    /// <summary>Fraction of displacement before impact. Zero for initial overlap and one for a clear path.</summary>
    bool SweepSphere(Vector3 center, float radius, Vector3 displacement, CollisionLayer layerMask,
        PhysicsBodyId? ignoredBody, out float fraction);

    bool SweepSphere(Vector3 center, float radius, Vector3 displacement, CollisionLayer layerMask, out float fraction) =>
        SweepSphere(center, radius, displacement, layerMask, null, out fraction);
}

/// <summary>Optional raycast capability that excludes multiple character proxies during closest-hit selection.</summary>
public interface IFilteredRaycastSource : IRaycastSource
{
    bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, CollisionLayer layerMask,
        CharacterController? ignoredCharacter, ReadOnlySpan<CharacterController?> ignoredCharacters,
        out PhysicsRayHit hit);
}

/// <summary>Optional continuous sphere sweep capability reporting full surface contact details.</summary>
public interface ISphereSweepSource
{
    /// <summary>
    /// Sweeps a sphere of <paramref name="radius"/> from <paramref name="center"/> along <paramref name="displacement"/>,
    /// reporting the closest blocking collider. <see cref="PhysicsRayHit.Distance"/> is the sphere center's travel distance
    /// in metres (0 on initial overlap), <see cref="PhysicsRayHit.Position"/> is the surface contact point, and
    /// <see cref="PhysicsRayHit.Normal"/> is the outward obstacle normal (or <c>-unitDirection</c> on initial overlap).
    /// </summary>
    bool SweepSphere(Vector3 center, float radius, Vector3 displacement, CollisionLayer layerMask,
        CharacterController? ignoredCharacter, out PhysicsRayHit hit);
}

/// <summary>Additional observations for traversal and contacts with moving supports.</summary>
public interface IPhysicsReadView : ICollisionQueries
{
    Vector3 Gravity { get; }
    PhysicsBodyState GetBodyState(PhysicsBodyId body);
}
