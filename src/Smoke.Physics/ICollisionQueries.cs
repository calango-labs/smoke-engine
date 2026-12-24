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

/// <summary>Additional observations for traversal and contacts with moving supports.</summary>
public interface IPhysicsReadView : ICollisionQueries
{
    Vector3 Gravity { get; }
    PhysicsBodyState GetBodyState(PhysicsBodyId body);
}
