using Smoke.Physics;
using System.Numerics;

namespace Smoke.World;

/// <summary>Defines the collider placement at the two ends of a hinged door's swing.</summary>
public readonly record struct HingedDoor(Vector3 ClosedCenter, Quaternion ClosedRotation, Vector3 OpenCenter, Quaternion OpenRotation)
{
    public static HingedDoor Create(Vector3 center, float width, float closedYaw, float swingRadians)
    {
        var closedRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, closedYaw);
        var openRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, closedYaw + swingRadians);
        var halfWidth = width * 0.5f;
        var hinge = center + Vector3.Transform(new Vector3(-halfWidth, 0f, 0f), closedRotation);
        var openCenter = hinge + Vector3.Transform(new Vector3(halfWidth, 0f, 0f), openRotation);
        return new(center, closedRotation, openCenter, openRotation);
    }

    public PhysicsStaticId ReplaceCollider(PhysicsWorld world, PhysicsStaticId current, Vector3 size, bool open)
    {
        var replacement = world.AddStaticBox(size, open ? OpenCenter : ClosedCenter, open ? OpenRotation : ClosedRotation);
        if (current.IsValid)
            world.RemoveStatic(current);
        return replacement;
    }
}
