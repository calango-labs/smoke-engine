using Smoke.Extensions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Physics;

/// <summary>
/// Allocation-free raycast suspension vehicle controller running on <see cref="PhysicsWorld"/> (BepuPhysics v2).
/// Supports spring-damper suspension, Ackermann-style front steering, AWD drive/braking, handbrake, and surface grip scaling.
/// A <see cref="VehicleWheelLayout.TwoWheel"/> chassis rides on one wheel per axle and a roll stabiliser holds it upright.
/// </summary>
public sealed class VehicleController : IDisposable
{
    /// <summary>Wheel slots in <see cref="VehicleState.Wheels"/>; a layout uses the first <see cref="ActiveWheelCount"/>.</summary>
    public const int WheelCount = 4;
    public const int FrontLeft = 0;
    public const int FrontRight = 1;
    public const int RearLeft = 2;
    public const int RearRight = 3;

    /// <summary>Front wheel of a <see cref="VehicleWheelLayout.TwoWheel"/> chassis.</summary>
    public const int Front = 0;

    /// <summary>Rear wheel of a <see cref="VehicleWheelLayout.TwoWheel"/> chassis.</summary>
    public const int Rear = 1;

    /// <summary>Below this speed with no throttle the brakes hold the vehicle still, on a slope too.</summary>
    public const float StandstillHoldSpeedMetersPerSecond = 0.5f;

    private readonly PhysicsWorld _world;
    private readonly Vector3[] _localWheelOffsets = new Vector3[WheelCount];
    private readonly float[] _wheelSpinRadians = new float[WheelCount];
    private VehicleContactBuffer? _contacts;
    private IVehicleTireModel? _tireModel;
    private VehicleWheelBuffer _wheels;
    private float _smoothedSteer;
    private float _steerVelocity;
    private float _idleRestSeconds;
    private bool _isFrozen;
    private bool _disposed;

    public VehicleController(
        PhysicsWorld world,
        Vector3 initialPosition,
        Quaternion initialOrientation,
        VehicleSettings? settings = null,
        CollisionFilter? filter = null)
    {
        _world = world ?? throw new ArgumentNullException(nameof(world));
        Settings = settings ?? VehicleSettings.DefaultUtility;
        Settings.Validate();

        var resolvedFilter = filter ?? new CollisionFilter(
            CollisionLayer.WorldDynamic,
            CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic | CollisionLayer.Character |
            CollisionLayer.Trigger | CollisionLayer.Ragdoll | CollisionLayer.Deformable | CollisionLayer.DeformableRope);

        ChassisBodyId = _world.AddDynamicBox(
            Settings.ChassisSize,
            initialPosition,
            initialOrientation,
            Settings.ChassisMassKg,
            resolvedFilter with { VehicleResistance = VehicleContactResistance.Vehicle },
            continuousCollision: true);

        var halfTrack = Settings.TrackHalfWidth;
        var halfWheelbase = Settings.WheelbaseHalfLength;
        var attachY = Settings.WheelAttachHeightOffset;

        // Right-handed +Y up, -Z forward.
        if (Settings.WheelLayout == VehicleWheelLayout.TwoWheel)
        {
            _localWheelOffsets[Front] = new Vector3(0f, attachY, -halfWheelbase);
            _localWheelOffsets[Rear] = new Vector3(0f, attachY, halfWheelbase);
        }
        else
        {
            _localWheelOffsets[FrontLeft] = new Vector3(-halfTrack, attachY, -halfWheelbase);
            _localWheelOffsets[FrontRight] = new Vector3(halfTrack, attachY, -halfWheelbase);
            _localWheelOffsets[RearLeft] = new Vector3(-halfTrack, attachY, halfWheelbase);
            _localWheelOffsets[RearRight] = new Vector3(halfTrack, attachY, halfWheelbase);
        }

        State = CaptureState();
    }

    public VehicleSettings Settings { get; }

    /// <summary>Wheels in use: indices [0, ActiveWheelCount) of <see cref="VehicleState.Wheels"/>.</summary>
    public int ActiveWheelCount => Settings.ActiveWheelCount;

    /// <summary>Whether wheel <paramref name="index"/> steers (the front axle).</summary>
    public bool IsFrontWheel(int index) =>
        Settings.WheelLayout == VehicleWheelLayout.TwoWheel ? index == Front : index is FrontLeft or FrontRight;

    /// <summary>Wheel <paramref name="index"/>'s suspension attachment in the chassis frame.</summary>
    public Vector3 LocalWheelOffset(int index) => _localWheelOffsets[index];

    /// <summary>Steering input after the critically damped smoothing the wheels follow, in [-1, 1]; positive steers right.</summary>
    public float SmoothedSteer => _smoothedSteer;
    public PhysicsBodyId ChassisBodyId { get; }

    /// <summary>
    /// Enables per-step closing-contact tracking and ragdoll fling handling for this vehicle.
    /// Calling this method only from games that need contact telemetry allows Native AOT to trim the tracker when unused.
    /// </summary>
    public void EnableContactTracking()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _contacts ??= VehicleContactTracker.Attach(_world, ChassisBodyId);
    }

    /// <summary>
    /// Replaces the default tire forces and visual wheel spin with slip-based tires, a drivetrain and aerodynamics.
    /// Suspension, anti-roll, steering, sleep and contacts are unchanged. Only callers of this method keep the
    /// implementation in a Native AOT build. <see cref="VehicleSettings.MaxDriveForceNewtons"/>,
    /// <see cref="VehicleSettings.LateralGripCoefficient"/> and <see cref="VehicleSettings.RollingResistance"/> no
    /// longer apply, and gearing and drag set the forward top speed.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A parameter is invalid.</exception>
    /// <exception cref="InvalidOperationException">Wheel dynamics are already enabled.</exception>
    public VehicleWheelDynamics EnableWheelDynamics(in VehicleDynamicsSettings settings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_tireModel is not null)
            throw new InvalidOperationException("Wheel dynamics are already enabled on this vehicle.");
        settings.Validate();
        var dynamics = new VehicleWheelDynamics(_world, ChassisBodyId, Settings, settings, CaptureState().ForwardSpeedMetersPerSecond);
        _tireModel = dynamics;
        return dynamics;
    }

    /// <summary>The object returned by <see cref="EnableWheelDynamics"/>, or null for the default tire model.</summary>
    public VehicleWheelDynamics? WheelDynamics => _tireModel as VehicleWheelDynamics;

    /// <summary>Consumes contacts from the last world step, retaining any events that do not fit.</summary>
    public int DrainContacts(Span<VehicleContact> destination) => _contacts?.Drain(destination) ?? 0;
    public VehicleState State { get; private set; }
    public bool IsFrozen => _isFrozen;
    public bool IsFlipped => Vector3.Dot(Vector3.Transform(Vector3.UnitY, State.Orientation), Vector3.UnitY) < 0.55f;

    /// <summary>Applies a righting torque and controlled lift to recover a flipped 4-wheel chassis.</summary>
    public void ApplyRolloverRecovery(float deltaSeconds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(deltaSeconds);
        if (_isFrozen || !IsFlipped)
            return;

        var body = _world.GetBodyState(ChassisBodyId);
        var forward = Vector3.Transform(-Vector3.UnitZ, body.Orientation);
        var right = Vector3.Transform(Vector3.UnitX, body.Orientation);
        var sign = Vector3.Dot(right, Vector3.UnitY) >= 0f ? 1f : -1f;
        if (body.LinearVelocity.Y < 1.5f)
            _world.ApplyLinearImpulse(ChassisBodyId, Vector3.UnitY * (Settings.ChassisMassKg * 13.5f * deltaSeconds));
        var rollRate = Vector3.Dot(body.AngularVelocity, forward);
        var targetRollRate = sign * 3.5f;
        var rollImpulse = Math.Clamp((targetRollRate - rollRate) * Settings.ChassisMassKg * 1.8f, -Settings.ChassisMassKg * 18f, Settings.ChassisMassKg * 18f);
        _world.ApplyAngularImpulse(ChassisBodyId, forward * (rollImpulse * deltaSeconds));
    }

    /// <summary>Freezes or unfreezes the chassis body when its terrain chunk loses or regains physics residency.</summary>
    public void SetFrozen(bool frozen)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_isFrozen == frozen)
            return;
        _isFrozen = frozen;
        _idleRestSeconds = 0f;
        _world.SetDynamicBodyFrozen(ChassisBodyId, frozen);
        State = CaptureState();
    }

    /// <summary>
    /// Computes exact Ackermann front-wheel steering angles so the inner wheel tracks a tighter turning radius
    /// than the outer wheel around a shared instantaneous center of rotation.
    /// </summary>
    public static void ComputeAckermannAngles(
        float centerSteerRadians,
        float wheelbaseMeters,
        float trackHalfWidthMeters,
        out float leftRadians,
        out float rightRadians)
    {
        var absSteer = MathF.Abs(centerSteerRadians);
        if (absSteer <= 1e-4f || wheelbaseMeters <= 1e-3f || trackHalfWidthMeters <= 0f)
        {
            leftRadians = centerSteerRadians;
            rightRadians = centerSteerRadians;
            return;
        }

        var turnRadius = wheelbaseMeters / MathF.Tan(absSteer);
        var inner = MathF.Atan2(wheelbaseMeters, MathF.Max(0.25f, turnRadius - trackHalfWidthMeters));
        var outer = MathF.Atan2(wheelbaseMeters, turnRadius + trackHalfWidthMeters);

        if (centerSteerRadians > 0f)
        {
            // Turning left (+Y CCW): left wheel is inner, right wheel is outer.
            leftRadians = inner;
            rightRadians = outer;
        }
        else
        {
            // Turning right (-Y CW): right wheel is inner, left wheel is outer.
            leftRadians = -outer;
            rightRadians = -inner;
        }
    }

    /// <summary>Repositions the vehicle chassis and optionally clears its linear and angular velocities.</summary>
    public void SetPose(Vector3 position, Quaternion orientation, bool resetVelocity = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _world.SetBodyPose(ChassisBodyId, position, orientation, resetVelocity);
        if (resetVelocity)
        {
            _smoothedSteer = 0f;
            _steerVelocity = 0f;
            _idleRestSeconds = 0f;
            _tireModel?.Rest();
        }
        State = CaptureState();
    }

    /// <summary>
    /// Evaluates suspension raycasts and applies spring-damper, steering, drive, and braking impulses
    /// to the chassis body before <see cref="PhysicsWorld.Step"/>. Zero heap allocations.
    /// </summary>
    public VehicleState ApplyForces(
        in VehicleInput input,
        float deltaSeconds,
        float surfaceGripMultiplier = 1f,
        float enginePowerMultiplier = 1f,
        ReadOnlySpan<VehicleWheelCondition> wheelConditions = default,
        bool stabilizeTwoWheeler = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(deltaSeconds);
        if (!wheelConditions.IsEmpty)
            ArgumentOutOfRangeException.ThrowIfLessThan(wheelConditions.Length, ActiveWheelCount);

        var throttle = float.IsFinite(input.Throttle) ? Math.Clamp(input.Throttle, -1f, 1f) : 0f;
        var targetSteer = float.IsFinite(input.Steer) ? Math.Clamp(input.Steer, -1f, 1f) : 0f;
        var brake = float.IsFinite(input.Brake) ? Math.Clamp(input.Brake, 0f, 1f) : 0f;
        var surfaceGrip = float.IsFinite(surfaceGripMultiplier) ? Math.Clamp(surfaceGripMultiplier, 0.1f, 2.0f) : 1f;
        var powerScale = float.IsFinite(enginePowerMultiplier) ? Math.Clamp(enginePowerMultiplier, 0f, 2.0f) : 0f;

        if (_isFrozen)
            return State;

        var hasActiveDriveInput = MathF.Abs(throttle) > 1e-3f || MathF.Abs(targetSteer) > 1e-3f;
        if (!hasActiveDriveInput && !_world.IsBodyAwake(ChassisBodyId))
        {
            _idleRestSeconds = 0.6f;
            return State;
        }

        // Critically damped steering response so keyboard/gamepad input feels stable at speed for any dt.
        SpringDamper.StepCriticallyDamped(ref _smoothedSteer, ref _steerVelocity, targetSteer, Settings.SteeringSmoothTimeSeconds ?? 0.12f, deltaSeconds);

        var body = _world.GetBodyState(ChassisBodyId);
        var chassisPos = body.Position;
        var chassisRot = body.Orientation;
        var linearVel = body.LinearVelocity;
        var angularVel = body.AngularVelocity;

        var chassisForward = Vector3.Transform(-Vector3.UnitZ, chassisRot);
        var chassisRight = Vector3.Transform(Vector3.UnitX, chassisRot);
        var chassisUp = Vector3.Transform(Vector3.UnitY, chassisRot);
        var rayDirection = -chassisUp;
        var maxRayLength = Settings.SuspensionRestLength + Settings.WheelRadius;
        var twoWheel = Settings.WheelLayout == VehicleWheelLayout.TwoWheel;
        var wheelCount = Settings.ActiveWheelCount;
        var wheelShare = 1f / wheelCount;
        var wheelMass = Settings.ChassisMassKg * wheelShare;

        var forwardSpeed = Vector3.Dot(linearVel, chassisForward);
        var speedSteerFactor = Math.Clamp(1f - MathF.Abs(forwardSpeed) / (Settings.MaxForwardSpeedMetersPerSecond * (Settings.SpeedSteerFadeRange ?? 1.6f)),
            Settings.MinSpeedSteerFactor ?? 0.38f, 1f);
        var steerYaw = -_smoothedSteer * Settings.MaxSteerAngleRadians * speedSteerFactor;
        float frontLeftSteer, frontRightSteer;
        if (twoWheel)
            frontLeftSteer = frontRightSteer = steerYaw;
        else
            ComputeAckermannAngles(steerYaw, Settings.WheelbaseHalfLength * 2f, Settings.TrackHalfWidth, out frontLeftSteer, out frontRightSteer);

        var rayMask = CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic;
        // Each grounded wheel carries its share of the weight; its share of gravity along the ground is what the tyres
        // and brakes must resist to hold the vehicle still on a slope.
        var wheelGravityImpulse = _world.Gravity * (wheelMass * deltaSeconds);
        var groundedCount = 0;
        Span<float> wheelCompressions = stackalloc float[WheelCount];
        Span<bool> wheelGrounded = stackalloc bool[WheelCount];
        var speedScale = 1f;
        if (!wheelConditions.IsEmpty)
        {
            for (var i = 0; i < wheelCount; i++)
                speedScale = MathF.Min(speedScale, wheelConditions[i].SpeedLimitScale);
        }

        _tireModel?.BeginStep(_wheelSpinRadians, deltaSeconds);

        for (var i = 0; i < wheelCount; i++)
        {
            var condition = wheelConditions.IsEmpty ? VehicleWheelCondition.Healthy : wheelConditions[i];
            var gripScale = surfaceGrip * condition.GripScale;
            var isFront = IsFrontWheel(i);
            var wheelSteer = (!isFront ? 0f : i == FrontLeft ? frontLeftSteer : frontRightSteer) +
                condition.ToeRadians;
            var attachWorld = chassisPos + Vector3.Transform(_localWheelOffsets[i], chassisRot);

            var restLength = Settings.SuspensionRestLength * Math.Clamp(condition.TravelScale, 0.25f, 1f);
            var rayLength = maxRayLength - (Settings.SuspensionRestLength - restLength);
            var hasHit = _world.Raycast(attachWorld, rayDirection, rayLength, rayMask, ChassisBodyId, out var hit);
            if (!hasHit && Settings.UseWheelSweep &&
                _world.SweepSphere(attachWorld, Settings.WheelRadius * 0.45f, rayDirection * rayLength, rayMask, ChassisBodyId, out var sweepFrac))
            {
                // If the thin center ray fell into a narrow seam, re-probe slightly fore/aft where the wheel tire tread sits.
                var probeOffset = chassisForward * (Settings.WheelRadius * 0.35f);
                hasHit = _world.Raycast(attachWorld + probeOffset, rayDirection, rayLength, rayMask, ChassisBodyId, out hit) ||
                         _world.Raycast(attachWorld - probeOffset, rayDirection, rayLength, rayMask, ChassisBodyId, out hit);
                if (!hasHit)
                {
                    var dist = Math.Clamp(sweepFrac * rayLength, 0f, rayLength);
                    hit = new PhysicsRayHit(dist, attachWorld + rayDirection * dist, chassisUp, null);
                    hasHit = true;
                }
            }
            if (hasHit && hit.Body is { } hitBody && _world.GetBodyMass(hitBody) < 150f)
            {
                // Never climb light dynamic props (backpacks, detached doors, small crates); fall back to static ground.
                hasHit = _world.Raycast(attachWorld, rayDirection, rayLength, CollisionLayer.WorldStatic, ChassisBodyId, out hit);
            }
            if (hasHit)
            {
                groundedCount++;
                wheelGrounded[i] = true;
                var suspensionLength = Math.Clamp(hit.Distance - Settings.WheelRadius, 0f, restLength);
                var compression = restLength - suspensionLength;
                var compressionRatio = compression / restLength;
                wheelCompressions[i] = compressionRatio;

                var hubWorld = attachWorld + rayDirection * suspensionLength;
                var leverArm = hubWorld - chassisPos;
                var pointVelocity = linearVel + Vector3.Cross(angularVel, leverArm);

                // 1. Suspension spring-damper along contact normal.
                var velAlongNormal = Vector3.Dot(pointVelocity, hit.Normal);
                var springForce = compression * Settings.SuspensionStiffness * condition.SpringScale;
                var damperForce = -velAlongNormal * Settings.SuspensionDamping * condition.SpringScale;
                if (condition.TravelScale < 1f && hit.Distance < Settings.WheelRadius)
                    springForce += (Settings.WheelRadius - hit.Distance) * Settings.SuspensionStiffness * 2f;
                var normalForce = Math.Clamp(springForce + damperForce, 0f, Settings.MaxCompressionForce);

                // Keep force application slightly raised toward the chassis to prevent unrealistic roll-over on sharp curbs.
                // A two-wheeler takes its tyre forces at the chassis height so cornering adds no roll for the stabiliser
                // to fight.
                var forcePoint = twoWheel ? attachWorld : attachWorld + rayDirection * (suspensionLength * 0.45f);
                if (normalForce > 0f)
                {
                    _world.ApplyImpulseAtPoint(ChassisBodyId, hit.Normal * (normalForce * deltaSeconds), forcePoint);
                }

                // Compute wheel basis projected onto the contact plane.
                var wheelForward = chassisForward;
                var wheelRight = chassisRight;
                if (MathF.Abs(wheelSteer) > 1e-4f)
                {
                    var steerRot = Quaternion.CreateFromAxisAngle(chassisUp, wheelSteer);
                    wheelForward = Vector3.Transform(chassisForward, steerRot);
                    wheelRight = Vector3.Transform(chassisRight, steerRot);
                }

                // Project onto ground tangent plane for slope climbing.
                wheelForward = ProjectOntoPlane(wheelForward, hit.Normal, chassisForward);
                wheelRight = ProjectOntoPlane(wheelRight, hit.Normal, chassisRight);

                if (_tireModel is { } tireModel)
                {
                    tireModel.SetContact(i, new VehicleTireContact(forcePoint, wheelForward, wheelRight, pointVelocity,
                        normalForce, gripScale, condition.ExtraRollingResistance, compressionRatio));
                }
                else
                {
                    // 2. Lateral tire friction.
                    var lateralSpeed = Vector3.Dot(pointVelocity, wheelRight);
                    var rearHandbrakeGrip = !isFront && input.Handbrake ? 0.30f : 1.0f;
                    var lateralResponse = Math.Clamp(Settings.LateralGripCoefficient * gripScale * rearHandbrakeGrip * deltaSeconds, 0f, 0.92f);
                    var maxLateralImpulse = MathF.Max(normalForce, wheelMass * 9.81f) * 1.25f * gripScale * rearHandbrakeGrip * deltaSeconds;
                    // Damp the sideways slip and resist gravity's pull across the slope, or the vehicle slides sideways downhill.
                    var lateralGravity = Vector3.Dot(wheelGravityImpulse, wheelRight);
                    var lateralImpulseMag = Math.Clamp(-lateralSpeed * wheelMass * lateralResponse - lateralGravity, -maxLateralImpulse, maxLateralImpulse);

                    // 3. Longitudinal drive, braking, handbrake, and rolling resistance.
                    var longitudinalSpeed = Vector3.Dot(pointVelocity, wheelForward);
                    var longitudinalImpulseMag = 0f;
                    // Braking to a stop also cancels gravity's pull along the slope, so a braked vehicle stays put instead of creeping.
                    var holdImpulse = -longitudinalSpeed * wheelMass - Vector3.Dot(wheelGravityImpulse, wheelForward);
                    var coasting = MathF.Abs(throttle) <= 0.01f || powerScale <= 0.001f;

                    if (input.Handbrake || brake > 0.01f)
                    {
                        var brakeStrength = input.Handbrake ? 1.0f : brake;
                        var maxBrakeImpulse = (Settings.MaxBrakeForceNewtons * wheelShare) * brakeStrength * gripScale * deltaSeconds;
                        longitudinalImpulseMag = Math.Clamp(holdImpulse, -maxBrakeImpulse, maxBrakeImpulse);
                    }
                    else if (coasting && MathF.Abs(longitudinalSpeed) < StandstillHoldSpeedMetersPerSecond)
                    {
                        // Nearly stopped without throttle: hold on the brakes, as an automatic does, so it does not roll downhill.
                        var maxBrakeImpulse = (Settings.MaxBrakeForceNewtons * wheelShare) * gripScale * deltaSeconds;
                        longitudinalImpulseMag = Math.Clamp(holdImpulse, -maxBrakeImpulse, maxBrakeImpulse);
                    }
                    else if (MathF.Abs(throttle) > 0.01f && powerScale > 0.001f)
                    {
                        // Reverse braking when throttle opposes current travel direction.
                        var opposingMotion = (throttle > 0f && longitudinalSpeed < -0.5f) || (throttle < 0f && longitudinalSpeed > 0.5f);
                        if (opposingMotion)
                        {
                            var maxBrakeImpulse = (Settings.MaxBrakeForceNewtons * wheelShare) * gripScale * deltaSeconds;
                            var stopImpulse = -longitudinalSpeed * wheelMass;
                            longitudinalImpulseMag = Math.Clamp(stopImpulse, -maxBrakeImpulse, maxBrakeImpulse);
                        }
                        else
                        {
                            var speedLimit = throttle >= 0f
                                ? Settings.MaxForwardSpeedMetersPerSecond * Math.Clamp(0.55f + 0.45f * gripScale, 0.55f, 1.0f)
                                : Settings.MaxReverseSpeedMetersPerSecond * Math.Clamp(0.65f + 0.35f * gripScale, 0.65f, 1.0f);
                            speedLimit = MathF.Max(speedLimit * speedScale, 0.5f);
                            var speedRatio = Math.Clamp(MathF.Abs(longitudinalSpeed) / speedLimit, 0f, 1f);
                            var torqueFade = MathF.Max(0f, 1f - speedRatio * speedRatio);
                            var driveForce = throttle * (Settings.MaxDriveForceNewtons * wheelShare) * powerScale * gripScale * torqueFade;
                            longitudinalImpulseMag = driveForce * deltaSeconds;
                            // Past the limit, rolling resistance works on the excess alone, so the force has no step at the limit.
                            // The chassis speed decides, because the outer wheels pass the limit in any fast turn.
                            var excessSpeed = forwardSpeed - Math.Clamp(forwardSpeed, -speedLimit, speedLimit);
                            longitudinalImpulseMag -= excessSpeed * wheelMass * Math.Clamp(Settings.RollingResistance * deltaSeconds, 0f, 0.85f);
                        }
                    }
                    else
                    {
                        // Coasting: natural rolling resistance.
                        longitudinalImpulseMag = -longitudinalSpeed * wheelMass * Math.Clamp(Settings.RollingResistance * deltaSeconds, 0f, 0.85f);
                    }

                    longitudinalImpulseMag -= longitudinalSpeed * wheelMass * condition.ExtraRollingResistance * deltaSeconds;

                    // Combined tire friction circle (Kamm's circle) so simultaneous hard cornering + braking/throttle share traction.
                    var totalImpulseSq = lateralImpulseMag * lateralImpulseMag + longitudinalImpulseMag * longitudinalImpulseMag;
                    var maxCombinedImpulse = MathF.Max(maxLateralImpulse, (Settings.MaxBrakeForceNewtons * wheelShare) * gripScale * deltaSeconds);
                    if (totalImpulseSq > maxCombinedImpulse * maxCombinedImpulse && totalImpulseSq > 1e-8f)
                    {
                        var scale = maxCombinedImpulse / MathF.Sqrt(totalImpulseSq);
                        lateralImpulseMag *= scale;
                        longitudinalImpulseMag *= scale;
                    }

                    var tireImpulse = wheelRight * lateralImpulseMag + wheelForward * longitudinalImpulseMag;
                    if (tireImpulse.LengthSquared() > 1e-8f)
                        _world.ApplyImpulseAtPoint(ChassisBodyId, tireImpulse, forcePoint);

                    // Spin wheel visually according to longitudinal travel.
                    _wheelSpinRadians[i] = WrapRadians(_wheelSpinRadians[i] + (longitudinalSpeed / Settings.WheelRadius) * deltaSeconds);
                }

                _wheels[i] = new VehicleWheelState(
                    isGrounded: true,
                    compressionRatio: compressionRatio,
                    suspensionLength: suspensionLength,
                    steerAngleRadians: wheelSteer,
                    spinAngleRadians: _wheelSpinRadians[i],
                    hubWorldPosition: hubWorld,
                    contactPoint: hit.Position,
                    contactNormal: hit.Normal,
                    surfaceTag: hit.SurfaceTag);
            }
            else
            {
                var hubWorld = attachWorld + rayDirection * Settings.SuspensionRestLength;
                _wheels[i] = new VehicleWheelState(
                    isGrounded: false,
                    compressionRatio: 0f,
                    suspensionLength: Settings.SuspensionRestLength,
                    steerAngleRadians: wheelSteer,
                    spinAngleRadians: _wheelSpinRadians[i],
                    hubWorldPosition: hubWorld,
                    contactPoint: hubWorld + rayDirection * Settings.WheelRadius,
                    contactNormal: chassisUp);
            }
        }

        _tireModel?.Step(new VehicleTireStep(throttle, brake, input.Handbrake, powerScale, speedScale,
            chassisPos, chassisRot, linearVel, forwardSpeed, deltaSeconds));

        // Anti-roll bar across front and rear axles on 4-wheel vehicles to reduce body roll in high-speed turns.
        if (!twoWheel)
        {
            ApplyAxleAntiRoll(FrontLeft, FrontRight, wheelGrounded, wheelCompressions, chassisPos, chassisRot, chassisUp, deltaSeconds);
            ApplyAxleAntiRoll(RearLeft, RearRight, wheelGrounded, wheelCompressions, chassisPos, chassisRot, chassisUp, deltaSeconds);
        }

        // Gentle angular damping on pitch and roll only (leaving yaw governed purely by the tires).
        if (groundedCount > 0)
        {
            var rollVel = Vector3.Dot(angularVel, chassisForward) * chassisForward;
            var pitchVel = Vector3.Dot(angularVel, chassisRight) * chassisRight;
            var pitchRollDamping = -(rollVel + pitchVel) * (Settings.ChassisMassKg * 0.35f * deltaSeconds);
            _world.ApplyAngularImpulse(ChassisBodyId, pitchRollDamping);
        }

        if (twoWheel && stabilizeTwoWheeler)
            ApplyUprightTorque(chassisForward, chassisRight, chassisUp, angularVel, groundedCount, deltaSeconds);

        if (!hasActiveDriveInput &&
            groundedCount == wheelCount &&
            linearVel.LengthSquared() < 0.04f * 0.04f &&
            angularVel.LengthSquared() < 0.04f * 0.04f)
        {
            _idleRestSeconds += deltaSeconds;
            if (_idleRestSeconds >= 0.6f)
            {
                _world.PutBodyToSleep(ChassisBodyId);
                _tireModel?.Rest();
                linearVel = Vector3.Zero;
                angularVel = Vector3.Zero;
                forwardSpeed = 0f;
            }
        }
        else
        {
            _idleRestSeconds = 0f;
        }

        State = new VehicleState(
            chassisPos,
            chassisRot,
            linearVel,
            angularVel,
            forwardSpeed,
            groundedCount,
            _wheels);
        return State;
    }

    private void ApplyAxleAntiRoll(int leftIndex, int rightIndex, ReadOnlySpan<bool> wheelGrounded,
        ReadOnlySpan<float> wheelCompressions, Vector3 chassisPos, Quaternion chassisRot, Vector3 chassisUp, float deltaSeconds)
    {
        if (!wheelGrounded[leftIndex] || !wheelGrounded[rightIndex])
            return;

        // Equalize axle compression by pushing up on the more-compressed wheel and down on the less-compressed wheel.
        var antiRoll = (wheelCompressions[leftIndex] - wheelCompressions[rightIndex]) * Settings.SuspensionStiffness * 0.15f * deltaSeconds;
        if (MathF.Abs(antiRoll) <= 1e-4f)
            return;

        _world.ApplyImpulseAtPoint(ChassisBodyId, chassisUp * antiRoll, chassisPos + Vector3.Transform(_localWheelOffsets[leftIndex], chassisRot));
        _world.ApplyImpulseAtPoint(ChassisBodyId, -chassisUp * antiRoll, chassisPos + Vector3.Transform(_localWheelOffsets[rightIndex], chassisRot));
    }

    private void ApplyUprightTorque(Vector3 chassisForward, Vector3 chassisRight, Vector3 chassisUp,
        Vector3 angularVel, int groundedCount, float deltaSeconds)
    {
        var gravity = _world.Gravity;
        var up = gravity.LengthSquared() > 1e-6f ? -Vector3.Normalize(gravity) : Vector3.UnitY;
        var tilt = MathF.Atan2(Vector3.Dot(chassisRight, up), Vector3.Dot(chassisUp, up));
        var rollRate = Vector3.Dot(angularVel, chassisForward);
        var airScale = groundedCount > 0 ? 1f : 0.25f;
        var torque = (Settings.UprightStiffness * tilt * airScale) - (Settings.UprightDamping * rollRate * airScale);
        _world.ApplyAngularImpulse(ChassisBodyId, chassisForward * (torque * deltaSeconds));
    }

    /// <summary>Refreshes <see cref="State"/> after <see cref="PhysicsWorld.Step"/> without applying new forces.</summary>
    public VehicleState RefreshState()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        State = CaptureState();
        return State;
    }

    private VehicleState CaptureState()
    {
        var body = _world.GetBodyState(ChassisBodyId);
        var forward = Vector3.Transform(-Vector3.UnitZ, body.Orientation);
        var forwardSpeed = Vector3.Dot(body.LinearVelocity, forward);
        var grounded = 0;
        for (var i = 0; i < Settings.ActiveWheelCount; i++)
        {
            if (_wheels[i].IsGrounded)
                grounded++;
        }

        return new VehicleState(
            body.Position,
            body.Orientation,
            body.LinearVelocity,
            body.AngularVelocity,
            forwardSpeed,
            grounded,
            _wheels);
    }

    private static Vector3 ProjectOntoPlane(Vector3 vector, Vector3 normal, Vector3 fallback)
    {
        var projected = vector - normal * Vector3.Dot(vector, normal);
        var lenSq = projected.LengthSquared();
        return lenSq > 1e-6f ? projected / MathF.Sqrt(lenSq) : fallback;
    }

    private static float WrapRadians(float radians)
    {
        const float TwoPi = MathF.PI * 2f;
        radians %= TwoPi;
        if (radians > MathF.PI)
            radians -= TwoPi;
        else if (radians < -MathF.PI)
            radians += TwoPi;
        return radians;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _world.TryRemoveBody(ChassisBodyId);
    }
}
