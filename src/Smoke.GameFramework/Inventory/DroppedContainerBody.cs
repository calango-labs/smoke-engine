using Smoke.Extensions;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Inventory;

/// <summary>
/// Allocation-free lifecycle wrapper managing a <see cref="PhysicsWorld"/> dynamic rigid body
/// for a quick-dropped container or backpack until picked up, replaced, or disposed.
/// </summary>
public struct DroppedContainerBody
{
    private PhysicsBodyId _bodyId;
    private Vector3 _boxSize;
    private Vector3 _position;
    private Quaternion _orientation;
    private bool _hasBody;

    public readonly bool HasPhysicsBody => _hasBody;
    public readonly PhysicsBodyId BodyId => _bodyId;
    public readonly Vector3 BoxSize => _boxSize;
    public readonly Vector3 Position => _position;
    public readonly Quaternion Orientation => _orientation;

    /// <summary>Collides with static terrain/obstacles and other dynamic world objects without blocking character capsules.</summary>
    public static CollisionFilter DefaultContainerFilter =>
        new(CollisionLayer.WorldDynamic, CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic);

    public void Attach(
        PhysicsWorld physicsWorld,
        Vector3 boxSize,
        Vector3 centerPosition,
        Quaternion orientation,
        float massKg,
        Vector3 initialLinearVelocity,
        Vector3 initialAngularImpulse,
        CollisionFilter? filter = null)
    {
        ArgumentNullException.ThrowIfNull(physicsWorld);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(boxSize.X);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(boxSize.Y);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(boxSize.Z);
        ArgumentOutOfRangeException.ThrowIfNotFinite(centerPosition);
        ArgumentOutOfRangeException.ThrowIfNotFinite(orientation);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(massKg);
        ArgumentOutOfRangeException.ThrowIfNotFinite(initialLinearVelocity);
        ArgumentOutOfRangeException.ThrowIfNotFinite(initialAngularImpulse);

        if (_hasBody)
            Detach(physicsWorld);

        var unitOrientation = orientation.LengthSquared() > 1e-8f
            ? Quaternion.Normalize(orientation)
            : Quaternion.Identity;
        var clampedMass = Math.Clamp(massKg, 0.5f, 60f);

        _bodyId = physicsWorld.AddDynamicBox(
            boxSize,
            centerPosition,
            unitOrientation,
            clampedMass,
            filter ?? DefaultContainerFilter,
            continuousCollision: false);

        if (initialLinearVelocity.LengthSquared() > 1e-6f)
            physicsWorld.SetLinearVelocity(_bodyId, initialLinearVelocity);
        if (initialAngularImpulse.LengthSquared() > 1e-6f)
            physicsWorld.ApplyAngularImpulse(_bodyId, initialAngularImpulse);

        _boxSize = boxSize;
        _position = centerPosition;
        _orientation = unitOrientation;
        _hasBody = true;
    }

    public bool SyncFromPhysics(PhysicsWorld? physicsWorld, out Vector3 centerPosition, out Quaternion orientation)
    {
        if (!_hasBody || physicsWorld is null)
        {
            centerPosition = _position;
            orientation = _orientation;
            return false;
        }

        var state = physicsWorld.GetBodyState(_bodyId);
        _position = state.Position;
        _orientation = state.Orientation;
        centerPosition = _position;
        orientation = _orientation;
        return true;
    }

    public void Detach(PhysicsWorld? physicsWorld)
    {
        if (_hasBody && physicsWorld is not null)
            physicsWorld.RemoveBody(_bodyId);

        _hasBody = false;
        _bodyId = default;
    }
}
