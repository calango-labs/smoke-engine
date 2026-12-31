using System.Numerics;

namespace Smoke.Physics;

public readonly record struct PhysicsRayHit(float Distance, Vector3 Position, Vector3 Normal, PhysicsBodyId? Body)
{
    /// <summary>Collision layer of the hit collider.</summary>
    public CollisionLayer Layer { get; init; }

    /// <summary>
    /// The hit static collider's value from <see cref="PhysicsWorld.SetStaticSurfaceTag"/>, a mesh's <c>surfaceTag</c> or a
    /// trigger's <c>userTag</c>. Zero for untagged colliders and bodies.
    /// </summary>
    public uint SurfaceTag { get; init; }

    /// <summary>True when the hit collider belongs to a kinematic <see cref="CharacterController"/> proxy.</summary>
    public bool IsCharacter { get; init; }

    /// <summary>The controller that owns the hit proxy, when the ray includes characters.</summary>
    public CharacterController? Character { get; init; }
}
