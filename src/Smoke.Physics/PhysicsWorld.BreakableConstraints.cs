using BepuPhysics;
using BepuPhysics.Collidables;
using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Physics;

public sealed partial class PhysicsWorld
{
    private struct BreakableConstraintEntry
    {
        public PhysicsConstraintId Id;
        public PhysicsBodyId BodyA;
        public PhysicsBodyId BodyB;
        public Vector3 LocalAnchorA;
        public Vector3 LocalAnchorB;
        public float BreakDistanceSquared;
        public float BreakRelativeSpeedSquared;
    }

    private BreakableConstraintEntry[] _breakableConstraints = [];
    private int _breakableConstraintCount;

    /// <summary>Number of constraints currently monitored for structural breakage.</summary>
    public int BreakableConstraintCount => _breakableConstraintCount;

    /// <summary>
    /// Registers an existing two-body constraint to automatically break when anchor separation exceeds
    /// <paramref name="breakDistance"/> or relative linear speed exceeds <paramref name="breakRelativeSpeed"/>.
    /// </summary>
    public void RegisterBreakableConstraint(
        PhysicsConstraintId constraintId,
        PhysicsBodyId bodyA,
        PhysicsBodyId bodyB,
        Vector3 localAnchorA,
        Vector3 localAnchorB,
        float breakDistance,
        float breakRelativeSpeed = float.PositiveInfinity)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _ = RequireConstraint(constraintId);
        RequireDifferentBodies(bodyA, bodyB, out _, out _);
        ValidateFinite(localAnchorA, nameof(localAnchorA));
        ValidateFinite(localAnchorB, nameof(localAnchorB));
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(breakDistance);
        if (float.IsNaN(breakRelativeSpeed) || breakRelativeSpeed <= 0f)
            throw new ArgumentOutOfRangeException(nameof(breakRelativeSpeed), "Break relative speed must be positive or +Infinity.");

        var breakDistSq = breakDistance * breakDistance;
        var breakSpeedSq = float.IsPositiveInfinity(breakRelativeSpeed)
            ? float.PositiveInfinity
            : breakRelativeSpeed * breakRelativeSpeed;

        for (var i = 0; i < _breakableConstraintCount; i++)
        {
            if (_breakableConstraints[i].Id == constraintId)
            {
                _breakableConstraints[i] = new BreakableConstraintEntry
                {
                    Id = constraintId,
                    BodyA = bodyA,
                    BodyB = bodyB,
                    LocalAnchorA = localAnchorA,
                    LocalAnchorB = localAnchorB,
                    BreakDistanceSquared = breakDistSq,
                    BreakRelativeSpeedSquared = breakSpeedSq
                };
                return;
            }
        }

        if (_breakableConstraintCount == _breakableConstraints.Length)
            Array.Resize(ref _breakableConstraints, _breakableConstraints.Length == 0 ? 16 : _breakableConstraints.Length * 2);

        _breakableConstraints[_breakableConstraintCount++] = new BreakableConstraintEntry
        {
            Id = constraintId,
            BodyA = bodyA,
            BodyB = bodyB,
            LocalAnchorA = localAnchorA,
            LocalAnchorB = localAnchorB,
            BreakDistanceSquared = breakDistSq,
            BreakRelativeSpeedSquared = breakSpeedSq
        };
    }

    /// <summary>
    /// Evaluates registered breakable constraints without allocating, removing any that exceed their thresholds
    /// and writing up to <paramref name="brokenConstraintIds"/>.Length broken IDs.
    /// </summary>
    public int EvaluateBreakableConstraints(Span<PhysicsConstraintId> brokenConstraintIds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var brokenCount = 0;
        var index = 0;
        while (index < _breakableConstraintCount)
        {
            ref readonly var entry = ref _breakableConstraints[index];
            var constraintHandle = new ConstraintHandle(entry.Id.Handle);
            if (_constraints is null || !_constraints.TryGetValue(constraintHandle, out var activeId) ||
                activeId != entry.Id ||
                !TryGetValidBodyHandle(entry.BodyA, out var handleA) ||
                !TryGetValidBodyHandle(entry.BodyB, out var handleB))
            {
                RemoveBreakableAt(index);
                continue;
            }

            var refA = _simulation.Bodies.GetBodyReference(handleA);
            var refB = _simulation.Bodies.GetBodyReference(handleB);
            var worldA = refA.Pose.Position + Vector3.Transform(entry.LocalAnchorA, refA.Pose.Orientation);
            var worldB = refB.Pose.Position + Vector3.Transform(entry.LocalAnchorB, refB.Pose.Orientation);

            var separationSq = Vector3.DistanceSquared(worldA, worldB);
            var relSpeedSq = Vector3.DistanceSquared(refA.Velocity.Linear, refB.Velocity.Linear);
            if (separationSq > entry.BreakDistanceSquared || relSpeedSq > entry.BreakRelativeSpeedSquared)
            {
                var brokenId = entry.Id;
                _simulation.Solver.Remove(constraintHandle);
                _constraints.Remove(constraintHandle);
                RemoveBreakableAt(index);

                if (brokenCount < brokenConstraintIds.Length)
                    brokenConstraintIds[brokenCount] = brokenId;
                brokenCount++;
                continue;
            }

            index++;
        }

        return brokenCount;
    }

    /// <summary>Adds a static collider constructed from a pre-cooked <see cref="CookedCollisionShape"/>.</summary>
    public PhysicsStaticId AddCookedStatic(
        CookedCollisionShape shape,
        Vector3 position,
        Quaternion orientation,
        CollisionFilter? filter = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(shape);
        ValidateFinite(position, nameof(position));
        var unitOrientation = ValidateUnitQuaternion(orientation, nameof(orientation));
        var resolvedFilter = filter ?? CollisionFilter.DefaultStatic;

        switch (shape.Kind)
        {
            case CookedShapeKind.Box:
                return AddStaticBox(shape.Dimensions, position, unitOrientation, resolvedFilter);
            case CookedShapeKind.Sphere:
                return AddStaticSphere(shape.Dimensions.X, position, resolvedFilter);
            case CookedShapeKind.Capsule:
            {
                var capsule = new Capsule(shape.Dimensions.X, shape.Dimensions.Y);
                var shapeIndex = _simulation.Shapes.Add(capsule);
                var handle = _simulation.Statics.Add(new StaticDescription(new RigidPose(position, unitOrientation), shapeIndex));
                return RegisterStatic(handle, resolvedFilter, usesSharedShape: false, TriggerZoneKind.Generic, 0);
            }
            case CookedShapeKind.Compound:
            {
                var childrenSpan = shape.Children;
                using var builder = new CompoundBuilder(_pool, _simulation.Shapes, childrenSpan.Length);
                for (var i = 0; i < childrenSpan.Length; i++)
                {
                    ref readonly var child = ref childrenSpan[i];
                    var childPose = new RigidPose(child.LocalPosition, child.LocalOrientation);
                    switch (child.Kind)
                    {
                        case CookedShapeKind.Box:
                            builder.Add(new Box(child.Dimensions.X, child.Dimensions.Y, child.Dimensions.Z), childPose, 1f);
                            break;
                        case CookedShapeKind.Sphere:
                            builder.Add(new Sphere(child.Dimensions.X), childPose, 1f);
                            break;
                        case CookedShapeKind.Capsule:
                            builder.Add(new Capsule(child.Dimensions.X, child.Dimensions.Y), childPose, 1f);
                            break;
                    }
                }

                builder.BuildKinematicCompound(out var compoundChildren, out var centerOffset);
                var compoundShape = _simulation.Shapes.Add(new Compound(compoundChildren));
                var worldPose = new RigidPose(position + Vector3.Transform(centerOffset, unitOrientation), unitOrientation);
                var handle = _simulation.Statics.Add(new StaticDescription(worldPose, compoundShape));
                return RegisterStatic(handle, resolvedFilter, usesSharedShape: false, TriggerZoneKind.Generic, 0);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(shape));
        }
    }

    private void UnregisterBreakableConstraint(PhysicsConstraintId constraintId)
    {
        for (var i = 0; i < _breakableConstraintCount; i++)
        {
            if (_breakableConstraints[i].Id == constraintId)
            {
                RemoveBreakableAt(i);
                return;
            }
        }
    }

    private void RemoveBreakableAt(int index)
    {
        _breakableConstraintCount--;
        if (index < _breakableConstraintCount)
            _breakableConstraints[index] = _breakableConstraints[_breakableConstraintCount];
    }

    private bool TryGetValidBodyHandle(PhysicsBodyId bodyId, out BodyHandle handle)
    {
        handle = new BodyHandle(bodyId.Handle);
        return bodyId.IsValid && _bodyIds.TryGetValue(handle, out var current) && current == bodyId;
    }
}
