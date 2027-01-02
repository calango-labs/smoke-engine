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
    private const float LimitReliefSeconds = 0.5f;
    private const float NeckBaseDamping = 16f;
    private const float NeckBaseMaxTorque = 12f;
    private const float NeckLimpDamping = 48f;
    private const float NeckLimpMaxTorque = 42f;

    /// <summary>Reserves the world bookkeeping needed when activating pooled rigs.</summary>
    public static void Reserve(PhysicsWorld world, int rigCount) =>
        world.ReserveArticulatedBodies(rigCount * BoneCount, rigCount * (JointCount * 4 + 1));

    private static readonly JointSpec[] s_jointSpecs =
    [
        // Pelvis -> Chest (spine)
        new(RagdollBone.Pelvis, RagdollBone.Chest,
            Vector3.UnitY, Vector3.UnitY, 0.65f, Vector3.UnitY, Vector3.UnitZ, -0.55f, 0.55f),
        // Chest -> Head (neck)
        new(RagdollBone.Chest, RagdollBone.Head,
            Vector3.UnitY, Vector3.UnitY, 0.75f, Vector3.UnitY, Vector3.UnitZ, -1.10f, 1.10f),
        // Chest -> LeftUpperArm (shoulder)
        new(RagdollBone.Chest, RagdollBone.LeftUpperArm,
            Vector3.Normalize(new(0.4f, -0.8f, 0.4f)), -Vector3.UnitY, 1.65f, -Vector3.UnitY, Vector3.UnitZ, -1.20f, 1.20f, 1.15f),
        // LeftUpperArm -> LeftForearm (elbow)
        new(RagdollBone.LeftUpperArm, RagdollBone.LeftForearm,
            Vector3.Normalize(new(0f, -0.5f, 0.8660254f)), -Vector3.UnitY, 1.15f, -Vector3.UnitY, Vector3.UnitZ, -0.35f, 0.35f),
        // Chest -> RightUpperArm (shoulder)
        new(RagdollBone.Chest, RagdollBone.RightUpperArm,
            Vector3.Normalize(new(-0.4f, -0.8f, 0.4f)), -Vector3.UnitY, 1.65f, -Vector3.UnitY, Vector3.UnitZ, -1.20f, 1.20f, 1.15f),
        // RightUpperArm -> RightForearm (elbow)
        new(RagdollBone.RightUpperArm, RagdollBone.RightForearm,
            Vector3.Normalize(new(0f, -0.5f, 0.8660254f)), -Vector3.UnitY, 1.15f, -Vector3.UnitY, Vector3.UnitZ, -0.35f, 0.35f),
        // Pelvis -> LeftThigh (hip)
        new(RagdollBone.Pelvis, RagdollBone.LeftThigh,
            Vector3.Normalize(new(0.15f, -0.92f, 0.36f)), -Vector3.UnitY, 1.25f, -Vector3.UnitY, Vector3.UnitZ, -0.55f, 0.55f),
        // LeftThigh -> LeftShin (knee)
        new(RagdollBone.LeftThigh, RagdollBone.LeftShin,
            Vector3.Normalize(new(0f, -0.5f, -0.8660254f)), -Vector3.UnitY, 1.10f, -Vector3.UnitY, Vector3.UnitZ, -0.25f, 0.25f),
        // Pelvis -> RightThigh (hip)
        new(RagdollBone.Pelvis, RagdollBone.RightThigh,
            Vector3.Normalize(new(-0.15f, -0.92f, 0.36f)), -Vector3.UnitY, 1.25f, -Vector3.UnitY, Vector3.UnitZ, -0.55f, 0.55f),
        // RightThigh -> RightShin (knee)
        new(RagdollBone.RightThigh, RagdollBone.RightShin,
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

    private RagdollShape _shape = RagdollShape.Average;
    private RagdollMotorProfile _lastProfile = RagdollMotorProfile.ActiveLocomotion;
    private bool _hasTargetPose;
    private bool _isDying;
    private float _deathElapsed;
    private float _deathFadeDuration;
    private float _deathStrengthMultiplier = 1f;
    private float _settledTimer;
    private float _limitRelief;
    private bool _instantFallCut;
    private bool _neckDampingHigh;
    private Vector3 _comVelocity;
    private Vector3 _supportCenter;
    private bool _disposed;

    public RagdollRig(PhysicsWorld world, Vector3 rootPosition, Quaternion rootOrientation, uint collisionGroupId,
        ReadOnlySpan<RagdollBonePose> initialPose = default, uint absentBones = 0, RagdollShape? shape = null) : this(world, collisionGroupId)
    {
        Activate(rootPosition, rootOrientation, initialPose, absentBones, shape);
    }

    /// <summary>Preallocates a parked rig that owns no bodies or constraints until activated.</summary>
    public RagdollRig(PhysicsWorld world, uint collisionGroupId)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentOutOfRangeException.ThrowIfZero(collisionGroupId);
        _world = world;
        CollisionGroupId = collisionGroupId;
    }

    /// <summary>Adds the body to the world, in place of the one of an earlier activation.</summary>
    /// <param name="rootPosition">The point on the ground below the character.</param>
    /// <param name="rootOrientation">The direction the character faces.</param>
    /// <param name="initialPose">The pose of each part, from the animation. The body stands up when empty.</param>
    /// <param name="absentBones">A bit per <see cref="RagdollBone"/> that the character lost.</param>
    /// <param name="shape">The proportions of the character. <see cref="RagdollShape.Average"/> when null.</param>
    public void Activate(Vector3 rootPosition, Quaternion rootOrientation,
        ReadOnlySpan<RagdollBonePose> initialPose = default, uint absentBones = 0, RagdollShape? shape = null)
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
        _shape = shape ?? RagdollShape.Average;
        try
        {
            for (var i = 0; i < BoneCount; i++)
            {
                if ((absentBones & (1u << i)) != 0)
                    continue;

                ref readonly var bone = ref _shape[i];
                var state = !initialPose.IsEmpty && initialPose[i].Body.Orientation != default
                    ? initialPose[i].Body
                    : new PhysicsBodyState(rootPosition + Vector3.Transform(bone.StandingPosition, unitOrientation),
                        unitOrientation, Vector3.Zero, Vector3.Zero);
                var filter = CollisionFilter.ForRagdoll(CollisionGroupId);
                // Restrict expensive CCD to core trunk/head bones; peripheral limbs rely on joint limits.
                var useCcd = !initialPose.IsEmpty && i <= (int)RagdollBone.Head;
                _bodies[i] = bone.Radius == 0f
                    ? world.AddDynamicBox(bone.HalfExtents * 2f, state.Position, state.Orientation, bone.Mass, filter, continuousCollision: useCcd)
                    : bone.FootLength > bone.Radius
                    ? world.AddDynamicCapsuleWithBox(bone.Radius, bone.CylinderLength, bone.Foot.Size, bone.Foot.Offset, state.Position, state.Orientation, bone.Mass, filter with { SeparatesGently = !initialPose.IsEmpty })
                    : world.AddDynamicCapsule(bone.Radius, bone.CylinderLength, state.Position, state.Orientation,
                        bone.Mass, filter, continuousCollision: useCcd);
                world.SetBodyVelocity(_bodies[i], state.LinearVelocity, state.AngularVelocity);
                _lastTargetRotations[i] = state.Orientation;
                _cachedStates[i] = state;
            }

            var spring = new JointSpringSettings(_lastProfile.SpringFrequency, _lastProfile.DampingRatio);
            var servo = new JointServoSettings(_lastProfile.MaximumSpeed, 0f, _lastProfile.MaxTorque * _shape.Strength);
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
                var offsetA = _shape[child].JointInParent;
                var offsetB = _shape[child].JointInBone;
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
                if (!initialPose.IsEmpty)
                    RelieveLimits(j, relative);
                _joints[j].AngularServo = world.AddAngularServoConstraint(bodyA, bodyB, relative, spring, servo);
                // The neck still needs passive resistance after the pose servo fades to zero.
                if (joint.Child == RagdollBone.Head)
                    _joints[j].AngularDamping = world.AddAngularDampingConstraint(bodyA, bodyB, damping: NeckBaseDamping * _shape.Strength, maximumTorque: NeckBaseMaxTorque * _shape.Strength);
                UpdateLimits(j);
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

    /// <summary>The proportions given to the last <see cref="Activate"/>.</summary>
    public RagdollShape Shape => _shape;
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
        _limitRelief = MathF.Max(0f, _limitRelief - deltaSeconds / LimitReliefSeconds);
        for (var j = 0; j < JointCount; j++)
            UpdateLimits(j);

        ref readonly var pelvis = ref _cachedStates[(int)RagdollBone.Pelvis];
        ref readonly var chest = ref _cachedStates[(int)RagdollBone.Chest];

        var wasBracing = IsBracingForImpact;
        if (_deathStrengthMultiplier > 0.15f &&
            pelvis.LinearVelocity.Y < -1.5f &&
            _world.Raycast(
                pelvis.Position,
                -Vector3.UnitY,
                0.9f * _shape.Height,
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

        if (_deathStrengthMultiplier == 0f)
            AbsorbSlowMotion(deltaSeconds);

        // A limb can rock on its round side, so its turning counts by how fast its ends move.
        const float slow = 0.15f;
        var allBonesSlow = true;
        for (var i = 0; i < BoneCount; i++)
        {
            ref readonly var state = ref _cachedStates[i];
            if (state.LinearVelocity.LengthSquared() >= slow * slow ||
                state.AngularVelocity.LengthSquared() * _shape[i].HalfHeight * _shape[i].HalfHeight >= slow * slow)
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

    /// <summary>Limp joints have no friction. Flesh stops the last swings of a limb, which would otherwise go on for minutes.</summary>
    private void AbsorbSlowMotion(float deltaSeconds)
    {
        // A body that still stands tips over slowly at first. Nothing may hold that back.
        var lowest = float.MaxValue;
        for (var i = 0; i < BoneCount; i++)
            if (_bodies[i] != default)
                lowest = MathF.Min(lowest, _cachedStates[i].Position.Y);
        if (CenterOfMass.Y - lowest > 0.15f * _shape.Height)
            return;
        var keep = MathF.Exp(-4f * deltaSeconds);
        for (var i = 0; i < BoneCount; i++)
        {
            ref readonly var state = ref _cachedStates[i];
            if (_bodies[i] != default && _world.IsBodyAwake(_bodies[i]) &&
                state.LinearVelocity.LengthSquared() < 0.3f * 0.3f && state.AngularVelocity.LengthSquared() < 2f * 2f)
                _world.SetBodyVelocity(_bodies[i], state.LinearVelocity * keep, state.AngularVelocity * keep);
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
            ref readonly var bone = ref _shape[i];
            var worldPos = rootPosition + Vector3.Transform(bone.StandingPosition, unitOrientation);
            if (_bodies[i] != default)
                _world.SetBodyPose(_bodies[i], worldPos, unitOrientation, resetVelocity: true);
            _lastTargetRotations[i] = unitOrientation;
        }

        ResetReflexes();
        for (var j = 0; j < JointCount; j++)
            UpdateLimits(j);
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
        _limitRelief = 0f;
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

        var comHeight = MathF.Max(0.2f * _shape.Height, CenterOfMass.Y - _supportCenter.Y);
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
            var maxTorque = effectiveStrength <= 1e-4f ? 0f : profile.MaxTorque * effectiveStrength * _shape.Strength;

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
                        (shouldBoost ? NeckLimpDamping : NeckBaseDamping) * _shape.Strength,
                        (shouldBoost ? NeckLimpMaxTorque : NeckBaseMaxTorque) * _shape.Strength);
                }
            }
        }
    }

    /// <summary>
    /// Animations bend some joints farther than the limits allow. Without relief the solver would snap those limbs back in one step.
    /// </summary>
    private void RelieveLimits(int index, Quaternion relativeRotation)
    {
        ref readonly var joint = ref s_jointSpecs[index];
        var childAxis = Vector3.Transform(joint.SwingAxisB, relativeRotation);
        var swing = MathF.Acos(Math.Clamp(Vector3.Dot(joint.SwingAxisA, childAxis), -1f, 1f));
        _joints[index].SwingExcess = MathF.Max(0f, swing - SwingLimitAt(in joint, childAxis));

        // The twist left after the shortest swing that aligns both axes.
        var basis = CreateTwistBasis(joint.TwistAxis, joint.TwistZeroAxis);
        var childBasis = relativeRotation * basis;
        var axis = Vector3.Transform(Vector3.UnitZ, basis);
        var untwisted = Vector3.Transform(Vector3.Transform(Vector3.UnitX, childBasis), ShortestRotation(Vector3.Transform(Vector3.UnitZ, childBasis), axis));
        var twist = MathF.Atan2(Vector3.Dot(untwisted, Vector3.Transform(Vector3.UnitY, basis)), Vector3.Dot(untwisted, Vector3.Transform(Vector3.UnitX, basis)));
        _joints[index].TwistExcess = twist - Math.Clamp(twist, joint.MinTwistAngle, joint.MaxTwistAngle);
        _limitRelief = 1f;
    }

    private static Quaternion ShortestRotation(Vector3 from, Vector3 to)
    {
        var dot = Vector3.Dot(from, to);
        if (dot < -0.9999f)
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(from, MathF.Abs(from.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY)), MathF.PI);
        return Quaternion.Normalize(new(Vector3.Cross(from, to), 1f + dot));
    }

    // Bepu solves a circular cone. Select the ellipse's radius along the pose's azimuth once per fixed step.
    private static float SwingLimitAt(in JointSpec joint, Vector3 childAxis) => joint.SideSwingAngle == 0f
        ? joint.MaxSwingAngle
        : EllipticalSwingAngle(joint.SwingAxisA, childAxis, joint.MaxSwingAngle, joint.SideSwingAngle);

    private void UpdateLimits(int index)
    {
        ref readonly var joint = ref s_jointSpecs[index];
        ref var constraints = ref _joints[index];
        if (!constraints.SwingLimit.IsValid)
            return;
        if (joint.SideSwingAngle != 0f || constraints.SwingExcess != 0f)
        {
            var relativeRotation = Quaternion.Conjugate(_cachedStates[(int)joint.Parent].Orientation) * _cachedStates[(int)joint.Child].Orientation;
            var limit = SwingLimitAt(in joint, Vector3.Transform(joint.SwingAxisB, relativeRotation)) + constraints.SwingExcess * _limitRelief;
            _world.UpdateSwingLimit(constraints.SwingLimit, joint.SwingAxisA, joint.SwingAxisB, MathF.Min(limit, MathF.PI));
        }
        if (constraints.TwistExcess != 0f)
        {
            var excess = constraints.TwistExcess * _limitRelief;
            _world.UpdateTwistLimit(constraints.TwistLimit, CreateTwistBasis(joint.TwistAxis, joint.TwistZeroAxis),
                MathF.Max(-MathF.PI, joint.MinTwistAngle + MathF.Min(0f, excess)), MathF.Min(MathF.PI, joint.MaxTwistAngle + MathF.Max(0f, excess)));
        }
        if (_limitRelief == 0f)
            constraints.SwingExcess = constraints.TwistExcess = 0f;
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
            var mass = _shape[i].Mass;
            weightedSum += state.Position * mass;
            weightedVel += state.LinearVelocity * mass;
            totalMass += mass;
        }

        CenterOfMass = weightedSum / totalMass;
        _comVelocity = weightedVel / totalMass;

        ref readonly var leftShin = ref _cachedStates[(int)RagdollBone.LeftShin];
        ref readonly var rightShin = ref _cachedStates[(int)RagdollBone.RightShin];
        var leftFootPos = leftShin.Position + Vector3.Transform(new Vector3(0f, -_shape[(int)RagdollBone.LeftShin].HalfHeight, 0f), leftShin.Orientation);
        var rightFootPos = rightShin.Position + Vector3.Transform(new Vector3(0f, -_shape[(int)RagdollBone.RightShin].HalfHeight, 0f), rightShin.Orientation);
        var feetMidpoint = leftShin.Orientation == default ? rightFootPos
            : rightShin.Orientation == default ? leftFootPos : 0.5f * (leftFootPos + rightFootPos);
        if (leftShin.Orientation == default && rightShin.Orientation == default)
            feetMidpoint = _cachedStates[(int)RagdollBone.Pelvis].Position - new Vector3(0f, _shape[(int)RagdollBone.Pelvis].StandingPosition.Y, 0f);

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

    private readonly record struct JointSpec(
        RagdollBone Parent,
        RagdollBone Child,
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
        /// <summary>How far the initial pose was beyond the limits, in radians. The twist is negative below its minimum.</summary>
        public float SwingExcess;
        public float TwistExcess;
    }
}
