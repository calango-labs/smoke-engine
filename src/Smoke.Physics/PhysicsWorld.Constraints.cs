using BepuPhysics;
using BepuPhysics.Constraints;
using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Physics;

public sealed partial class PhysicsWorld
{
    private static long s_constraintGeneration;
    private Dictionary<ConstraintHandle, PhysicsConstraintId>? _constraints;

    internal PhysicsConstraintId AnchorDeformableParticle(PhysicsBodyId particle, Vector3 position, float frequency)
    {
        var description = new OneBodyLinearServo
        {
            Target = position,
            SpringSettings = new SpringSettings(frequency, 1f),
            ServoSettings = ServoSettings.Default
        };
        return RegisterConstraint(_simulation.Solver.Add(RequireBody(particle), in description));
    }

    internal PhysicsConstraintId ConnectDeformableParticles(PhysicsBodyId a, PhysicsBodyId b, float distance, float frequency)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(distance);
        var description = new DistanceServo
        {
            TargetDistance = distance,
            ServoSettings = ServoSettings.Default,
            SpringSettings = new SpringSettings(frequency, 1f)
        };
        return RegisterConstraint(_simulation.Solver.Add(RequireBody(a), RequireBody(b), in description));
    }

    /// <summary>Constrains two local points on <paramref name="bodyA"/> and <paramref name="bodyB"/> to coincide.</summary>
    public PhysicsConstraintId AddBallSocketConstraint(
        PhysicsBodyId bodyA,
        PhysicsBodyId bodyB,
        Vector3 localOffsetA,
        Vector3 localOffsetB,
        JointSpringSettings? spring = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RequireDifferentBodies(bodyA, bodyB, out var handleA, out var handleB);
        ValidateFinite(localOffsetA, nameof(localOffsetA));
        ValidateFinite(localOffsetB, nameof(localOffsetB));

        var description = new BallSocket
        {
            LocalOffsetA = localOffsetA,
            LocalOffsetB = localOffsetB,
            SpringSettings = ToBepuSpring(spring ?? JointSpringSettings.RigidJoint)
        };
        return RegisterConstraint(_simulation.Solver.Add(handleA, handleB, in description));
    }

    /// <summary>Restricts the angle between body-local axes to at most <paramref name="maxSwingAngleRadians"/>.</summary>
    public PhysicsConstraintId AddSwingLimitConstraint(
        PhysicsBodyId bodyA,
        PhysicsBodyId bodyB,
        Vector3 axisLocalA,
        Vector3 axisLocalB,
        float maxSwingAngleRadians,
        JointSpringSettings? spring = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RequireDifferentBodies(bodyA, bodyB, out var handleA, out var handleB);
        var unitAxisA = ValidateNonZeroDirection(axisLocalA, nameof(axisLocalA));
        var unitAxisB = ValidateNonZeroDirection(axisLocalB, nameof(axisLocalB));
        if (!float.IsFinite(maxSwingAngleRadians) || maxSwingAngleRadians < 0f || maxSwingAngleRadians > MathF.PI)
            throw new ArgumentOutOfRangeException(nameof(maxSwingAngleRadians), "Swing angle limit must be in [0, pi].");

        var description = CreateSwingLimit(unitAxisA, unitAxisB, maxSwingAngleRadians, spring);
        return RegisterConstraint(_simulation.Solver.Add(handleA, handleB, in description));
    }

    internal void UpdateSwingLimit(PhysicsConstraintId id, Vector3 axisA, Vector3 axisB, float angle)
    {
        var description = CreateSwingLimit(axisA, axisB, angle, null);
        _simulation.Solver.ApplyDescriptionWithoutWaking(RequireConstraint(id), in description);
    }

    private static SwingLimit CreateSwingLimit(Vector3 axisA, Vector3 axisB, float angle, JointSpringSettings? spring) =>
        new()
        {
            AxisLocalA = axisA,
            AxisLocalB = axisB,
            MinimumDot = MathF.Cos(angle),
            SpringSettings = ToBepuSpring(spring ?? JointSpringSettings.RigidJoint)
        };

    /// <summary>Restricts relative twist around the Z axis of <paramref name="localBasisA"/> and <paramref name="localBasisB"/>.</summary>
    public PhysicsConstraintId AddTwistLimitConstraint(
        PhysicsBodyId bodyA,
        PhysicsBodyId bodyB,
        Quaternion localBasisA,
        Quaternion localBasisB,
        float minTwistRadians,
        float maxTwistRadians,
        JointSpringSettings? spring = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RequireDifferentBodies(bodyA, bodyB, out var handleA, out var handleB);
        var unitBasisA = ValidateUnitQuaternion(localBasisA, nameof(localBasisA));
        var unitBasisB = ValidateUnitQuaternion(localBasisB, nameof(localBasisB));
        if (!float.IsFinite(minTwistRadians) || !float.IsFinite(maxTwistRadians) || minTwistRadians > maxTwistRadians)
            throw new ArgumentOutOfRangeException(nameof(minTwistRadians), "Twist angle bounds must be finite with min <= max.");

        var description = CreateTwistLimit(unitBasisA, unitBasisB, minTwistRadians, maxTwistRadians, spring);
        return RegisterConstraint(_simulation.Solver.Add(handleA, handleB, in description));
    }

    internal void UpdateTwistLimit(PhysicsConstraintId id, Quaternion basis, float minimum, float maximum)
    {
        var description = CreateTwistLimit(basis, basis, minimum, maximum, null);
        _simulation.Solver.ApplyDescriptionWithoutWaking(RequireConstraint(id), in description);
    }

    private static TwistLimit CreateTwistLimit(Quaternion basisA, Quaternion basisB, float minimum, float maximum, JointSpringSettings? spring) =>
        new()
        {
            LocalBasisA = basisA,
            LocalBasisB = basisB,
            MinimumAngle = minimum,
            MaximumAngle = maximum,
            SpringSettings = ToBepuSpring(spring ?? JointSpringSettings.RigidJoint)
        };

    /// <summary>Adds an angular motor servo driving <paramref name="bodyB"/> to <paramref name="targetRelativeRotationLocalA"/> relative to <paramref name="bodyA"/>.</summary>
    public PhysicsConstraintId AddAngularServoConstraint(
        PhysicsBodyId bodyA,
        PhysicsBodyId bodyB,
        Quaternion targetRelativeRotationLocalA,
        JointSpringSettings spring,
        JointServoSettings servo)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RequireDifferentBodies(bodyA, bodyB, out var handleA, out var handleB);
        var description = CreateAngularServoDescription(targetRelativeRotationLocalA, spring, servo);
        return RegisterConstraint(_simulation.Solver.Add(handleA, handleB, in description));
    }

    /// <summary>Updates target orientation and motor gains for an active angular servo without allocating.</summary>
    public void UpdateAngularServo(
        PhysicsConstraintId constraintId,
        Quaternion targetRelativeRotationLocalA,
        JointSpringSettings spring,
        JointServoSettings servo)
    {
        var handle = RequireConstraint(constraintId);
        var description = CreateAngularServoDescription(targetRelativeRotationLocalA, spring, servo);
        _simulation.Solver.ApplyDescription(handle, in description);
    }

    /// <summary>Adds a single-body angular servo driving <paramref name="body"/> toward <paramref name="targetOrientation"/>.</summary>
    public PhysicsConstraintId AddOneBodyAngularServoConstraint(
        PhysicsBodyId body,
        Quaternion targetOrientation,
        JointSpringSettings spring,
        JointServoSettings servo)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var handle = RequireBody(body);
        var description = new OneBodyAngularServo
        {
            TargetOrientation = ValidateUnitQuaternion(targetOrientation, nameof(targetOrientation)),
            SpringSettings = ToBepuSpring(spring),
            ServoSettings = ToBepuServo(servo)
        };
        return RegisterConstraint(_simulation.Solver.Add(handle, in description));
    }

    /// <summary>Updates target orientation and motor gains for a single-body angular servo without allocating.</summary>
    public void UpdateOneBodyAngularServo(
        PhysicsConstraintId constraintId,
        Quaternion targetOrientation,
        JointSpringSettings spring,
        JointServoSettings servo)
    {
        var handle = RequireConstraint(constraintId);
        var description = new OneBodyAngularServo
        {
            TargetOrientation = ValidateUnitQuaternion(targetOrientation, nameof(targetOrientation)),
            SpringSettings = ToBepuSpring(spring),
            ServoSettings = ToBepuServo(servo)
        };
        _simulation.Solver.ApplyDescription(handle, in description);
    }

    /// <summary>Adds a single-body linear servo driving <paramref name="body"/> toward <paramref name="targetPosition"/>.</summary>
    public PhysicsConstraintId AddOneBodyLinearServoConstraint(
        PhysicsBodyId body,
        Vector3 targetPosition,
        JointSpringSettings spring,
        JointServoSettings servo)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateFinite(targetPosition, nameof(targetPosition));
        var handle = RequireBody(body);
        var description = new OneBodyLinearServo
        {
            Target = targetPosition,
            SpringSettings = ToBepuSpring(spring),
            ServoSettings = ToBepuServo(servo)
        };
        return RegisterConstraint(_simulation.Solver.Add(handle, in description));
    }

    /// <summary>Updates target position and motor gains for a single-body linear servo without allocating.</summary>
    public void UpdateOneBodyLinearServo(
        PhysicsConstraintId constraintId,
        Vector3 targetPosition,
        JointSpringSettings spring,
        JointServoSettings servo)
    {
        ValidateFinite(targetPosition, nameof(targetPosition));
        var handle = RequireConstraint(constraintId);
        var description = new OneBodyLinearServo
        {
            Target = targetPosition,
            SpringSettings = ToBepuSpring(spring),
            ServoSettings = ToBepuServo(servo)
        };
        _simulation.Solver.ApplyDescription(handle, in description);
    }

    /// <summary>Resists relative angular motion without driving either body to a target orientation.</summary>
    internal PhysicsConstraintId AddAngularDampingConstraint(PhysicsBodyId bodyA, PhysicsBodyId bodyB,
        float damping, float maximumTorque)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(damping);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(maximumTorque);
        RequireDifferentBodies(bodyA, bodyB, out var handleA, out var handleB);
        var description = new AngularMotor
        {
            TargetVelocityLocalA = Vector3.Zero,
            Settings = new MotorSettings { Damping = damping, MaximumForce = maximumTorque }
        };
        return RegisterConstraint(_simulation.Solver.Add(handleA, handleB, in description));
    }

    /// <summary>Updates damping strength on an existing angular damping constraint.</summary>
    internal void UpdateAngularDampingConstraint(PhysicsConstraintId constraintId, float damping, float maximumTorque)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(damping);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(maximumTorque);
        var handle = RequireConstraint(constraintId);
        var description = new AngularMotor
        {
            TargetVelocityLocalA = Vector3.Zero,
            Settings = new MotorSettings { Damping = damping, MaximumForce = maximumTorque }
        };
        _simulation.Solver.ApplyDescription(handle, in description);
    }

    /// <summary>Removes a solver constraint from the simulation.</summary>
    public void RemoveConstraint(PhysicsConstraintId constraintId)
    {
        var handle = RequireConstraint(constraintId);
        _simulation.Solver.Remove(handle);
        _constraints?.Remove(handle);
        UnregisterBreakableConstraint(constraintId);
    }

    private PhysicsConstraintId RegisterConstraint(ConstraintHandle handle)
    {
        var id = new PhysicsConstraintId(handle.Value, Interlocked.Increment(ref s_constraintGeneration));
        (_constraints ??= new Dictionary<ConstraintHandle, PhysicsConstraintId>()).Add(handle, id);
        return id;
    }

    private ConstraintHandle RequireConstraint(PhysicsConstraintId constraintId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var handle = new ConstraintHandle(constraintId.Handle);
        if (!constraintId.IsValid || _constraints is null || !_constraints.TryGetValue(handle, out var current) || current != constraintId)
            throw new ArgumentException("The constraint does not belong to this world or has already been removed.", nameof(constraintId));
        return handle;
    }

    private void RequireDifferentBodies(PhysicsBodyId bodyA, PhysicsBodyId bodyB, out BodyHandle handleA, out BodyHandle handleB)
    {
        handleA = RequireBody(bodyA);
        handleB = RequireBody(bodyB);
        if (handleA.Value == handleB.Value)
            throw new ArgumentException("A two-body constraint requires two distinct bodies.", nameof(bodyB));
    }

    private static AngularServo CreateAngularServoDescription(
        Quaternion targetRelativeRotationLocalA,
        JointSpringSettings spring,
        JointServoSettings servo) =>
        new()
        {
            TargetRelativeRotationLocalA = ValidateUnitQuaternion(targetRelativeRotationLocalA, nameof(targetRelativeRotationLocalA)),
            SpringSettings = ToBepuSpring(spring),
            ServoSettings = ToBepuServo(servo)
        };

    private static SpringSettings ToBepuSpring(JointSpringSettings spring)
    {
        if (!float.IsFinite(spring.Frequency) || spring.Frequency <= 0f)
            throw new ArgumentOutOfRangeException(nameof(spring), "Spring frequency must be finite and positive.");
        if (!float.IsFinite(spring.DampingRatio) || spring.DampingRatio < 0f)
            throw new ArgumentOutOfRangeException(nameof(spring), "Spring damping ratio must be finite and non-negative.");
        var result = new SpringSettings(spring.Frequency, spring.DampingRatio);
        if (!SpringSettings.Validate(in result))
            throw new ArgumentOutOfRangeException(nameof(spring), "Invalid spring settings.");
        return result;
    }

    private static ServoSettings ToBepuServo(JointServoSettings servo)
    {
        if (!float.IsFinite(servo.MaximumSpeed) || servo.MaximumSpeed < 0f)
            throw new ArgumentOutOfRangeException(nameof(servo), "Maximum speed must be finite and non-negative.");
        if (!float.IsFinite(servo.BaseSpeed) || servo.BaseSpeed < 0f)
            throw new ArgumentOutOfRangeException(nameof(servo), "Base speed must be finite and non-negative.");
        if (!float.IsFinite(servo.MaximumForce) || servo.MaximumForce < 0f)
            throw new ArgumentOutOfRangeException(nameof(servo), "Maximum force must be finite and non-negative.");
        var result = new ServoSettings(servo.MaximumSpeed, servo.BaseSpeed, servo.MaximumForce);
        if (!ServoSettings.Validate(in result))
            throw new ArgumentOutOfRangeException(nameof(servo), "Invalid servo settings.");
        return result;
    }

    private static Vector3 ValidateNonZeroDirection(Vector3 direction, string paramName)
    {
        ValidateFinite(direction, paramName);
        var lengthSquared = direction.LengthSquared();
        if (lengthSquared <= 1e-12f)
            throw new ArgumentException("Axis direction must be non-zero.", paramName);
        return direction / MathF.Sqrt(lengthSquared);
    }
}
