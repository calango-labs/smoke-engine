using System.Numerics;

namespace Smoke.Physics;

/// <summary>Per-wheel telemetry of <see cref="VehicleWheelDynamics"/> after the last step.</summary>
/// <param name="AngularVelocity">Wheel spin in rad/s; positive rolls forward.</param>
/// <param name="SlipRatio">Tread speed minus road speed, over road speed (floored near standstill); positive is wheelspin, -1 a locked wheel.</param>
/// <param name="SlipAngleRadians">Angle between the wheel heading and its motion; positive when sliding towards the wheel's right.</param>
/// <param name="NormalLoadNewtons">Load that limits the tire force; zero when airborne.</param>
public readonly record struct VehicleWheelTelemetry(
    float AngularVelocity, float SlipRatio, float SlipAngleRadians, float NormalLoadNewtons);

/// <summary>Ground contact of one wheel, sampled by <see cref="VehicleController"/> for an opted-in tire model.</summary>
internal readonly record struct VehicleTireContact(
    Vector3 ForcePoint, Vector3 Forward, Vector3 Right, Vector3 PointVelocity,
    float NormalForce, float GripScale, float ExtraRollingResistance, float CompressionRatio);

/// <summary>Driver and chassis values of one vehicle step.</summary>
internal readonly record struct VehicleTireStep(
    float Throttle, float Brake, bool Handbrake, float PowerScale, float SpeedScale,
    Vector3 Position, Quaternion Orientation, Vector3 LinearVelocity, float ForwardSpeed, float DeltaSeconds);

/// <summary>
/// Replaces the default tire forces of a <see cref="VehicleController"/>. The controller only knows this interface, so
/// Native AOT trims implementations that no code enables.
/// </summary>
internal interface IVehicleTireModel
{
    void BeginStep(Span<float> wheelSpinRadians, float deltaSeconds);
    void SetContact(int wheel, in VehicleTireContact contact);
    void Step(in VehicleTireStep step);

    /// <summary>Stops the wheels when the chassis is put to sleep or teleported.</summary>
    void Rest();
}

/// <summary>
/// Slip-based tires, engine, gearbox, differential and aerodynamics of one vehicle, attached by
/// <see cref="VehicleController.EnableWheelDynamics"/>. Allocation-free and deterministic after enabling.
/// </summary>
public sealed class VehicleWheelDynamics : IVehicleTireModel
{
    private const float SlipReferenceSpeed = 2f;
    private const float RadiansPerSecondPerRpm = MathF.PI / 30f;
    private const float ShiftLockoutSeconds = 0.3f;

    private readonly PhysicsWorld _world;
    private readonly PhysicsBodyId _body;
    private readonly VehicleSettings _vehicle;
    private readonly VehicleDynamicsSettings _settings;
    private readonly VehicleTorquePoint[] _torqueCurve;
    private readonly float[] _gearRatios;
    private readonly int _wheelCount;
    private readonly WheelSim[] _wheels = new WheelSim[VehicleController.WheelCount];
    private float _shiftSeconds;
    private float _shiftLockoutSeconds;
    private float _aerodynamicDragScale = 1f;

    internal VehicleWheelDynamics(PhysicsWorld world, PhysicsBodyId body, in VehicleSettings vehicle,
        in VehicleDynamicsSettings settings, float forwardSpeed)
    {
        _world = world;
        _body = body;
        _vehicle = vehicle;
        _settings = settings;
        _torqueCurve = [.. settings.TorqueCurve!];
        _gearRatios = [.. settings.GearRatios!];
        _wheelCount = vehicle.ActiveWheelCount;
        for (var i = 0; i < _wheelCount; i++)
            _wheels[i].Omega = forwardSpeed / vehicle.WheelRadius;
        EngineRpm = settings.IdleRpm;
    }

    /// <summary>Engaged gear: -1 is reverse, 1 is first.</summary>
    public int Gear { get; private set; } = 1;

    /// <summary>Number of forward gears.</summary>
    public int ForwardGearCount => _gearRatios.Length;

    /// <summary>Engine speed, between idle and redline.</summary>
    public float EngineRpm { get; private set; }

    /// <summary>True while a gear change interrupts the drive torque.</summary>
    public bool IsShifting => _shiftSeconds > 0f;

    /// <summary>
    /// Multiplies aerodynamic drag, for example below 1 in another car's slipstream; the caller decides when.
    /// Stays until changed; negative or non-finite values count as 1.
    /// </summary>
    public float AerodynamicDragScale
    {
        get => _aerodynamicDragScale;
        set => _aerodynamicDragScale = float.IsFinite(value) && value >= 0f ? value : 1f;
    }

    /// <summary>Telemetry of one wheel of the layout.</summary>
    public VehicleWheelTelemetry Wheel(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _wheelCount);
        ref readonly var wheel = ref _wheels[index];
        return new VehicleWheelTelemetry(wheel.Omega, wheel.SlipRatio, wheel.SlipAngle, wheel.Load);
    }

    /// <summary>Requests the next forward gear; false in reverse or in top gear.</summary>
    public bool ShiftUp()
    {
        if (Gear < 1 || Gear >= _gearRatios.Length)
            return false;
        Shift(Gear + 1);
        return true;
    }

    /// <summary>Requests the previous forward gear; false in reverse, in first, or when it would over-rev the engine.</summary>
    public bool ShiftDown()
    {
        if (Gear <= 1 || RoadRpm(MathF.Abs(DrivenOmega()) * _vehicle.WheelRadius, Gear - 1) > _settings.RedlineRpm)
            return false;
        Shift(Gear - 1);
        return true;
    }

    void IVehicleTireModel.BeginStep(Span<float> wheelSpinRadians, float deltaSeconds)
    {
        for (var i = 0; i < _wheelCount; i++)
        {
            wheelSpinRadians[i] = MathF.IEEERemainder(wheelSpinRadians[i] + _wheels[i].Omega * deltaSeconds, MathF.PI * 2f);
            _wheels[i].Grounded = false;
        }
    }

    void IVehicleTireModel.SetContact(int wheel, in VehicleTireContact contact)
    {
        _wheels[wheel].Contact = contact;
        _wheels[wheel].Grounded = true;
    }

    void IVehicleTireModel.Rest()
    {
        for (var i = 0; i < _wheelCount; i++)
        {
            ref var wheel = ref _wheels[i];
            wheel.Omega = wheel.SlipRatio = wheel.SlipAngle = 0f;
        }
        Gear = 1;
        _shiftSeconds = _shiftLockoutSeconds = 0f;
        EngineRpm = _settings.IdleRpm;
    }

    void IVehicleTireModel.Step(in VehicleTireStep step)
    {
        var dt = step.DeltaSeconds;
        var radius = _vehicle.WheelRadius;
        var throttle = step.Throttle;
        var speed = step.ForwardSpeed;

        // Same pedal semantics as the default model: throttle against the direction of travel brakes, then reverses.
        var opposing = (throttle > 0.01f && speed < -0.5f) || (throttle < -0.01f && speed > 0.5f);
        if (!opposing)
        {
            if (throttle < -0.01f && Gear > 0)
                Gear = -1;
            else if (throttle > 0.01f && Gear < 0)
                Gear = 1;
        }

        UpdateShifting(speed, dt);
        var ratio = (Gear < 0 ? -_settings.ReverseGearRatio : _gearRatios[Gear - 1]) * _settings.FinalDriveRatio;
        var brake = opposing ? 1f : step.Brake;
        var braking = brake > 0.01f || step.Handbrake;
        var demand = braking ? 0f : MathF.Abs(throttle) > 0.01f && step.PowerScale > 0.001f ? MathF.Abs(throttle) : 0f;
        var limit = (Gear < 0 ? _vehicle.MaxReverseSpeedMetersPerSecond : _vehicle.MaxForwardSpeedMetersPerSecond) * step.SpeedScale;
        // Gearing sets the top speed; the chassis limits apply to reverse and to damaged wheels.
        var speedFade = Gear < 0 || step.SpeedScale < 1f
            ? MathF.Max(0f, 1f - MathF.Pow(MathF.Abs(speed) / MathF.Max(limit, 0.5f), 2f))
            : 1f;

        var right = Vector3.Transform(Vector3.UnitX, step.Orientation);
        var gravity = _world.Gravity;
        var massPerWheel = _vehicle.ChassisMassKg / _wheelCount;
        Span<float> forwardVelocity = stackalloc float[VehicleController.WheelCount];
        Span<float> lateralVelocity = stackalloc float[VehicleController.WheelCount];
        Span<float> forwardImpulse = stackalloc float[VehicleController.WheelCount];
        Span<float> lateralImpulse = stackalloc float[VehicleController.WheelCount];
        Span<float> load = stackalloc float[VehicleController.WheelCount];
        Span<bool> held = stackalloc bool[VehicleController.WheelCount];

        for (var i = 0; i < _wheelCount; i++)
        {
            ref var wheel = ref _wheels[i];
            if (!wheel.Grounded)
            {
                wheel.Load = 0f;
                continue;
            }

            ref readonly var contact = ref wheel.Contact;
            forwardVelocity[i] = Vector3.Dot(contact.PointVelocity, contact.Forward);
            lateralVelocity[i] = Vector3.Dot(contact.PointVelocity, contact.Right);
            load[i] = contact.NormalForce;
        }

        // The anti-roll bar moves load across each axle; the tires must see it.
        if (_wheelCount == 4)
        {
            AntiRollLoad(VehicleController.FrontLeft, VehicleController.FrontRight, load);
            AntiRollLoad(VehicleController.RearLeft, VehicleController.RearRight, load);
        }

        // Nearly stopped and not driving: hold on static friction, so a braked or idle vehicle never creeps on a slope.
        for (var i = 0; i < _wheelCount; i++)
        {
            held[i] = _wheels[i].Grounded && demand == 0f &&
                MathF.Abs(forwardVelocity[i]) < VehicleController.StandstillHoldSpeedMetersPerSecond &&
                MathF.Abs(lateralVelocity[i]) < VehicleController.StandstillHoldSpeedMetersPerSecond;
        }

        var substeps = Math.Clamp((int)MathF.Ceiling(dt * 240f - 0.01f), 1, 16);
        var h = dt / substeps;
        var lockPerSubstep = 1f - MathF.Pow(1f - _settings.DifferentialLock, h * 60f);
        for (var substep = 0; substep < substeps; substep++)
        {
            var drivenOmega = DrivenOmega();
            var wheelRpm = MathF.Abs(drivenOmega * ratio) / RadiansPerSecondPerRpm;
            var clutchRpm = _settings.IdleRpm + demand * (_settings.LaunchRpm - _settings.IdleRpm);
            EngineRpm = Math.Clamp(MathF.Max(wheelRpm, clutchRpm), _settings.IdleRpm, _settings.RedlineRpm);
            var driveTorque = 0f;
            var engineBrakeTorque = 0f;
            if (!IsShifting)
            {
                if (demand > 0f)
                    driveTorque = TorqueAt(EngineRpm) * demand * step.PowerScale * speedFade * ratio;
                else if (wheelRpm > _settings.IdleRpm)
                    engineBrakeTorque = _settings.EngineBrakingTorqueNewtonMetres * MathF.Abs(ratio) *
                        MathF.Min(1f, (wheelRpm - _settings.IdleRpm) / (_settings.RedlineRpm - _settings.IdleRpm));
            }
            var redlineOmega = _settings.RedlineRpm * RadiansPerSecondPerRpm / MathF.Abs(ratio);

            for (var i = 0; i < _wheelCount; i++)
            {
                ref var wheel = ref _wheels[i];
                var isFront = IsFront(i);
                var axleWheels = _wheelCount / 2;
                var driveShare = (isFront ? _settings.FrontDriveShare : 1f - _settings.FrontDriveShare) / axleWheels;
                var brakeShare = (isFront ? _settings.FrontBrakeShare : 1f - _settings.FrontBrakeShare) / axleWheels;
                var drive = driveTorque * driveShare;
                var handbraked = step.Handbrake && !isFront;
                var brakeTorque = handbraked
                    ? _vehicle.MaxBrakeForceNewtons * radius
                    : _vehicle.MaxBrakeForceNewtons * radius * brakeShare * brake;

                if (held[i])
                {
                    var contact = wheel.Contact;
                    var grip = _settings.PeakFriction * (isFront ? _settings.FrontGripScale : _settings.RearGripScale) *
                        contact.GripScale;
                    var cap = grip * load[i] * h;
                    var x = -forwardVelocity[i] * massPerWheel - Vector3.Dot(gravity, contact.Forward) * massPerWheel * h;
                    var y = -lateralVelocity[i] * massPerWheel - Vector3.Dot(gravity, contact.Right) * massPerWheel * h;
                    ClampLength(ref x, ref y, cap);
                    forwardImpulse[i] += x;
                    lateralImpulse[i] += y;
                    forwardVelocity[i] += x / massPerWheel + Vector3.Dot(gravity, contact.Forward) * h;
                    lateralVelocity[i] += y / massPerWheel + Vector3.Dot(gravity, contact.Right) * h;
                    wheel.Omega = 0f;
                    continue;
                }

                brakeTorque += engineBrakeTorque * driveShare;
                var tire = default(Tire);
                if (wheel.Grounded)
                {
                    var contact = wheel.Contact;
                    var grip = _settings.PeakFriction * (isFront ? _settings.FrontGripScale : _settings.RearGripScale) *
                        contact.GripScale;
                    tire = Linearize(wheel.Omega, forwardVelocity[i], lateralVelocity[i], grip * load[i]);
                    brakeTorque += _settings.RollingResistanceCoefficient * load[i] * radius;
                    tire.ForwardFree = forwardVelocity[i] + Vector3.Dot(gravity, contact.Forward) * h;
                    var lateralFree = lateralVelocity[i] + Vector3.Dot(gravity, contact.Right) * h;
                    tire.LateralForce = -tire.LateralStiffness * lateralFree / (1f + tire.LateralStiffness * h / massPerWheel);
                }

                var before = wheel.Omega;
                var forwardForce = 0f;
                var omega = 0f;
                // Would the brake hold the wheel still? If not, it turns and the brake opposes that turn at full strength.
                var lockedForce = ForceAtFixedSpeed(tire, 0f, radius, h, massPerWheel);
                var lateral = tire.LateralForce;
                ClampLength(ref lockedForce, ref lateral, tire.Cap);
                var holding = -_settings.WheelInertia * before / h - drive + radius * lockedForce;
                if (MathF.Abs(holding) <= brakeTorque)
                {
                    forwardForce = lockedForce;
                }
                else
                {
                    var torque = drive + MathF.CopySign(brakeTorque, holding);
                    var relative = before * radius - tire.ForwardFree + radius * h * torque / _settings.WheelInertia;
                    var response = radius * radius / _settings.WheelInertia + 1f / massPerWheel;
                    forwardForce = tire.ForwardStiffness * relative / (1f + tire.ForwardStiffness * h * response);
                    lateral = tire.LateralForce;
                    ClampLength(ref forwardForce, ref lateral, tire.Cap);
                    omega = before + h * (torque - radius * forwardForce) / _settings.WheelInertia;
                }

                // Rev limiter, traction control and ABS bound the wheel speed; the tire force follows the bounded wheel.
                var bounded = omega;
                if (drive != 0f)
                {
                    var direction = MathF.Sign(drive);
                    var ceiling = redlineOmega;
                    if (_settings.TractionControlSlipLimit > 0f && wheel.Grounded)
                    {
                        var road = direction * tire.ForwardFree;
                        ceiling = MathF.Min(ceiling, (MathF.Max(road, 0f) +
                            _settings.TractionControlSlipLimit * MathF.Max(MathF.Abs(road), SlipReferenceSpeed)) / radius);
                        bounded = direction * MathF.Min(direction * bounded, ceiling);
                    }
                    else if (direction * bounded > ceiling)
                    {
                        bounded = direction * MathF.Max(ceiling, MathF.Min(direction * before, direction * bounded));
                    }
                }
                if (_settings.AbsSlipLimit > 0f && wheel.Grounded && brake > 0.01f && !handbraked &&
                    MathF.Abs(tire.ForwardFree) > VehicleController.StandstillHoldSpeedMetersPerSecond)
                {
                    var direction = MathF.Sign(tire.ForwardFree);
                    var road = MathF.Abs(tire.ForwardFree);
                    var floor = MathF.Max(0f, road - _settings.AbsSlipLimit * MathF.Max(road, SlipReferenceSpeed)) / radius;
                    bounded = direction * MathF.Max(direction * bounded, floor);
                }
                if (bounded != omega)
                {
                    omega = bounded;
                    forwardForce = ForceAtFixedSpeed(tire, omega, radius, h, massPerWheel);
                    lateral = tire.LateralForce;
                    ClampLength(ref forwardForce, ref lateral, tire.Cap);
                }

                wheel.Omega = omega;
                if (wheel.Grounded)
                {
                    var contact = wheel.Contact;
                    forwardImpulse[i] += forwardForce * h;
                    lateralImpulse[i] += lateral * h;
                    forwardVelocity[i] = tire.ForwardFree + forwardForce * h / massPerWheel;
                    lateralVelocity[i] += lateral * h / massPerWheel + Vector3.Dot(gravity, contact.Right) * h;
                }
            }

            if (lockPerSubstep > 0f && _wheelCount == 4)
            {
                if (_settings.FrontDriveShare > 0f)
                    LockAxle(VehicleController.FrontLeft, VehicleController.FrontRight, lockPerSubstep, held);
                if (_settings.FrontDriveShare < 1f)
                    LockAxle(VehicleController.RearLeft, VehicleController.RearRight, lockPerSubstep, held);
            }
        }

        for (var i = 0; i < _wheelCount; i++)
        {
            ref var wheel = ref _wheels[i];
            if (!wheel.Grounded)
            {
                wheel.SlipRatio = wheel.SlipAngle = 0f;
                continue;
            }

            ref readonly var contact = ref wheel.Contact;
            var reference = MathF.Max(MathF.Abs(forwardVelocity[i]), SlipReferenceSpeed);
            wheel.Load = load[i];
            wheel.SlipRatio = (wheel.Omega * radius - forwardVelocity[i]) / reference;
            wheel.SlipAngle = held[i] ? 0f : MathF.Atan(lateralVelocity[i] / reference);

            var damage = -Vector3.Dot(contact.PointVelocity, contact.Forward) * massPerWheel * contact.ExtraRollingResistance * dt;
            var impulse = contact.Right * lateralImpulse[i] + contact.Forward * (forwardImpulse[i] + damage);
            if (impulse.LengthSquared() > 1e-8f)
                _world.ApplyImpulseAtPoint(_body, impulse, contact.ForcePoint);
        }

        ApplyAerodynamics(step);
    }

    private void ApplyAerodynamics(in VehicleTireStep step)
    {
        var velocity = step.LinearVelocity;
        var drag = _settings.DragNewtonsPerSpeedSquared * _aerodynamicDragScale * velocity.Length();
        if (drag > 1e-4f)
            _world.ApplyLinearImpulse(_body, -velocity * (drag * step.DeltaSeconds));

        var downforce = _settings.DownforceNewtonsPerSpeedSquared * step.ForwardSpeed * step.ForwardSpeed * step.DeltaSeconds;
        if (downforce <= 1e-4f)
            return;
        var down = Vector3.Transform(-Vector3.UnitY, step.Orientation);
        var axle = Vector3.Transform(-Vector3.UnitZ, step.Orientation) * _vehicle.WheelbaseHalfLength;
        var front = downforce * _settings.FrontDownforceShare;
        _world.ApplyImpulseAtPoint(_body, down * front, step.Position + axle);
        _world.ApplyImpulseAtPoint(_body, down * (downforce - front), step.Position - axle);
    }

    private void UpdateShifting(float forwardSpeed, float deltaSeconds)
    {
        _shiftSeconds = MathF.Max(0f, _shiftSeconds - deltaSeconds);
        _shiftLockoutSeconds = MathF.Max(0f, _shiftLockoutSeconds - deltaSeconds);
        if (_settings.ManualShifting || Gear < 1 || _shiftLockoutSeconds > 0f)
            return;

        // Road speed, not wheel speed, so wheelspin does not change gear.
        var rpm = RoadRpm(MathF.Max(forwardSpeed, 0f), Gear);
        if (Gear < _gearRatios.Length && rpm > _settings.UpshiftRpm)
            Shift(Gear + 1);
        else if (Gear > 1 && rpm < _settings.DownshiftRpm)
            Shift(Gear - 1);
    }

    private void Shift(int gear)
    {
        Gear = gear;
        _shiftSeconds = _settings.ShiftTimeSeconds;
        _shiftLockoutSeconds = _settings.ShiftTimeSeconds + ShiftLockoutSeconds;
    }

    private float RoadRpm(float speed, int gear) =>
        speed / _vehicle.WheelRadius * _gearRatios[gear - 1] * _settings.FinalDriveRatio / RadiansPerSecondPerRpm;

    private bool IsFront(int wheel) => _wheelCount == 2
        ? wheel == VehicleController.Front
        : wheel is VehicleController.FrontLeft or VehicleController.FrontRight;

    private float DrivenOmega()
    {
        var front = _wheelCount == 2
            ? _wheels[VehicleController.Front].Omega
            : 0.5f * (_wheels[VehicleController.FrontLeft].Omega + _wheels[VehicleController.FrontRight].Omega);
        var rear = _wheelCount == 2
            ? _wheels[VehicleController.Rear].Omega
            : 0.5f * (_wheels[VehicleController.RearLeft].Omega + _wheels[VehicleController.RearRight].Omega);
        return float.Lerp(rear, front, _settings.FrontDriveShare);
    }

    private float TorqueAt(float rpm)
    {
        var curve = _torqueCurve;
        if (rpm <= curve[0].Rpm)
            return curve[0].TorqueNewtonMetres;
        for (var i = 1; i < curve.Length; i++)
        {
            if (rpm <= curve[i].Rpm)
            {
                return float.Lerp(curve[i - 1].TorqueNewtonMetres, curve[i].TorqueNewtonMetres,
                    (rpm - curve[i - 1].Rpm) / (curve[i].Rpm - curve[i - 1].Rpm));
            }
        }
        return curve[^1].TorqueNewtonMetres;
    }

    /// <summary>
    /// Secant stiffness of the friction curve at the current combined slip. Forces solved implicitly from it stay stable
    /// for light wheels, long steps and near standstill; scaling both axes by their own peak slip gives the friction ellipse.
    /// </summary>
    private Tire Linearize(float omega, float forwardVelocity, float lateralVelocity, float peakForce)
    {
        var reference = MathF.Max(MathF.Abs(forwardVelocity), SlipReferenceSpeed);
        var longitudinal = (omega * _vehicle.WheelRadius - forwardVelocity) / reference / _settings.SlipRatioAtPeak;
        var angle = MathF.Atan(lateralVelocity / reference);
        var lateral = angle / _settings.SlipAngleAtPeakRadians;
        var slip = MathF.Sqrt(longitudinal * longitudinal + lateral * lateral);

        // Parabolic rise to the peak, then a smooth fall towards sliding friction.
        float friction, secant;
        if (slip <= 1f)
        {
            secant = 2f - slip;
            friction = slip * secant;
        }
        else
        {
            var past = slip - 1f;
            friction = _settings.SlidingFriction + (1f - _settings.SlidingFriction) / (1f + past * past);
            secant = friction / slip;
        }

        var perSlip = peakForce * secant;
        var angleRatio = MathF.Abs(lateralVelocity) > 1e-4f ? angle / lateralVelocity : 1f / reference;
        return new Tire
        {
            ForwardStiffness = perSlip / (_settings.SlipRatioAtPeak * reference),
            LateralStiffness = perSlip * angleRatio / _settings.SlipAngleAtPeakRadians,
            // Below the peak the force may still grow to it within this step.
            Cap = peakForce * (slip <= 1f ? 1f : friction)
        };
    }

    private static float ForceAtFixedSpeed(in Tire tire, float omega, float radius, float h, float mass) =>
        tire.ForwardStiffness * (omega * radius - tire.ForwardFree) / (1f + tire.ForwardStiffness * h / mass);

    private static void ClampLength(ref float x, ref float y, float limit)
    {
        var lengthSquared = x * x + y * y;
        if (lengthSquared <= limit * limit || lengthSquared <= 0f)
            return;
        var scale = limit / MathF.Sqrt(lengthSquared);
        x *= scale;
        y *= scale;
    }

    private void AntiRollLoad(int left, int right, Span<float> load)
    {
        if (!_wheels[left].Grounded || !_wheels[right].Grounded)
            return;
        var transfer = (_wheels[left].Contact.CompressionRatio - _wheels[right].Contact.CompressionRatio) *
            _vehicle.SuspensionStiffness * 0.15f;
        load[left] = MathF.Max(0f, load[left] + transfer);
        load[right] = MathF.Max(0f, load[right] - transfer);
    }

    private void LockAxle(int left, int right, float amount, ReadOnlySpan<bool> held)
    {
        if (held[left] || held[right])
            return;
        var average = 0.5f * (_wheels[left].Omega + _wheels[right].Omega);
        _wheels[left].Omega = float.Lerp(_wheels[left].Omega, average, amount);
        _wheels[right].Omega = float.Lerp(_wheels[right].Omega, average, amount);
    }

    private struct WheelSim
    {
        public VehicleTireContact Contact;
        public bool Grounded;
        public float Omega;
        public float SlipRatio;
        public float SlipAngle;
        public float Load;
    }

    private struct Tire
    {
        public float ForwardStiffness;
        public float LateralStiffness;
        public float LateralForce;
        public float ForwardFree;
        public float Cap;
    }
}
