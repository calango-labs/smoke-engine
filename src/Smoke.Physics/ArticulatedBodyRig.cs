using System.Numerics;

namespace Smoke.Physics;

/// <summary>Solver-native angular servo drive parameters for active physical animation.</summary>
public readonly record struct PhysicalDriveSettings(
    float SpringFrequency,
    float DampingRatio,
    float MaxTorque,
    float MaxAngularSpeed,
    float GlobalWeight = 1f)
{
    public static PhysicalDriveSettings Passive { get; } = new(1f, 1f, 0f, 0f, 0f);
    public static PhysicalDriveSettings DefaultActive { get; } = new(12f, 0.9f, 120f, 18f, 1f);

    internal void Validate()
    {
        if (!float.IsFinite(SpringFrequency) || SpringFrequency <= 0f)
            throw new ArgumentOutOfRangeException(nameof(SpringFrequency), "Spring frequency must be finite and positive.");
        if (!float.IsFinite(DampingRatio) || DampingRatio < 0f)
            throw new ArgumentOutOfRangeException(nameof(DampingRatio), "Damping ratio must be finite and non-negative.");
        if (!float.IsFinite(MaxTorque) || MaxTorque < 0f)
            throw new ArgumentOutOfRangeException(nameof(MaxTorque), "MaxTorque must be finite and non-negative.");
        if (!float.IsFinite(MaxAngularSpeed) || MaxAngularSpeed < 0f)
            throw new ArgumentOutOfRangeException(nameof(MaxAngularSpeed), "MaxAngularSpeed must be finite and non-negative.");
        if (!float.IsFinite(GlobalWeight) || GlobalWeight < 0f || GlobalWeight > 1f)
            throw new ArgumentOutOfRangeException(nameof(GlobalWeight), "GlobalWeight must lie in [0, 1].");
    }
}

/// <summary>Explicit, optional single-body root drive settings. Disabled by default so rigs respond freely to gravity.</summary>
public readonly record struct RootDriveSettings(
    bool EnableOrientationDrive = false,
    bool EnablePositionDrive = false,
    float SpringFrequency = 10f,
    float DampingRatio = 1f,
    float MaxTorque = 0f,
    float MaxForce = 0f,
    float MaxAngularSpeed = 12f,
    float MaxLinearSpeed = 10f)
{
    public static RootDriveSettings Disabled { get; } = new();

    internal void Validate()
    {
        if (!EnableOrientationDrive && !EnablePositionDrive)
            return;
        if (!float.IsFinite(SpringFrequency) || SpringFrequency <= 0f)
            throw new ArgumentOutOfRangeException(nameof(SpringFrequency));
        if (!float.IsFinite(DampingRatio) || DampingRatio < 0f)
            throw new ArgumentOutOfRangeException(nameof(DampingRatio));
        if (!float.IsFinite(MaxTorque) || MaxTorque < 0f)
            throw new ArgumentOutOfRangeException(nameof(MaxTorque));
        if (!float.IsFinite(MaxForce) || MaxForce < 0f)
            throw new ArgumentOutOfRangeException(nameof(MaxForce));
        if (!float.IsFinite(MaxAngularSpeed) || MaxAngularSpeed < 0f)
            throw new ArgumentOutOfRangeException(nameof(MaxAngularSpeed));
        if (!float.IsFinite(MaxLinearSpeed) || MaxLinearSpeed < 0f)
            throw new ArgumentOutOfRangeException(nameof(MaxLinearSpeed));
    }
}

/// <summary>
/// Generic, anatomy-agnostic articulated physics rig supporting passive ragdoll, true partial ragdoll
/// (dynamic vs velocity-driven kinematic bodies), optional solver-native active angular servos,
/// localized impulse application, stability queries, and clean pooling lifecycle.
/// </summary>
public sealed class ArticulatedBodyRig : IDisposable
{
    private struct JointConstraints
    {
        public PhysicsConstraintId BallSocket;
        public PhysicsConstraintId SwingLimit;
        public PhysicsConstraintId TwistLimit;
        public PhysicsConstraintId AngularServo;
    }

    private readonly PhysicsWorld _world;
    private readonly ArticulatedRigDefinition _definition;
    private readonly PhysicsBodyId[] _bodies;
    private readonly JointConstraints[] _joints;
    private readonly Quaternion[] _targetOrientations;
    private readonly float[] _jointDriveWeights;

    private PhysicsConstraintId _rootAngularServo;
    private PhysicsConstraintId _rootLinearServo;
    private int _rootDriveBodyIndex = -1;
    private PhysicalDriveSettings? _lastDrive;
    private bool _hasTargetOrientations;
    private bool _disposed;

    /// <summary>Preallocates a parked articulated rig that owns zero bodies or constraints until activated.</summary>
    public ArticulatedBodyRig(PhysicsWorld world, ArticulatedRigDefinition definition, uint collisionGroupId)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentOutOfRangeException.ThrowIfZero(collisionGroupId);

        _world = world;
        _definition = definition;
        CollisionGroupId = collisionGroupId;

        var bodyCount = definition.BodyCount;
        var jointCount = definition.JointCount;
        _bodies = new PhysicsBodyId[bodyCount];
        _joints = new JointConstraints[jointCount];
        _targetOrientations = new Quaternion[bodyCount];
        _jointDriveWeights = new float[jointCount];
        Array.Fill(_targetOrientations, Quaternion.Identity);
        Array.Fill(_jointDriveWeights, 1f);
    }

    /// <summary>Reserves world bookkeeping capacity for pooled articulated rigs.</summary>
    public static void Reserve(PhysicsWorld world, ArticulatedRigDefinition definition, int rigCount)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rigCount);
        world.ReserveArticulatedBodies(
            rigCount * definition.BodyCount,
            rigCount * (definition.JointCount * 4 + 2));
    }

    public ArticulatedRigDefinition Definition => _definition;
    public uint CollisionGroupId { get; }
    public bool IsActive { get; private set; }
    public bool IsActiveDriveEnabled { get; private set; }
    public ulong DynamicBodyMask { get; private set; }
    public int BodyCount => _definition.BodyCount;
    public int JointCount => _definition.JointCount;
    public int ActiveBodyCount { get; private set; }
    public int ActiveConstraintCount { get; private set; }
    public int ActiveServoCount { get; private set; }

    /// <summary>
    /// Atomically validates inputs and activates all bodies directly at their initial world poses and velocities.
    /// Bodies whose bit in <paramref name="dynamicBodyMask"/> is 0 start kinematic (true partial ragdoll).
    /// Angular servos are only allocated in the solver when <paramref name="enableActiveDrive"/> is true.
    /// </summary>
    public void Activate(
        ReadOnlySpan<PhysicsBodyState> initialStates,
        ulong dynamicBodyMask = ulong.MaxValue,
        bool enableActiveDrive = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var bodyCount = _definition.BodyCount;
        if (initialStates.Length < bodyCount)
            throw new ArgumentException($"Expected at least {bodyCount} initial body states.", nameof(initialStates));

        // Atomic pre-validation: reject invalid poses/velocities before mutating PhysicsWorld.
        for (var i = 0; i < bodyCount; i++)
        {
            ref readonly var state = ref initialStates[i];
            if (!ArticulatedRigDefinition.IsFinite(state.Position) ||
                !ArticulatedRigDefinition.IsFinite(state.LinearVelocity) ||
                !ArticulatedRigDefinition.IsFinite(state.AngularVelocity))
            {
                throw new ArgumentException($"Body {i} initial position and velocities must be finite.", nameof(initialStates));
            }
            if (!ArticulatedRigDefinition.IsUnitQuaternion(state.Orientation))
                throw new ArgumentException($"Body {i} initial orientation must be a finite unit quaternion.", nameof(initialStates));
        }

        Deactivate();

        var effectiveDynamicMask = dynamicBodyMask & _definition.AllBodiesMask;
        var filter = CollisionFilter.ForRagdoll(CollisionGroupId);
        var bodySpecs = _definition.Bodies;

        try
        {
            for (var i = 0; i < bodyCount; i++)
            {
                ref readonly var spec = ref bodySpecs[i];
                ref readonly var state = ref initialStates[i];
                var unitOrientation = Quaternion.Normalize(state.Orientation);

                var bodyId = spec.ShapeKind switch
                {
                    ArticulatedBodyShapeKind.Box => _world.AddDynamicBox(
                        spec.Dimensions, state.Position, unitOrientation, spec.Mass, filter, spec.ContinuousCollision),
                    ArticulatedBodyShapeKind.Capsule => _world.AddDynamicCapsule(
                        spec.Dimensions.X, spec.Dimensions.Y, state.Position, unitOrientation, spec.Mass, filter, spec.ContinuousCollision),
                    ArticulatedBodyShapeKind.Sphere => _world.AddDynamicSphere(
                        spec.Dimensions.X, state.Position, spec.Mass, filter, spec.ContinuousCollision),
                    _ => throw new InvalidOperationException($"Unsupported shape kind {spec.ShapeKind}.")
                };

                if (spec.ShapeKind == ArticulatedBodyShapeKind.Sphere && unitOrientation != Quaternion.Identity)
                    _world.SetBodyPose(bodyId, state.Position, unitOrientation, resetVelocity: false);

                _world.SetBodyVelocity(bodyId, state.LinearVelocity, state.AngularVelocity);
                if ((effectiveDynamicMask & (1ul << i)) == 0)
                    _world.SetBodyKinematic(bodyId, kinematic: true, preserveVelocity: true);

                _bodies[i] = bodyId;
                _targetOrientations[i] = unitOrientation;
                ActiveBodyCount++;
            }

            for (var j = 0; j < _joints.Length; j++)
                if (HasDynamicEndpoint(j, effectiveDynamicMask))
                    AddJoint(j, enableActiveDrive);

            DynamicBodyMask = effectiveDynamicMask;
            IsActiveDriveEnabled = enableActiveDrive;
            IsActive = true;
            _hasTargetOrientations = true;
        }
        catch
        {
            Deactivate();
            throw;
        }
    }

    /// <summary>
    /// Activates the rig in its definition rest pose transformed by <paramref name="rootWorldPosition"/> and
    /// <paramref name="rootWorldOrientation"/>, with optional uniform initial linear and angular velocity.
    /// </summary>
    public void ActivateAtRestPose(
        Vector3 rootWorldPosition,
        Quaternion rootWorldOrientation,
        Vector3 initialLinearVelocity = default,
        Vector3 initialAngularVelocity = default,
        ulong dynamicBodyMask = ulong.MaxValue,
        bool enableActiveDrive = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!ArticulatedRigDefinition.IsFinite(rootWorldPosition) ||
            !ArticulatedRigDefinition.IsFinite(initialLinearVelocity) ||
            !ArticulatedRigDefinition.IsFinite(initialAngularVelocity))
        {
            throw new ArgumentException("Root position and velocities must be finite.");
        }
        if (!ArticulatedRigDefinition.IsUnitQuaternion(rootWorldOrientation))
            throw new ArgumentException("Root orientation must be a finite unit quaternion.", nameof(rootWorldOrientation));

        var unitRoot = Quaternion.Normalize(rootWorldOrientation);
        var bodySpecs = _definition.Bodies;
        Span<PhysicsBodyState> states = stackalloc PhysicsBodyState[bodySpecs.Length];
        for (var i = 0; i < bodySpecs.Length; i++)
        {
            ref readonly var spec = ref bodySpecs[i];
            var worldOffset = Vector3.Transform(spec.RestLocalPosition, unitRoot);
            var worldPos = rootWorldPosition + worldOffset;
            var worldRot = Quaternion.Normalize(unitRoot * spec.RestLocalOrientation);
            var bodyLinearVel = initialLinearVelocity + Vector3.Cross(initialAngularVelocity, worldOffset);
            states[i] = new PhysicsBodyState(worldPos, worldRot, bodyLinearVel, initialAngularVelocity);
        }

        Activate(states, dynamicBodyMask, enableActiveDrive);
    }

    /// <summary>
    /// Switches body modes without recreating bodies. Joints are suspended while both endpoints
    /// are kinematic. Making the root kinematic removes its explicit root drives.
    /// </summary>
    public void SetDynamicBodyMask(ulong dynamicBodyMask, bool preserveVelocities = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsActive)
            throw new InvalidOperationException("Cannot change body modes on an inactive rig.");

        var effectiveMask = dynamicBodyMask & _definition.AllBodiesMask;
        var changed = effectiveMask ^ DynamicBodyMask;
        if (changed == 0)
            return;

        // Bepu drops constraints with no dynamic endpoints. Retire our handles first,
        // and promote new dynamic bodies before demoting old ones when swapping sides.
        if (_rootDriveBodyIndex >= 0 && (effectiveMask & (1ul << _rootDriveBodyIndex)) == 0)
            RemoveRootServos();
        for (var j = 0; j < _joints.Length; j++)
            if (!HasDynamicEndpoint(j, effectiveMask))
                RemoveJoint(j);

        for (var i = 0; i < _bodies.Length; i++)
            if ((changed & effectiveMask & (1ul << i)) != 0)
                _world.SetBodyKinematic(_bodies[i], false, preserveVelocities);
        for (var i = 0; i < _bodies.Length; i++)
            if ((changed & DynamicBodyMask & (1ul << i)) != 0)
                _world.SetBodyKinematic(_bodies[i], true, preserveVelocities);

        for (var j = 0; j < _joints.Length; j++)
            if (!_joints[j].BallSocket.IsValid && HasDynamicEndpoint(j, effectiveMask))
                AddJoint(j, IsActiveDriveEnabled);

        DynamicBodyMask = effectiveMask;
    }

    /// <summary>
    /// Drives all kinematic bodies (bits cleared in <see cref="DynamicBodyMask"/>) toward <paramref name="targetStates"/>
    /// over <paramref name="deltaSeconds"/> using velocity-based kinematic integration so attached dynamic limbs receive
    /// physically consistent velocity coupling through the solver.
    /// </summary>
    public void DriveKinematicBodies(ReadOnlySpan<PhysicsBodyState> targetStates, float deltaSeconds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsActive)
            return;
        if (targetStates.Length < _bodies.Length)
            throw new ArgumentException($"Expected at least {_bodies.Length} body states.", nameof(targetStates));
        if (!float.IsFinite(deltaSeconds) || deltaSeconds <= 0f || !float.IsFinite(1f / deltaSeconds))
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds), "Delta time must be finite and positive.");

        var kinematicMask = _definition.AllBodiesMask & ~DynamicBodyMask;
        if (kinematicMask == 0)
            return;

        // Pre-validate all kinematic targets before mutating any body.
        for (var i = 0; i < _bodies.Length; i++)
        {
            if ((kinematicMask & (1ul << i)) == 0)
                continue;
            if (!ArticulatedRigDefinition.IsFinite(targetStates[i].Position) ||
                !ArticulatedRigDefinition.IsUnitQuaternion(targetStates[i].Orientation))
            {
                throw new ArgumentException($"Kinematic target for body {i} must be finite with a unit orientation.", nameof(targetStates));
            }
        }

        for (var i = 0; i < _bodies.Length; i++)
        {
            if ((kinematicMask & (1ul << i)) == 0)
                continue;
            _world.DriveKinematicBody(_bodies[i], targetStates[i].Position, targetStates[i].Orientation, deltaSeconds);
        }
    }

    /// <summary>
    /// Enables or disables solver-native angular servos on all joints. When disabled, servo constraints are removed
    /// from the solver so passive ragdolls pay zero active-control cost.
    /// </summary>
    public void SetActiveDriveEnabled(bool enabled)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsActive)
            throw new InvalidOperationException("Cannot toggle active drive on an inactive rig.");
        if (IsActiveDriveEnabled == enabled)
            return;

        if (enabled)
        {
            for (var j = 0; j < _joints.Length; j++)
                if (_joints[j].BallSocket.IsValid)
                    AddJointServo(j);
        }
        else
        {
            for (var j = 0; j < _joints.Length; j++)
            {
                if (_joints[j].AngularServo.IsValid)
                {
                    _world.RemoveConstraint(_joints[j].AngularServo);
                    _joints[j].AngularServo = default;
                    ActiveConstraintCount--;
                    ActiveServoCount--;
                }
            }
        }

        IsActiveDriveEnabled = enabled;
    }

    /// <summary>Sets the per-joint drive weight in [0, 1] for a specific joint.</summary>
    public void SetJointDriveWeight(int jointIndex, float weight)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)jointIndex >= (uint)_joints.Length)
            throw new ArgumentOutOfRangeException(nameof(jointIndex));
        if (!float.IsFinite(weight) || weight < 0f || weight > 1f)
            throw new ArgumentOutOfRangeException(nameof(weight), "Joint drive weight must lie in [0, 1].");
        _jointDriveWeights[jointIndex] = weight;
    }

    /// <summary>Sets all per-joint drive weights in [0, 1] without heap allocations.</summary>
    public void SetJointDriveWeights(ReadOnlySpan<float> weights)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (weights.Length < _joints.Length)
            throw new ArgumentException($"Expected at least {_joints.Length} joint weights.", nameof(weights));
        for (var j = 0; j < _joints.Length; j++)
        {
            if (!float.IsFinite(weights[j]) || weights[j] < 0f || weights[j] > 1f)
                throw new ArgumentOutOfRangeException(nameof(weights), $"Joint weight {j} must lie in [0, 1].");
        }
        weights[.._joints.Length].CopyTo(_jointDriveWeights);
    }

    /// <summary>
    /// Updates relative angular servo targets for all joints from desired world-space body orientations.
    /// Requires <see cref="IsActiveDriveEnabled"/> to be true. Zero heap allocations.
    /// </summary>
    public void SetTargetPose(ReadOnlySpan<Quaternion> targetBodyWorldOrientations, in PhysicalDriveSettings drive)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsActive)
            throw new InvalidOperationException("Cannot set target pose on an inactive rig.");
        if (!IsActiveDriveEnabled)
            throw new InvalidOperationException("Active drive must be enabled before calling SetTargetPose.");
        if (targetBodyWorldOrientations.Length < _bodies.Length)
            throw new ArgumentException($"Expected at least {_bodies.Length} target orientations.", nameof(targetBodyWorldOrientations));
        drive.Validate();

        // Pre-validate all target quaternions before mutating solver constraints.
        for (var i = 0; i < _bodies.Length; i++)
        {
            if (!ArticulatedRigDefinition.IsUnitQuaternion(targetBodyWorldOrientations[i]))
                throw new ArgumentException($"Target orientation {i} must be a finite unit quaternion.", nameof(targetBodyWorldOrientations));
        }

        for (var i = 0; i < _bodies.Length; i++)
            _targetOrientations[i] = Quaternion.Normalize(targetBodyWorldOrientations[i]);
        _hasTargetOrientations = true;

        _lastDrive = drive;
        for (var j = 0; j < _joints.Length; j++)
            if (_joints[j].AngularServo.IsValid)
                UpdateJointServo(j, drive);
    }

    private void UpdateJointServo(int j, in PhysicalDriveSettings drive)
    {
        ref readonly var joint = ref _definition.Joints[j];
        var parentTarget = _targetOrientations[joint.ParentBodyIndex];
        var childTarget = _targetOrientations[joint.ChildBodyIndex];
        var targetRelative = Quaternion.Normalize(Quaternion.Conjugate(parentTarget) * childTarget);

        var effectiveWeight = Math.Clamp(drive.GlobalWeight * _jointDriveWeights[j], 0f, 1f);
        var springFreq = MathF.Max(0.5f, drive.SpringFrequency * (0.2f + 0.8f * effectiveWeight));
        var maxTorque = effectiveWeight <= 1e-4f ? 0f : drive.MaxTorque * effectiveWeight;

        _world.UpdateAngularServo(
            _joints[j].AngularServo,
            targetRelative,
            new JointSpringSettings(springFreq, drive.DampingRatio),
            new JointServoSettings(drive.MaxAngularSpeed, 0f, maxTorque));
    }

    /// <summary>
    /// Configures explicit, bounded single-body orientation and/or position servo control on a chosen root body.
    /// Pass <see cref="RootDriveSettings.Disabled"/> to remove root servos so the rig responds freely to gravity.
    /// </summary>
    public void SetRootDrive(
        int rootBodyIndex,
        Vector3 targetPosition,
        Quaternion targetOrientation,
        in RootDriveSettings settings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsActive)
            throw new InvalidOperationException("Cannot configure root drive on an inactive rig.");
        if ((uint)rootBodyIndex >= (uint)_bodies.Length)
            throw new ArgumentOutOfRangeException(nameof(rootBodyIndex));
        if (!ArticulatedRigDefinition.IsFinite(targetPosition))
            throw new ArgumentException("Target position must be finite.", nameof(targetPosition));
        if (!ArticulatedRigDefinition.IsUnitQuaternion(targetOrientation))
            throw new ArgumentException("Target orientation must be a finite unit quaternion.", nameof(targetOrientation));
        settings.Validate();

        if ((DynamicBodyMask & (1ul << rootBodyIndex)) == 0 &&
            (settings.EnableOrientationDrive || settings.EnablePositionDrive))
            throw new InvalidOperationException("Root drives require a dynamic body.");

        if (_rootDriveBodyIndex != rootBodyIndex)
            RemoveRootServos();

        _rootDriveBodyIndex = rootBodyIndex;
        var body = _bodies[rootBodyIndex];
        var spring = new JointSpringSettings(settings.SpringFrequency, settings.DampingRatio);

        if (settings.EnableOrientationDrive && settings.MaxTorque > 0f)
        {
            var servo = new JointServoSettings(settings.MaxAngularSpeed, 0f, settings.MaxTorque);
            if (_rootAngularServo.IsValid)
            {
                _world.UpdateOneBodyAngularServo(_rootAngularServo, targetOrientation, spring, servo);
            }
            else
            {
                _rootAngularServo = _world.AddOneBodyAngularServoConstraint(body, targetOrientation, spring, servo);
                ActiveConstraintCount++;
                ActiveServoCount++;
            }
        }
        else if (_rootAngularServo.IsValid)
        {
            _world.RemoveConstraint(_rootAngularServo);
            _rootAngularServo = default;
            ActiveConstraintCount--;
            ActiveServoCount--;
        }

        if (settings.EnablePositionDrive && settings.MaxForce > 0f)
        {
            var servo = new JointServoSettings(settings.MaxLinearSpeed, 0f, settings.MaxForce);
            if (_rootLinearServo.IsValid)
            {
                _world.UpdateOneBodyLinearServo(_rootLinearServo, targetPosition, spring, servo);
            }
            else
            {
                _rootLinearServo = _world.AddOneBodyLinearServoConstraint(body, targetPosition, spring, servo);
                ActiveConstraintCount++;
                ActiveServoCount++;
            }
        }
        else if (_rootLinearServo.IsValid)
        {
            _world.RemoveConstraint(_rootLinearServo);
            _rootLinearServo = default;
            ActiveConstraintCount--;
            ActiveServoCount--;
        }
    }

    /// <summary>
    /// Attempts to apply a localized linear impulse through the center of mass of <paramref name="bodyIndex"/>.
    /// Returns <c>false</c> without mutating physics state if disposed, inactive, invalid index, kinematic, or zero/non-finite impulse.
    /// </summary>
    public bool TryApplyLinearImpulse(int bodyIndex, Vector3 impulse)
    {
        if (_disposed || !IsActive || (uint)bodyIndex >= (uint)_bodies.Length)
            return false;
        return _world.TryApplyLinearImpulse(_bodies[bodyIndex], impulse);
    }

    /// <summary>
    /// Attempts to apply a localized angular impulse to <paramref name="bodyIndex"/>.
    /// Returns <c>false</c> without mutating physics state if disposed, inactive, invalid index, kinematic, or zero/non-finite impulse.
    /// </summary>
    public bool TryApplyAngularImpulse(int bodyIndex, Vector3 angularImpulse)
    {
        if (_disposed || !IsActive || (uint)bodyIndex >= (uint)_bodies.Length)
            return false;
        return _world.TryApplyAngularImpulse(_bodies[bodyIndex], angularImpulse);
    }

    /// <summary>
    /// Attempts to apply a localized world-space impulse at <paramref name="worldPoint"/> on <paramref name="bodyIndex"/>,
    /// producing both linear and angular velocity response through BepuPhysics without waking unrelated rigs.
    /// </summary>
    public bool TryApplyImpulseAtPoint(int bodyIndex, Vector3 impulse, Vector3 worldPoint)
    {
        if (_disposed || !IsActive || (uint)bodyIndex >= (uint)_bodies.Length)
            return false;
        return _world.TryApplyImpulseAtPoint(_bodies[bodyIndex], impulse, worldPoint);
    }

    /// <summary>Attempts to retrieve the live <see cref="PhysicsBodyId"/> for <paramref name="bodyIndex"/>.</summary>
    public bool TryGetBodyId(int bodyIndex, out PhysicsBodyId bodyId)
    {
        if (_disposed || !IsActive || (uint)bodyIndex >= (uint)_bodies.Length || !_world.IsBodyValid(_bodies[bodyIndex]))
        {
            bodyId = default;
            return false;
        }
        bodyId = _bodies[bodyIndex];
        return true;
    }

    /// <summary>Gets the current world-space physical state of <paramref name="bodyIndex"/>.</summary>
    public PhysicsBodyState GetBodyState(int bodyIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsActive)
            throw new InvalidOperationException("Cannot read body state from an inactive rig.");
        if ((uint)bodyIndex >= (uint)_bodies.Length)
            throw new ArgumentOutOfRangeException(nameof(bodyIndex));
        return _world.GetBodyState(_bodies[bodyIndex]);
    }

    /// <summary>Copies all live body states into <paramref name="destination"/> with zero heap allocations.</summary>
    public void ReadBodyStates(Span<PhysicsBodyState> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsActive)
            throw new InvalidOperationException("Cannot read body states from an inactive rig.");
        if (destination.Length < _bodies.Length)
            throw new ArgumentException($"Expected at least {_bodies.Length} body state slots.", nameof(destination));
        for (var i = 0; i < _bodies.Length; i++)
            destination[i] = _world.GetBodyState(_bodies[i]);
    }

    /// <summary>Evaluates on-demand linear/angular speeds, kinetic energy, and awake/sleeping counts. Zero allocations.</summary>
    public RigStabilityMetrics EvaluateStability()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsActive)
            return default;

        var maxLinearSq = 0f;
        var maxAngularSq = 0f;
        var sumLinear = 0f;
        var linearKineticEnergy = 0f;
        var awakeCount = 0;
        var sleepingCount = 0;
        var dynamicCount = 0;
        var kinematicCount = 0;
        var bodySpecs = _definition.Bodies;

        for (var i = 0; i < _bodies.Length; i++)
        {
            var id = _bodies[i];
            if (!id.IsValid)
                continue;
            var isKinematic = (DynamicBodyMask & (1ul << i)) == 0;
            if (isKinematic)
            {
                kinematicCount++;
                continue;
            }
            dynamicCount++;
            if (_world.IsBodyAwake(id))
                awakeCount++;
            else
                sleepingCount++;

            var state = _world.GetBodyState(id);
            var linSq = state.LinearVelocity.LengthSquared();
            var angSq = state.AngularVelocity.LengthSquared();
            if (linSq > maxLinearSq) maxLinearSq = linSq;
            if (angSq > maxAngularSq) maxAngularSq = angSq;
            sumLinear += MathF.Sqrt(linSq);
            linearKineticEnergy += 0.5f * bodySpecs[i].Mass * linSq;
        }

        var meanLinear = dynamicCount > 0 ? sumLinear / dynamicCount : 0f;
        return new RigStabilityMetrics(
            MaxLinearSpeed: MathF.Sqrt(maxLinearSq),
            MaxAngularSpeed: MathF.Sqrt(maxAngularSq),
            MeanLinearSpeed: meanLinear,
            LinearKineticEnergy: linearKineticEnergy,
            AwakeDynamicBodyCount: awakeCount,
            SleepingDynamicBodyCount: sleepingCount,
            DynamicBodyCount: dynamicCount,
            KinematicBodyCount: kinematicCount);
    }

    /// <summary>Captures an on-demand diagnostics snapshot including orientation errors vs target pose. Zero allocations.</summary>
    public ArticulatedRigDiagnostics CaptureDiagnostics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsActive)
            return default;

        var stability = EvaluateStability();
        var maxAngularError = 0f;
        var sumAngularError = 0f;
        var measuredJoints = 0;
        var jointSpecs = _definition.Joints;

        if (_hasTargetOrientations && jointSpecs.Length > 0)
        {
            for (var j = 0; j < jointSpecs.Length; j++)
            {
                ref readonly var joint = ref jointSpecs[j];
                var stateA = _world.GetBodyState(_bodies[joint.ParentBodyIndex]);
                var stateB = _world.GetBodyState(_bodies[joint.ChildBodyIndex]);
                var actualRel = Quaternion.Normalize(Quaternion.Conjugate(stateA.Orientation) * stateB.Orientation);
                var targetRel = Quaternion.Normalize(
                    Quaternion.Conjugate(_targetOrientations[joint.ParentBodyIndex]) * _targetOrientations[joint.ChildBodyIndex]);
                var dot = Math.Clamp(MathF.Abs(Quaternion.Dot(actualRel, targetRel)), 0f, 1f);
                var angleError = 2f * MathF.Acos(dot);
                if (angleError > maxAngularError)
                    maxAngularError = angleError;
                sumAngularError += angleError;
                measuredJoints++;
            }
        }

        return new ArticulatedRigDiagnostics(
            ActiveBodyCount: ActiveBodyCount,
            DynamicBodyCount: stability.DynamicBodyCount,
            KinematicBodyCount: stability.KinematicBodyCount,
            AwakeDynamicBodyCount: stability.AwakeDynamicBodyCount,
            SleepingDynamicBodyCount: stability.SleepingDynamicBodyCount,
            ActiveConstraintCount: ActiveConstraintCount,
            ActiveServoCount: ActiveServoCount,
            MaxLinearSpeed: stability.MaxLinearSpeed,
            MaxAngularSpeed: stability.MaxAngularSpeed,
            MeanJointAngularErrorRadians: measuredJoints > 0 ? sumAngularError / measuredJoints : 0f,
            MaxJointAngularErrorRadians: maxAngularError);
    }

    /// <summary>
    /// Removes all constraints and bodies from the physics world (constraints before bodies) and resets internal
    /// target and drive state so the rig can be cleanly reused from a pool without leaving residual world state.
    /// </summary>
    public void Deactivate()
    {
        RemoveRootServos();

        for (var j = 0; j < _joints.Length; j++)
            RemoveJoint(j);

        for (var i = 0; i < _bodies.Length; i++)
        {
            if (_bodies[i].IsValid)
            {
                _world.TryRemoveBody(_bodies[i]);
                _bodies[i] = default;
            }
        }

        Array.Fill(_targetOrientations, Quaternion.Identity);
        Array.Fill(_jointDriveWeights, 1f);
        _lastDrive = null;
        _hasTargetOrientations = false;
        DynamicBodyMask = 0;
        IsActiveDriveEnabled = false;
        IsActive = false;
        ActiveBodyCount = 0;
        ActiveConstraintCount = 0;
        ActiveServoCount = 0;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Deactivate();
    }

    private bool HasDynamicEndpoint(int j, ulong mask)
    {
        ref readonly var joint = ref _definition.Joints[j];
        return (mask & ((1ul << joint.ParentBodyIndex) | (1ul << joint.ChildBodyIndex))) != 0;
    }

    private void AddJoint(int j, bool enableActiveDrive)
    {
        ref readonly var joint = ref _definition.Joints[j];
        var bodyA = _bodies[joint.ParentBodyIndex];
        var bodyB = _bodies[joint.ChildBodyIndex];

        _joints[j].BallSocket = _world.AddBallSocketConstraint(
            bodyA, bodyB, joint.LocalOffsetA, joint.LocalOffsetB, joint.LimitSpring);
        ActiveConstraintCount++;

        if (joint.HasSwingLimit)
        {
            _joints[j].SwingLimit = _world.AddSwingLimitConstraint(
                bodyA, bodyB, joint.SwingAxisA, joint.SwingAxisB, joint.MaxSwingAngleRadians, joint.LimitSpring);
            ActiveConstraintCount++;
        }

        if (joint.HasTwistLimit)
        {
            var basis = _definition.TwistBases[j];
            _joints[j].TwistLimit = _world.AddTwistLimitConstraint(
                bodyA, bodyB, basis, basis, joint.MinTwistAngleRadians, joint.MaxTwistAngleRadians, joint.LimitSpring);
            ActiveConstraintCount++;
        }

        if (enableActiveDrive)
            AddJointServo(j);
    }

    private void AddJointServo(int j)
    {
        ref readonly var joint = ref _definition.Joints[j];
        var bodyA = _bodies[joint.ParentBodyIndex];
        var bodyB = _bodies[joint.ChildBodyIndex];
        var defaultSpring = new JointSpringSettings(PhysicalDriveSettings.DefaultActive.SpringFrequency, PhysicalDriveSettings.DefaultActive.DampingRatio);
        var passiveServo = new JointServoSettings(0f, 0f, 0f);
        var rotA = _targetOrientations[joint.ParentBodyIndex];
        var rotB = _targetOrientations[joint.ChildBodyIndex];
        var relative = Quaternion.Normalize(Quaternion.Conjugate(rotA) * rotB);
        _joints[j].AngularServo = _world.AddAngularServoConstraint(bodyA, bodyB, relative, defaultSpring, passiveServo);
        ActiveConstraintCount++;
        ActiveServoCount++;
        if (_lastDrive is { } drive)
            UpdateJointServo(j, drive);
    }

    private void RemoveJoint(int j)
    {
        ref var joint = ref _joints[j];
        if (joint.AngularServo.IsValid)
            ActiveServoCount--;
        Remove(ref joint.AngularServo);
        Remove(ref joint.TwistLimit);
        Remove(ref joint.SwingLimit);
        Remove(ref joint.BallSocket);

        void Remove(ref PhysicsConstraintId id)
        {
            if (!id.IsValid) return;
            _world.RemoveConstraint(id);
            id = default;
            ActiveConstraintCount--;
        }
    }

    private void RemoveRootServos()
    {
        if (_rootAngularServo.IsValid)
        {
            _world.RemoveConstraint(_rootAngularServo);
            _rootAngularServo = default;
            ActiveConstraintCount--;
            ActiveServoCount--;
        }
        if (_rootLinearServo.IsValid)
        {
            _world.RemoveConstraint(_rootLinearServo);
            _rootLinearServo = default;
            ActiveConstraintCount--;
            ActiveServoCount--;
        }
        _rootDriveBodyIndex = -1;
    }
}
