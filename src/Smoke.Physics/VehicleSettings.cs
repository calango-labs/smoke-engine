using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Physics;

/// <summary>How many wheels carry a <see cref="VehicleController"/> chassis and where they sit.</summary>
public enum VehicleWheelLayout : byte
{
    /// <summary>Two axles with a wheel at each end (indices FrontLeft, FrontRight, RearLeft, RearRight).</summary>
    FourWheel = 0,

    /// <summary>
    /// One wheel per axle on the centre line (indices <see cref="VehicleController.Front"/> and
    /// <see cref="VehicleController.Rear"/>), kept upright by a roll stabiliser; riders' lean is a presentation concern.
    /// </summary>
    TwoWheel = 1
}

/// <summary>Configuration parameters for a raycast suspension <see cref="VehicleController"/>.</summary>
public readonly record struct VehicleSettings
{
    /// <summary>Wheel arrangement; <see cref="VehicleWheelLayout.FourWheel"/> unless set.</summary>
    public VehicleWheelLayout WheelLayout { get; init; }

    /// <summary>Two-wheel layout only: restoring torque per unit of roll (sine of the tilt), in N·m.</summary>
    public float UprightStiffness { get; init; }

    /// <summary>Two-wheel layout only: torque per rad/s of roll rate opposing the roll, in N·m·s.</summary>
    public float UprightDamping { get; init; }

    /// <summary>Critically damped steering response time; null is 0.12 s, 0 is instant.</summary>
    public float? SteeringSmoothTimeSeconds { get; init; }

    /// <summary>Smallest share of the steering angle left at speed, in (0, 1]; null is 0.38, 1 disables the reduction.</summary>
    public float? MinSpeedSteerFactor { get; init; }

    /// <summary>
    /// The steering angle falls linearly with speed, reaching zero (before <see cref="MinSpeedSteerFactor"/>) at this
    /// multiple of <see cref="MaxForwardSpeedMetersPerSecond"/>; null is 1.6.
    /// </summary>
    public float? SpeedSteerFadeRange { get; init; }

    /// <summary>Wheels that carry the chassis: 4, or 2 for <see cref="VehicleWheelLayout.TwoWheel"/>.</summary>
    public int ActiveWheelCount => WheelLayout == VehicleWheelLayout.TwoWheel ? 2 : 4;

    /// <summary>When true, supplements suspension rays with wheel sphere-sweeps to smooth over narrow curbs and seams.</summary>
    public bool UseWheelSweep { get; init; }

    public Vector3 ChassisSize { get; init; }
    public float ChassisMassKg { get; init; }
    public float WheelRadius { get; init; }
    public float SuspensionRestLength { get; init; }
    public float SuspensionStiffness { get; init; }
    public float SuspensionDamping { get; init; }
    public float MaxCompressionForce { get; init; }
    public float MaxSteerAngleRadians { get; init; }
    public float MaxDriveForceNewtons { get; init; }
    public float MaxBrakeForceNewtons { get; init; }
    public float LateralGripCoefficient { get; init; }

    /// <summary>
    /// Share of the speed lost per second while coasting, and of the speed above the top speed lost per second under
    /// throttle. At 0 a vehicle pushed past its top speed stays there until it brakes.
    /// </summary>
    public float RollingResistance { get; init; }

    public float MaxForwardSpeedMetersPerSecond { get; init; }
    public float MaxReverseSpeedMetersPerSecond { get; init; }
    public float WheelbaseHalfLength { get; init; }
    public float TrackHalfWidth { get; init; }
    public float WheelAttachHeightOffset { get; init; }

    /// <summary>
    /// The utility pickup. Wheelbase, track and length match the model's wheel
    /// hubs and body at metric scale (wheel radius 0.37 m), so the drawn wheels sit on the suspension contact points.
    /// </summary>
    public static VehicleSettings DefaultUtility { get; } = new()
    {
        ChassisSize = new Vector3(1.96f, 0.80f, 4.74f),
        ChassisMassKg = 1750f,
        WheelRadius = 0.37f,
        SuspensionRestLength = 0.42f,
        SuspensionStiffness = 36_000f,
        SuspensionDamping = 4_600f,
        MaxCompressionForce = 30_000f,
        MaxSteerAngleRadians = 0.52f,
        MaxDriveForceNewtons = 16_500f,
        MaxBrakeForceNewtons = 18_000f,
        LateralGripCoefficient = 8.0f,
        RollingResistance = 0.45f,
        MaxForwardSpeedMetersPerSecond = 25f,
        MaxReverseSpeedMetersPerSecond = 7.5f,
        WheelbaseHalfLength = 1.38f,
        TrackHalfWidth = 0.84f,
        WheelAttachHeightOffset = -0.14f
    };

    /// <summary>
    /// The motorbike: wheelbase and wheel radius
    /// match the model's hubs; the hubs hang 0.336 m below the chassis centre at rest. The box covers the frame and
    /// engine, not the handlebars.
    /// </summary>
    public static VehicleSettings DefaultMotorbike { get; } = new()
    {
        WheelLayout = VehicleWheelLayout.TwoWheel,
        UprightStiffness = 6_000f,
        UprightDamping = 420f,
        ChassisSize = new Vector3(0.52f, 0.56f, 2.13f),
        ChassisMassKg = 230f,
        WheelRadius = 0.398f,
        SuspensionRestLength = 0.403f,
        SuspensionStiffness = 17_000f,
        SuspensionDamping = 1_600f,
        MaxCompressionForce = 7_500f,
        MaxSteerAngleRadians = 0.50f,
        MaxDriveForceNewtons = 1_600f,
        MaxBrakeForceNewtons = 3_200f,
        LateralGripCoefficient = 9.0f,
        RollingResistance = 0.35f,
        MaxForwardSpeedMetersPerSecond = 30f,
        MaxReverseSpeedMetersPerSecond = 1.6f,
        WheelbaseHalfLength = 0.875f,
        TrackHalfWidth = 0.2f,
        WheelAttachHeightOffset = 0f
    };

    public void Validate()
    {
        ValidatePositiveFinite(ChassisSize.X, nameof(ChassisSize));
        ValidatePositiveFinite(ChassisSize.Y, nameof(ChassisSize));
        ValidatePositiveFinite(ChassisSize.Z, nameof(ChassisSize));
        ValidatePositiveFinite(ChassisMassKg, nameof(ChassisMassKg));
        ValidatePositiveFinite(WheelRadius, nameof(WheelRadius));
        ValidatePositiveFinite(SuspensionRestLength, nameof(SuspensionRestLength));
        ValidatePositiveFinite(SuspensionStiffness, nameof(SuspensionStiffness));
        ValidateNonNegativeFinite(SuspensionDamping, nameof(SuspensionDamping));
        ValidatePositiveFinite(MaxCompressionForce, nameof(MaxCompressionForce));
        ValidatePositiveFinite(MaxSteerAngleRadians, nameof(MaxSteerAngleRadians));
        ValidatePositiveFinite(MaxDriveForceNewtons, nameof(MaxDriveForceNewtons));
        ValidatePositiveFinite(MaxBrakeForceNewtons, nameof(MaxBrakeForceNewtons));
        ValidatePositiveFinite(LateralGripCoefficient, nameof(LateralGripCoefficient));
        ValidateNonNegativeFinite(RollingResistance, nameof(RollingResistance));
        ValidatePositiveFinite(MaxForwardSpeedMetersPerSecond, nameof(MaxForwardSpeedMetersPerSecond));
        ValidatePositiveFinite(MaxReverseSpeedMetersPerSecond, nameof(MaxReverseSpeedMetersPerSecond));
        ValidatePositiveFinite(WheelbaseHalfLength, nameof(WheelbaseHalfLength));
        ValidatePositiveFinite(TrackHalfWidth, nameof(TrackHalfWidth));
        if (!float.IsFinite(WheelAttachHeightOffset))
            throw new ArgumentOutOfRangeException(nameof(WheelAttachHeightOffset), "Wheel attach height offset must be finite.");
        if (SteeringSmoothTimeSeconds is { } smoothTime)
            ValidateNonNegativeFinite(smoothTime, nameof(SteeringSmoothTimeSeconds));
        if (MinSpeedSteerFactor is { } minFactor && !(minFactor > 0f && minFactor <= 1f))
            throw new ArgumentOutOfRangeException(nameof(MinSpeedSteerFactor), "MinSpeedSteerFactor must be in (0, 1].");
        if (SpeedSteerFadeRange is { } fadeRange)
            ValidatePositiveFinite(fadeRange, nameof(SpeedSteerFadeRange));
        if (!Enum.IsDefined(WheelLayout))
            throw new ArgumentOutOfRangeException(nameof(WheelLayout), $"Unknown wheel layout {WheelLayout}.");
        if (WheelLayout == VehicleWheelLayout.TwoWheel)
        {
            ValidatePositiveFinite(UprightStiffness, nameof(UprightStiffness));
            ValidateNonNegativeFinite(UprightDamping, nameof(UprightDamping));
        }
    }

    private static void ValidatePositiveFinite(float value, string name)
    {
        if (!float.IsFinite(value) || value <= 0f)
            throw new ArgumentOutOfRangeException(name, $"{name} must be finite and positive.");
    }

    private static void ValidateNonNegativeFinite(float value, string name)
    {
        if (!float.IsFinite(value) || value < 0f)
            throw new ArgumentOutOfRangeException(name, $"{name} must be finite and non-negative.");
    }
}

/// <summary>Normalized driver control inputs for a single vehicle physics step.</summary>
/// <summary>Caller-supplied mechanical modifiers for one wheel, sampled at the start of a fixed step.</summary>
public readonly record struct VehicleWheelCondition(
    float GripScale, float SpringScale, float TravelScale, float ToeRadians,
    float ExtraRollingResistance, float SpeedLimitScale)
{
    public static VehicleWheelCondition Healthy { get; } = new(1f, 1f, 1f, 0f, 0f, 1f);
}

public readonly record struct VehicleInput(
    float Throttle,
    float Steer,
    float Brake = 0f,
    bool Handbrake = false);

/// <summary>Per-wheel suspension, contact, steering, and spin telemetry.</summary>
public readonly struct VehicleWheelState
{
    public VehicleWheelState(
        bool isGrounded,
        float compressionRatio,
        float suspensionLength,
        float steerAngleRadians,
        float spinAngleRadians,
        Vector3 hubWorldPosition,
        Vector3 contactPoint,
        Vector3 contactNormal,
        uint surfaceTag = 0)
    {
        IsGrounded = isGrounded;
        CompressionRatio = compressionRatio;
        SuspensionLength = suspensionLength;
        SteerAngleRadians = steerAngleRadians;
        SpinAngleRadians = spinAngleRadians;
        HubWorldPosition = hubWorldPosition;
        ContactPoint = contactPoint;
        ContactNormal = contactNormal;
        SurfaceTag = surfaceTag;
    }

    public bool IsGrounded { get; }
    public float CompressionRatio { get; }
    public float SuspensionLength { get; }
    public float SteerAngleRadians { get; }
    public float SpinAngleRadians { get; }
    public Vector3 HubWorldPosition { get; }
    public Vector3 ContactPoint { get; }
    public Vector3 ContactNormal { get; }

    /// <summary>
    /// The <see cref="PhysicsRayHit.SurfaceTag"/> under the wheel, zero when untagged or airborne. Map it to
    /// <see cref="VehicleWheelCondition.GripScale"/> for the next step.
    /// </summary>
    public uint SurfaceTag { get; }
}

[InlineArray(VehicleController.WheelCount)]
public struct VehicleWheelBuffer
{
    private VehicleWheelState _element0;
}

/// <summary>Snapshot of the vehicle chassis and its wheels after a physics step (unused slots stay default).</summary>
public readonly struct VehicleState
{
    public VehicleState(
        Vector3 position,
        Quaternion orientation,
        Vector3 linearVelocity,
        Vector3 angularVelocity,
        float forwardSpeedMetersPerSecond,
        int groundedWheelCount,
        VehicleWheelBuffer wheels)
    {
        Position = position;
        Orientation = orientation;
        LinearVelocity = linearVelocity;
        AngularVelocity = angularVelocity;
        ForwardSpeedMetersPerSecond = forwardSpeedMetersPerSecond;
        GroundedWheelCount = groundedWheelCount;
        Wheels = wheels;
    }

    public Vector3 Position { get; }
    public Quaternion Orientation { get; }
    public Vector3 LinearVelocity { get; }
    public Vector3 AngularVelocity { get; }
    public float ForwardSpeedMetersPerSecond { get; }
    public int GroundedWheelCount { get; }
    public VehicleWheelBuffer Wheels { get; }

    public Vector3 Forward => Vector3.Transform(-Vector3.UnitZ, Orientation);
    public Vector3 Right => Vector3.Transform(Vector3.UnitX, Orientation);
    public Vector3 Up => Vector3.Transform(Vector3.UnitY, Orientation);
}
