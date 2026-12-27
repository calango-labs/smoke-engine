using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Physics;

/// <summary>Physics fidelity tier for active ragdolls based on camera distance.</summary>
public enum RagdollLodTier : byte
{
    Full = 0,
    Reduced = 1,
    Sleep = 2
}

/// <summary>Result of evaluating the LIPM extrapolated Capture Point (XCoM) for fall/roll decisions.</summary>
public readonly record struct RagdollCapturePointState(
    Vector3 ExtrapolatedCom,
    float StabilityMarginMeters,
    bool InstantFallTriggered,
    bool ShouldRollRecovery);

/// <summary>
/// Articulated 11-bone humanoid active ragdoll built on BepuPhysics constraints and angular servos.
/// Supports zero-allocation target-pose tracking, localized hit weakening, stumble-to-death fade,
/// falling brace reflexes, and settled orientation classification.
/// </summary>
public sealed class RagdollRig : IDisposable
{
    public const int BoneCount = RagdollMotorProfile.BoneCount;
    private const int JointCount = 10;
    private const float NeckBaseDamping = 16f;
    private const float NeckBaseMaxTorque = 12f;
    private const float NeckLimpDamping = 48f;
    private const float NeckLimpMaxTorque = 42f;

    /// <summary>Reserves the world bookkeeping needed when activating pooled rigs.</summary>
    public static void Reserve(PhysicsWorld world, int rigCount) =>
        world.ReserveArticulatedBodies(rigCount * BoneCount, rigCount * (JointCount * 4 + 1));

    private static readonly BoneSpec[] s_boneSpecs =
    [
        // Pelvis (0)
        new(IsBox: true, HalfWidth: 0.15f, HalfHeight: 0.09f, HalfDepth: 0.11f, Radius: 0f, CylinderLength: 0f, Mass: 14.0f, LocalPos: new(0f, 0.96f, 0f)),
        // Chest (1)
        new(IsBox: true, HalfWidth: 0.17f, HalfHeight: 0.18f, HalfDepth: 0.11f, Radius: 0f, CylinderLength: 0f, Mass: 22.0f, LocalPos: new(0f, 1.28f, 0f)),
        // Head (2)
        new(IsBox: false, HalfWidth: 0f, HalfHeight: 0f, HalfDepth: 0f, Radius: 0.105f, CylinderLength: 0.08f, Mass: 5.0f, LocalPos: new(0f, 1.625f, 0f)),
        // LeftUpperArm (3)
        new(IsBox: false, HalfWidth: 0f, HalfHeight: 0f, HalfDepth: 0f, Radius: 0.055f, CylinderLength: 0.20f, Mass: 2.8f, LocalPos: new(0.24f, 1.29f, 0f)),
        // LeftForearm (4)
        new(IsBox: false, HalfWidth: 0f, HalfHeight: 0f, HalfDepth: 0f, Radius: 0.048f, CylinderLength: 0.20f, Mass: 2.0f, LocalPos: new(0.24f, 0.99f, 0f)),
        // RightUpperArm (5)
        new(IsBox: false, HalfWidth: 0f, HalfHeight: 0f, HalfDepth: 0f, Radius: 0.055f, CylinderLength: 0.20f, Mass: 2.8f, LocalPos: new(-0.24f, 1.29f, 0f)),
        // RightForearm (6)
        new(IsBox: false, HalfWidth: 0f, HalfHeight: 0f, HalfDepth: 0f, Radius: 0.048f, CylinderLength: 0.20f, Mass: 2.0f, LocalPos: new(-0.24f, 0.99f, 0f)),
        // LeftThigh (7)
        new(IsBox: false, HalfWidth: 0f, HalfHeight: 0f, HalfDepth: 0f, Radius: 0.075f, CylinderLength: 0.26f, Mass: 8.5f, LocalPos: new(0.105f, 0.67f, 0f)),
        // LeftShin (8)
        new(IsBox: false, HalfWidth: 0f, HalfHeight: 0f, HalfDepth: 0f, Radius: 0.060f, CylinderLength: 0.30f, Mass: 5.2f, LocalPos: new(0.105f, 0.23f, 0f)),
        // RightThigh (9)
        new(IsBox: false, HalfWidth: 0f, HalfHeight: 0f, HalfDepth: 0f, Radius: 0.075f, CylinderLength: 0.26f, Mass: 8.5f, LocalPos: new(-0.105f, 0.67f, 0f)),
        // RightShin (10)
        new(IsBox: false, HalfWidth: 0f, HalfHeight: 0f, HalfDepth: 0f, Radius: 0.060f, CylinderLength: 0.30f, Mass: 5.2f, LocalPos: new(-0.105f, 0.23f, 0f))
    ];

    private static readonly JointSpec[] s_jointSpecs =
    [
        // Pelvis -> Chest (spine)
        new(RagdollBone.Pelvis, RagdollBone.Chest, new(0f, 0.115f, 0f), new(0f, -0.205f, 0f),
            Vector3.UnitY, Vector3.UnitY, 0.65f, Vector3.UnitY, Vector3.UnitZ, -0.55f, 0.55f),
        // Chest -> Head (neck)
        new(RagdollBone.Chest, RagdollBone.Head, new(0f, 0.19f, 0f), new(0f, -0.155f, 0f),
            Vector3.UnitY, Vector3.UnitY, 0.75f, Vector3.UnitY, Vector3.UnitZ, -1.10f, 1.10f),
        // Chest -> LeftUpperArm (shoulder)
        new(RagdollBone.Chest, RagdollBone.LeftUpperArm, new(0.22f, 0.15f, 0f), new(-0.02f, 0.14f, 0f),
            Vector3.Normalize(new(0.4f, -0.8f, 0.4f)), -Vector3.UnitY, 1.65f, -Vector3.UnitY, Vector3.UnitZ, -1.20f, 1.20f, 1.15f),
        // LeftUpperArm -> LeftForearm (elbow)
        new(RagdollBone.LeftUpperArm, RagdollBone.LeftForearm, new(0f, -0.15f, 0f), new(0f, 0.15f, 0f),
            Vector3.Normalize(new(0f, -0.5f, 0.8660254f)), -Vector3.UnitY, 1.15f, -Vector3.UnitY, Vector3.UnitZ, -0.35f, 0.35f),
        // Chest -> RightUpperArm (shoulder)
        new(RagdollBone.Chest, RagdollBone.RightUpperArm, new(-0.22f, 0.15f, 0f), new(0.02f, 0.14f, 0f),
            Vector3.Normalize(new(-0.4f, -0.8f, 0.4f)), -Vector3.UnitY, 1.65f, -Vector3.UnitY, Vector3.UnitZ, -1.20f, 1.20f, 1.15f),
        // RightUpperArm -> RightForearm (elbow)
        new(RagdollBone.RightUpperArm, RagdollBone.RightForearm, new(0f, -0.15f, 0f), new(0f, 0.15f, 0f),
            Vector3.Normalize(new(0f, -0.5f, 0.8660254f)), -Vector3.UnitY, 1.15f, -Vector3.UnitY, Vector3.UnitZ, -0.35f, 0.35f),
        // Pelvis -> LeftThigh (hip)
        new(RagdollBone.Pelvis, RagdollBone.LeftThigh, new(0.105f, -0.08f, 0f), new(0f, 0.21f, 0f),
            Vector3.Normalize(new(0.15f, -0.92f, 0.36f)), -Vector3.UnitY, 1.25f, -Vector3.UnitY, Vector3.UnitZ, -0.55f, 0.55f),
        // LeftThigh -> LeftShin (knee)
        new(RagdollBone.LeftThigh, RagdollBone.LeftShin, new(0f, -0.22f, 0f), new(0f, 0.22f, 0f),
            Vector3.Normalize(new(0f, -0.5f, -0.8660254f)), -Vector3.UnitY, 1.10f, -Vector3.UnitY, Vector3.UnitZ, -0.25f, 0.25f),
        // Pelvis -> RightThigh (hip)
        new(RagdollBone.Pelvis, RagdollBone.RightThigh, new(-0.105f, -0.08f, 0f), new(0f, 0.21f, 0f),
            Vector3.Normalize(new(-0.15f, -0.92f, 0.36f)), -Vector3.UnitY, 1.25f, -Vector3.UnitY, Vector3.UnitZ, -0.55f, 0.55f),
        // RightThigh -> RightShin (knee)
        new(RagdollBone.RightThigh, RagdollBone.RightShin, new(0f, -0.22f, 0f), new(0f, 0.22f, 0f),
            Vector3.Normalize(new(0f, -0.5f, -0.8660254f)), -Vector3.UnitY, 1.10f, -Vector3.UnitY, Vector3.UnitZ, -0.25f, 0.25f)
    ];

    private readonly PhysicsWorld _world;
    private readonly PhysicsBodyId[] _bodies = new PhysicsBodyId[BoneCount];
    private readonly JointConstraints[] _joints = new JointConstraints[JointCount];
    private readonly PhysicsBodyState[] _cachedStates = new PhysicsBodyState[BoneCount];
    private readonly Quaternion[] _lastTargetRotations = new Quaternion[BoneCount];
    private readonly Quaternion[] _scratchTargetRotations = new Quaternion[BoneCount];
    private readonly float[] _hitWeakening = new float[BoneCount];
    private readonly float[] _hitRecoveryRates = new float[BoneCount];

    private RagdollMotorProfile _lastProfile = RagdollMotorProfile.ActiveLocomotion;
    private bool _hasTargetPose;
    private bool _isDying;
    private float _deathElapsed;
    private float _deathFadeDuration;
    private float _deathStrengthMultiplier = 1f;
    private float _settledTimer;
    private bool _instantFallCut;
    private bool _neckDampingHigh;
    private Vector3 _comVelocity;
    private Vector3 _supportCenter;
    private bool _disposed;

    public RagdollRig(PhysicsWorld world, Vector3 rootPosition, Quaternion rootOrientation, uint collisionGroupId,
        ReadOnlySpan<RagdollBonePose> initialPose = default, uint absentBones = 0) : this(world, collisionGroupId)
    {
        Activate(rootPosition, rootOrientation, initialPose, absentBones);
    }

    /// <summary>Preallocates a parked rig that owns no bodies or constraints until activated.</summary>
    public RagdollRig(PhysicsWorld world, uint collisionGroupId)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentOutOfRangeException.ThrowIfZero(collisionGroupId);
        _world = world;
        CollisionGroupId = collisionGroupId;
    }

    public void Activate(Vector3 rootPosition, Quaternion rootOrientation,
        ReadOnlySpan<RagdollBonePose> initialPose = default, uint absentBones = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateFinite(rootPosition, nameof(rootPosition));
        var unitOrientation = ValidateUnitQuaternion(rootOrientation, nameof(rootOrientation));
        var world = _world;
        if (!initialPose.IsEmpty && initialPose.Length != BoneCount)
            throw new ArgumentException($"Expected {BoneCount} bone poses.", nameof(initialPose));
        if ((absentBones & 3u) != 0)
            throw new ArgumentOutOfRangeException(nameof(absentBones), "The pelvis and chest are required.");

        Deactivate();
        ResetReflexes();
        try
        {
            for (var i = 0; i < BoneCount; i++)
            {
                if ((absentBones & (1u << i)) != 0)
                    continue;

                ref readonly var spec = ref s_boneSpecs[i];
                var state = !initialPose.IsEmpty && initialPose[i].Body.Orientation != default
                    ? initialPose[i].Body
                    : new PhysicsBodyState(rootPosition + Vector3.Transform(spec.LocalPos, unitOrientation),
                        unitOrientation, Vector3.Zero, Vector3.Zero);
                var filter = CollisionFilter.ForRagdoll(CollisionGroupId);
                // Restrict expensive CCD to core trunk/head bones; peripheral limbs rely on joint limits.
                var useCcd = !initialPose.IsEmpty && i <= (int)RagdollBone.Head;
                _bodies[i] = spec.IsBox
                    ? world.AddDynamicBox(new Vector3(spec.HalfWidth * 2f, spec.HalfHeight * 2f, spec.HalfDepth * 2f),
                        state.Position, state.Orientation, spec.Mass, filter, continuousCollision: useCcd)
                    : world.AddDynamicCapsule(spec.Radius, spec.CylinderLength, state.Position, state.Orientation,
                        spec.Mass, filter, continuousCollision: useCcd);
                world.SetBodyVelocity(_bodies[i], state.LinearVelocity, state.AngularVelocity);
                _lastTargetRotations[i] = state.Orientation;
                _cachedStates[i] = state;
            }

            var spring = new JointSpringSettings(_lastProfile.SpringFrequency, _lastProfile.DampingRatio);
            var servo = new JointServoSettings(_lastProfile.MaximumSpeed, 0f, _lastProfile.MaxTorque);
            for (var j = 0; j < JointCount; j++)
            {
                ref readonly var joint = ref s_jointSpecs[j];
                var parent = (int)joint.Parent;
                var child = (int)joint.Child;
                var bodyA = _bodies[parent];
                var bodyB = _bodies[child];
                if (bodyA == default || bodyB == default)
                    continue;

                var a = _cachedStates[parent];
                var b = _cachedStates[child];
                var offsetA = joint.LocalOffsetA;
                var offsetB = joint.LocalOffsetB;
                if (!initialPose.IsEmpty && initialPose[child].Body.Orientation != default)
                {
                    var pivot = initialPose[child].JointPosition;
                    offsetA = Vector3.Transform(pivot - a.Position, Quaternion.Conjugate(a.Orientation));
                    offsetB = Vector3.Transform(pivot - b.Position, Quaternion.Conjugate(b.Orientation));
                }
                var relative = Quaternion.Normalize(Quaternion.Conjugate(a.Orientation) * b.Orientation);
                var twistBasis = CreateTwistBasis(joint.TwistAxis, joint.TwistZeroAxis);
                _joints[j].BallSocket = world.AddBallSocketConstraint(bodyA, bodyB, offsetA, offsetB);
                _joints[j].SwingLimit = world.AddSwingLimitConstraint(bodyA, bodyB, joint.SwingAxisA, joint.SwingAxisB, joint.MaxSwingAngle);
                _joints[j].TwistLimit = world.AddTwistLimitConstraint(bodyA, bodyB, twistBasis, twistBasis, joint.MinTwistAngle, joint.MaxTwistAngle);
                _joints[j].AngularServo = world.AddAngularServoConstraint(bodyA, bodyB, relative, spring, servo);
                // The neck still needs passive resistance after the pose servo fades to zero.
                if (joint.Child == RagdollBone.Head)
                    _joints[j].AngularDamping = world.AddAngularDampingConstraint(bodyA, bodyB, damping: NeckBaseDamping, maximumTorque: NeckBaseMaxTorque);
                UpdateDirectionalSwing(j);
            }

            _hasTargetPose = !initialPose.IsEmpty;
            UpdateDerivedKinematics();
        }
        catch
        {
            Deactivate();
            throw;
        }
    }

    public uint CollisionGroupId { get; }
    public Vector3 CenterOfMass { get; private set; }
    public float HorizontalComOffsetFromFeet { get; private set; }
    public bool IsBracingForImpact { get; private set; }
    public bool IsSettled { get; private set; }
    public RagdollLyingOrientation LyingOrientation { get; private set; }
    public RagdollLodTier ActiveLodTier { get; private set; }
    public bool IsInstantFallCutActive => _instantFallCut;
    public float CurrentMotorMultiplier => _deathStrengthMultiplier;
    public bool IsStumblingToDeath => _isDying;
    public bool IsIntact => !_bodies.AsSpan().Contains(default(PhysicsBodyId));

    public bool IsAwake
    {
        get
        {
            foreach (var body in _bodies)
                if (body != default && _world.IsBodyAwake(body))
                    return true;
            return false;
        }
    }

    /// <summary>Removes all constraints attached to the segment before retiring its collider.</summary>
    public void RemoveBone(RagdollBone bone)
    {
        var body = GetBoneBodyId(bone);
        ArgumentOutOfRangeException.ThrowIfLessThan((int)bone, (int)RagdollBone.Head);
        if (body == default)
            return;
        for (var j = 0; j < JointCount; j++)
            if (s_jointSpecs[j].Parent == bone || s_jointSpecs[j].Child == bone)
                RemoveJoint(j);
        _world.RemoveBody(body);
        _bodies[(int)bone] = default;
        _cachedStates[(int)bone] = default;
    }

    /// <summary>Gets the current <see cref="PhysicsBodyId"/> backing <paramref name="bone"/>.</summary>
    public PhysicsBodyId GetBoneBodyId(RagdollBone bone)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var index = (int)bone;
        if ((uint)index >= BoneCount)
            throw new ArgumentOutOfRangeException(nameof(bone));
        return _bodies[index];
    }

    /// <summary>Gets the most recently observed or live state for <paramref name="bone"/>.</summary>
    public PhysicsBodyState GetBoneState(RagdollBone bone)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var index = (int)bone;
        if ((uint)index >= BoneCount)
            throw new ArgumentOutOfRangeException(nameof(bone));
        return _bodies[index] == default ? default : _world.GetBodyState(_bodies[index]);
    }

    /// <summary>Copies all 11 bone states into <paramref name="destination"/> without heap allocation.</summary>
    public void ReadBoneStates(Span<PhysicsBodyState> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (destination.Length < BoneCount)
            throw new ArgumentException($"Expected at least {BoneCount} bone state slots.", nameof(destination));
        for (var i = 0; i < BoneCount; i++)
            destination[i] = GetBoneState((RagdollBone)i);
    }

    /// <summary>Gets the local hit weakening factor in [0, 1] currently applied to <paramref name="bone"/>.</summary>
    public float GetBoneHitWeakening(RagdollBone bone)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var index = (int)bone;
        if ((uint)index >= BoneCount)
            throw new ArgumentOutOfRangeException(nameof(bone));
        return _hitWeakening[index];
    }

    /// <summary>Drives all 10 joint angular servos toward <paramref name="targetBoneWorldRotations"/> with zero heap allocations.</summary>
    public void SetTargetPose(ReadOnlySpan<Quaternion> targetBoneWorldRotations, in RagdollMotorProfile profile)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (targetBoneWorldRotations.Length < BoneCount)
            throw new ArgumentException($"Expected at least {BoneCount} target rotations.", nameof(targetBoneWorldRotations));

        for (var i = 0; i < BoneCount; i++)
        {
            if (_bodies[i] != default)
                _lastTargetRotations[i] = ValidateUnitQuaternion(targetBoneWorldRotations[i], nameof(targetBoneWorldRotations));
        }
        _lastProfile = profile;
        _hasTargetPose = true;

        ApplyServoTargets(_lastTargetRotations, in profile);
    }

    /// <summary>Applies a localized physical impulse at <paramref name="worldHitPoint"/> and temporarily softens the struck bone's muscle.</summary>
    public void ApplyHitImpulse(
        RagdollBone bone,
        Vector3 impulse,
        Vector3 worldHitPoint,
        float stiffnessDrop = 0.75f,
        float recoverySeconds = 0.45f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var index = (int)bone;
        if ((uint)index >= BoneCount)
            throw new ArgumentOutOfRangeException(nameof(bone));
        ArgumentOutOfRangeException.ThrowIfNotNormalized(stiffnessDrop);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(recoverySeconds);

        for (var i = 0; i < BoneCount; i++)
            if (_bodies[i] != default)
                _world.WakeBody(_bodies[i]);

        if (_bodies[index] == default)
            index = (int)RagdollBone.Chest;
        _world.ApplyImpulseAtPoint(_bodies[index], impulse, worldHitPoint);
        _hitWeakening[index] = MathF.Max(_hitWeakening[index], stiffnessDrop);
        _hitRecoveryRates[index] = recoverySeconds > 1e-4f ? stiffnessDrop / recoverySeconds : float.MaxValue;
        _settledTimer = 0f;
        IsSettled = false;
        LyingOrientation = RagdollLyingOrientation.None;

        if (_hasTargetPose)
            ApplyServoTargets(_lastTargetRotations, in _lastProfile);
    }

    /// <summary>Starts a progressive motor fade from current strength down to limp over <paramref name="fadeDurationSeconds"/>.</summary>
    public void BeginStumbleToDeath(float fadeDurationSeconds = 0.65f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(fadeDurationSeconds);

        _isDying = true;
        _deathElapsed = 0f;
        _deathFadeDuration = fadeDurationSeconds;
        if (fadeDurationSeconds <= 1e-4f)
            _deathStrengthMultiplier = 0f;

        for (var i = 0; i < BoneCount; i++)
            if (_bodies[i] != default)
                _world.WakeBody(_bodies[i]);

        ApplyServoTargets(_lastTargetRotations, in _lastProfile);
    }

    /// <summary>Advances muscle recovery, death fade, falling brace detection, COM metrics, and settled classification.</summary>
    public void StepReflexes(float deltaSeconds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(deltaSeconds);

        var anyTimerChanged = false;
        for (var i = 0; i < BoneCount; i++)
        {
            if (_hitWeakening[i] > 0f)
            {
                _hitWeakening[i] = MathF.Max(0f, _hitWeakening[i] - _hitRecoveryRates[i] * deltaSeconds);
                anyTimerChanged = true;
            }
        }

        if (_isDying && _deathStrengthMultiplier > 0f)
        {
            _deathElapsed += deltaSeconds;
            _deathStrengthMultiplier = _deathFadeDuration > 1e-4f
                ? Math.Clamp(1f - _deathElapsed / _deathFadeDuration, 0f, 1f)
                : 0f;
            anyTimerChanged = true;
        }

        UpdateDerivedKinematics();
        for (var j = 0; j < JointCount; j++)
            UpdateDirectionalSwing(j);

        ref readonly var pelvis = ref _cachedStates[(int)RagdollBone.Pelvis];
        ref readonly var chest = ref _cachedStates[(int)RagdollBone.Chest];

        var wasBracing = IsBracingForImpact;
        if (_deathStrengthMultiplier > 0.15f &&
            pelvis.LinearVelocity.Y < -1.5f &&
            _world.Raycast(
                pelvis.Position,
                -Vector3.UnitY,
                1.6f,
                CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic,
                out _))
        {
            IsBracingForImpact = true;
        }
        else
        {
            IsBracingForImpact = false;
        }

        if (anyTimerChanged || IsBracingForImpact || wasBracing != IsBracingForImpact)
        {
            ApplyServoTargets(_lastTargetRotations, in _lastProfile);
        }

        const float linearThresholdSq = 0.15f * 0.15f;
        const float angularThresholdSq = 0.35f * 0.35f;

        var allBonesSlow = true;
        foreach (var state in _cachedStates)
        {
            if (state.LinearVelocity.LengthSquared() >= linearThresholdSq ||
                state.AngularVelocity.LengthSquared() >= angularThresholdSq)
            {
                allBonesSlow = false;
                break;
            }
        }

        if (allBonesSlow)
        {
            _settledTimer += deltaSeconds;
            if (_settledTimer >= 0.35f)
            {
                IsSettled = true;
                var chestForwardY = Vector3.Transform(Vector3.UnitZ, chest.Orientation).Y;
                var pelvisForwardY = Vector3.Transform(Vector3.UnitZ, pelvis.Orientation).Y;
                LyingOrientation = 0.5f * (chestForwardY + pelvisForwardY) >= 0f
                    ? RagdollLyingOrientation.FaceUp
                    : RagdollLyingOrientation.FaceDown;
            }
        }
        else
        {
            _settledTimer = 0f;
            IsSettled = false;
            LyingOrientation = RagdollLyingOrientation.None;
        }
    }

    /// <summary>Repositions all 11 bodies and resets reflex state so an existing rig instance can be reused from a pool.</summary>
    public void ResetToPose(Vector3 rootPosition, Quaternion rootOrientation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateFinite(rootPosition, nameof(rootPosition));
        var unitOrientation = ValidateUnitQuaternion(rootOrientation, nameof(rootOrientation));

        for (var i = 0; i < BoneCount; i++)
        {
            ref readonly var spec = ref s_boneSpecs[i];
            var worldPos = rootPosition + Vector3.Transform(spec.LocalPos, unitOrientation);
            if (_bodies[i] != default)
                _world.SetBodyPose(_bodies[i], worldPos, unitOrientation, resetVelocity: true);
            _lastTargetRotations[i] = unitOrientation;
        }

        ResetReflexes();
        ApplyServoTargets(_lastTargetRotations, in _lastProfile);
        UpdateDerivedKinematics();
    }

    private void ResetReflexes()
    {
        Array.Clear(_hitWeakening);
        Array.Clear(_hitRecoveryRates);
        _lastProfile = RagdollMotorProfile.ActiveLocomotion;
        _hasTargetPose = false;
        _isDying = false;
        _deathElapsed = 0f;
        _deathFadeDuration = 0f;
        _deathStrengthMultiplier = 1f;
        _settledTimer = 0f;
        _instantFallCut = false;
        _comVelocity = Vector3.Zero;
        _supportCenter = Vector3.Zero;
        ActiveLodTier = RagdollLodTier.Full;
        IsBracingForImpact = false;
        IsSettled = false;
        LyingOrientation = RagdollLyingOrientation.None;
    }

    /// <summary>Evaluates the target <see cref="RagdollLodTier"/> from camera distance in metres.</summary>
    public static RagdollLodTier EvaluateLodTier(float cameraDistanceMeters)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(cameraDistanceMeters);
        if (cameraDistanceMeters <= 15f)
            return RagdollLodTier.Full;
        return cameraDistanceMeters <= 25f ? RagdollLodTier.Reduced : RagdollLodTier.Sleep;
    }

    /// <summary>Applies a physics LOD tier to this rig's joint servos with zero allocations.</summary>
    public void ApplyLodTier(RagdollLodTier tier)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (ActiveLodTier == tier)
            return;
        ActiveLodTier = tier;
        ApplyServoTargets(_lastTargetRotations, in _lastProfile);
    }

    /// <summary>
    /// Returns a 16-bit self-collision bitmask with all 11 bone bits enabled except <paramref name="bone"/>
    /// and its immediate parent/child bones in the skeleton.
    /// </summary>
    public static ushort GetNonAdjacentCollisionMask(RagdollBone bone)
    {
        var index = (int)bone;
        if ((uint)index >= BoneCount)
            throw new ArgumentOutOfRangeException(nameof(bone));

        uint mask = (1u << BoneCount) - 1u;
        mask &= ~(1u << index);
        for (var j = 0; j < JointCount; j++)
        {
            ref readonly var joint = ref s_jointSpecs[j];
            if (joint.Parent == bone)
                mask &= ~(1u << (int)joint.Child);
            else if (joint.Child == bone)
                mask &= ~(1u << (int)joint.Parent);
        }
        return (ushort)mask;
    }

    /// <summary>
    /// Evaluates the Linear Inverted Pendulum (LIPM) Capture Point (XCoM) against support reach adjusted for payload mass.
    /// When stability margin drops below zero and <paramref name="applyInstantFallCut"/> is true, leg/hip servos cut instantly.
    /// </summary>
    public RagdollCapturePointState EvaluateCapturePoint(
        float maxStepReachMeters = 0.45f,
        float payloadMassKg = 0f,
        bool applyInstantFallCut = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxStepReachMeters);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(payloadMassKg);

        UpdateDerivedKinematics();

        var comHeight = MathF.Max(0.35f, CenterOfMass.Y - _supportCenter.Y);
        var omega0 = MathF.Sqrt(9.81f / comHeight);
        var xcom = CenterOfMass + _comVelocity / omega0;
        var effectiveReach = maxStepReachMeters / (1f + payloadMassKg * 0.012f);

        var dx = xcom.X - _supportCenter.X;
        var dz = xcom.Z - _supportCenter.Z;
        var margin = effectiveReach - MathF.Sqrt(dx * dx + dz * dz);
        var instantFall = margin < 0f;
        var horizSpeed = MathF.Sqrt(_comVelocity.X * _comVelocity.X + _comVelocity.Z * _comVelocity.Z);
        var shouldRoll = horizSpeed >= 3.5f;

        if (applyInstantFallCut && instantFall && !_instantFallCut)
        {
            _instantFallCut = true;
            ApplyServoTargets(_lastTargetRotations, in _lastProfile);
        }

        return new RagdollCapturePointState(xcom, margin, instantFall, shouldRoll);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Deactivate();
    }

    /// <summary>Removes the rig from the world and retains its buffers for reuse.</summary>
    public void Deactivate()
    {
        for (var j = 0; j < JointCount; j++)
            RemoveJoint(j);
        _neckDampingHigh = false;

        for (var i = 0; i < BoneCount; i++)
        {
            if (_bodies[i] != default)
            {
                _world.RemoveBody(_bodies[i]);
                _bodies[i] = default;
                _cachedStates[i] = default;
            }
        }
    }

    private void RemoveJoint(int index)
    {
        ref var joint = ref _joints[index];
        if (joint.AngularDamping.IsValid) _world.RemoveConstraint(joint.AngularDamping);
        if (joint.AngularServo.IsValid) _world.RemoveConstraint(joint.AngularServo);
        if (joint.TwistLimit.IsValid) _world.RemoveConstraint(joint.TwistLimit);
        if (joint.SwingLimit.IsValid) _world.RemoveConstraint(joint.SwingLimit);
        if (joint.BallSocket.IsValid) _world.RemoveConstraint(joint.BallSocket);
        joint = default;
    }

    private void ApplyServoTargets(ReadOnlySpan<Quaternion> baseTargets, in RagdollMotorProfile profile)
    {
        baseTargets[..BoneCount].CopyTo(_scratchTargetRotations);

        if (IsBracingForImpact)
        {
            var chestRot = _scratchTargetRotations[(int)RagdollBone.Chest];
            var leftShoulderBrace = Quaternion.Normalize(
                chestRot * Quaternion.CreateFromYawPitchRoll(-0.25f, -0.95f, 0.2f));
            var rightShoulderBrace = Quaternion.Normalize(
                chestRot * Quaternion.CreateFromYawPitchRoll(0.25f, -0.95f, -0.2f));
            var elbowBraceOffset = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -0.75f);

            _scratchTargetRotations[(int)RagdollBone.LeftUpperArm] = leftShoulderBrace;
            _scratchTargetRotations[(int)RagdollBone.RightUpperArm] = rightShoulderBrace;
            _scratchTargetRotations[(int)RagdollBone.LeftForearm] = Quaternion.Normalize(leftShoulderBrace * elbowBraceOffset);
            _scratchTargetRotations[(int)RagdollBone.RightForearm] = Quaternion.Normalize(rightShoulderBrace * elbowBraceOffset);
        }

        for (var j = 0; j < JointCount; j++)
        {
            if (!_joints[j].AngularServo.IsValid)
                continue;
            ref readonly var spec = ref s_jointSpecs[j];
            var parentTarget = _scratchTargetRotations[(int)spec.Parent];
            var childTarget = _scratchTargetRotations[(int)spec.Child];

            // Bepu AngularServo enforces OrientationB = TargetRelativeRotationLocalA * OrientationA in Bepu notation,
            // which corresponds to System.Numerics Quaternion.Conjugate(parentTarget) * childTarget.
            var targetRelative = Quaternion.Normalize(Quaternion.Conjugate(parentTarget) * childTarget);

            var childIndex = (int)spec.Child;
            var boneMult = profile.GetMultiplier(spec.Child);
            var hitFactor = 1f - _hitWeakening[childIndex];
            var effectiveStrength = Math.Clamp(profile.GlobalStrength * boneMult * hitFactor * _deathStrengthMultiplier, 0f, 1f);
            if (_instantFallCut && spec.Child is RagdollBone.LeftThigh or RagdollBone.LeftShin or RagdollBone.RightThigh or RagdollBone.RightShin)
                effectiveStrength = 0f;
            else if (ActiveLodTier == RagdollLodTier.Sleep)
                effectiveStrength = 0f;
            else if (ActiveLodTier == RagdollLodTier.Reduced &&
                     spec.Child is RagdollBone.LeftForearm or RagdollBone.RightForearm or RagdollBone.LeftShin or RagdollBone.RightShin)
                effectiveStrength *= 0.35f;

            var springFreq = MathF.Max(0.5f, profile.SpringFrequency * (0.2f + 0.8f * effectiveStrength));
            var maxTorque = effectiveStrength <= 1e-4f ? 0f : profile.MaxTorque * effectiveStrength;

            _world.UpdateAngularServo(
                _joints[j].AngularServo,
                targetRelative,
                new JointSpringSettings(springFreq, profile.DampingRatio),
                new JointServoSettings(profile.MaximumSpeed, 0f, maxTorque));
            if (spec.Child == RagdollBone.Head && _joints[j].AngularDamping.IsValid)
            {
                var shouldBoost = _isDying && _deathStrengthMultiplier <= 0.1f;
                if (shouldBoost != _neckDampingHigh)
                {
                    _neckDampingHigh = shouldBoost;
                    _world.UpdateAngularDampingConstraint(
                        _joints[j].AngularDamping,
                        shouldBoost ? NeckLimpDamping : NeckBaseDamping,
                        shouldBoost ? NeckLimpMaxTorque : NeckBaseMaxTorque);
                }
            }
        }
    }

    private void UpdateDirectionalSwing(int index)
    {
        ref readonly var joint = ref s_jointSpecs[index];
        if (joint.SideSwingAngle == 0f || !_joints[index].SwingLimit.IsValid)
            return;

        var parentRotation = _cachedStates[(int)joint.Parent].Orientation;
        var childRotation = _cachedStates[(int)joint.Child].Orientation;
        var relativeRotation = Quaternion.Conjugate(parentRotation) * childRotation;
        var childAxis = Vector3.Transform(joint.SwingAxisB, relativeRotation);
        // Bepu solves a circular cone. Select the ellipse's radius along the pose's azimuth once per fixed step.
        var limit = EllipticalSwingAngle(joint.SwingAxisA, childAxis, joint.MaxSwingAngle, joint.SideSwingAngle);
        _world.UpdateSwingLimit(_joints[index].SwingLimit, joint.SwingAxisA, joint.SwingAxisB, limit);
    }

    internal static float EllipticalSwingAngle(Vector3 coneAxis, Vector3 childAxis, float forwardAngle, float sideAngle)
    {
        var side = Vector3.Normalize(Vector3.Cross(coneAxis, Vector3.UnitZ));
        var forward = Vector3.Cross(side, coneAxis);
        var x = Vector3.Dot(childAxis, forward);
        var y = Vector3.Dot(childAxis, side);
        var lengthSquared = x * x + y * y;
        if (lengthSquared < 1e-8f)
            return MathF.Min(forwardAngle, sideAngle);

        return MathF.Sqrt(lengthSquared / (x * x / (forwardAngle * forwardAngle) + y * y / (sideAngle * sideAngle)));
    }

    private void UpdateDerivedKinematics()
    {
        var weightedSum = Vector3.Zero;
        var weightedVel = Vector3.Zero;
        var totalMass = 0f;
        for (var i = 0; i < BoneCount; i++)
        {
            if (_bodies[i] == default)
                continue;
            var state = _world.GetBodyState(_bodies[i]);
            _cachedStates[i] = state;
            var mass = s_boneSpecs[i].Mass;
            weightedSum += state.Position * mass;
            weightedVel += state.LinearVelocity * mass;
            totalMass += mass;
        }

        CenterOfMass = weightedSum / totalMass;
        _comVelocity = weightedVel / totalMass;

        ref readonly var leftShin = ref _cachedStates[(int)RagdollBone.LeftShin];
        ref readonly var rightShin = ref _cachedStates[(int)RagdollBone.RightShin];
        var leftFootPos = leftShin.Position + Vector3.Transform(new Vector3(0f, -0.21f, 0f), leftShin.Orientation);
        var rightFootPos = rightShin.Position + Vector3.Transform(new Vector3(0f, -0.21f, 0f), rightShin.Orientation);
        var feetMidpoint = leftShin.Orientation == default ? rightFootPos
            : rightShin.Orientation == default ? leftFootPos : 0.5f * (leftFootPos + rightFootPos);
        if (leftShin.Orientation == default && rightShin.Orientation == default)
            feetMidpoint = _cachedStates[(int)RagdollBone.Pelvis].Position - new Vector3(0f, 0.9f, 0f);

        _supportCenter = feetMidpoint;
        var dx = CenterOfMass.X - feetMidpoint.X;
        var dz = CenterOfMass.Z - feetMidpoint.Z;
        HorizontalComOffsetFromFeet = MathF.Sqrt(dx * dx + dz * dz);
    }

    private static Quaternion CreateTwistBasis(Vector3 twistAxis, Vector3 zeroAngleAxis)
    {
        var z = Vector3.Normalize(twistAxis);
        var x = zeroAngleAxis - Vector3.Dot(zeroAngleAxis, z) * z;
        if (x.LengthSquared() <= 1e-6f)
        {
            var fallback = MathF.Abs(z.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            x = fallback - Vector3.Dot(fallback, z) * z;
        }
        x = Vector3.Normalize(x);
        var y = Vector3.Normalize(Vector3.Cross(z, x));

        var matrix = new Matrix4x4(
            x.X, x.Y, x.Z, 0f,
            y.X, y.Y, y.Z, 0f,
            z.X, z.Y, z.Z, 0f,
            0f, 0f, 0f, 1f);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(matrix));
    }

    private static void ValidateFinite(Vector3 value, string paramName)
    {
        if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z))
            throw new ArgumentException("Vector components must be finite.", paramName);
    }

    private static Quaternion ValidateUnitQuaternion(Quaternion q, string paramName)
    {
        if (!float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W) ||
            MathF.Abs(q.Length() - 1f) > 1e-3f)
        {
            throw new ArgumentException("Orientation must be a finite unit quaternion.", paramName);
        }
        return Quaternion.Normalize(q);
    }

    private readonly record struct BoneSpec(
        bool IsBox,
        float HalfWidth,
        float HalfHeight,
        float HalfDepth,
        float Radius,
        float CylinderLength,
        float Mass,
        Vector3 LocalPos);

    private readonly record struct JointSpec(
        RagdollBone Parent,
        RagdollBone Child,
        Vector3 LocalOffsetA,
        Vector3 LocalOffsetB,
        Vector3 SwingAxisA,
        Vector3 SwingAxisB,
        float MaxSwingAngle,
        Vector3 TwistAxis,
        Vector3 TwistZeroAxis,
        float MinTwistAngle,
        float MaxTwistAngle,
        float SideSwingAngle = 0f);

    private struct JointConstraints
    {
        public PhysicsConstraintId BallSocket;
        public PhysicsConstraintId SwingLimit;
        public PhysicsConstraintId TwistLimit;
        public PhysicsConstraintId AngularServo;
        public PhysicsConstraintId AngularDamping;
    }
}
