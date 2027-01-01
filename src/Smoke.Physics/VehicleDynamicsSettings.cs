namespace Smoke.Physics;

/// <summary>One point of an engine torque curve.</summary>
public readonly record struct VehicleTorquePoint(float Rpm, float TorqueNewtonMetres);

/// <summary>
/// Tire, drivetrain and aerodynamic parameters for <see cref="VehicleController.EnableWheelDynamics"/>.
/// Start from <see cref="Default"/> and change it with <c>with</c>; a bare <c>new()</c> does not validate.
/// Brake strength comes from <see cref="VehicleSettings.MaxBrakeForceNewtons"/>.
/// </summary>
public readonly record struct VehicleDynamicsSettings
{
    /// <summary>Peak friction coefficient: the largest tire force is this times the wheel's normal load.</summary>
    public float PeakFriction { get; init; }

    /// <summary>Slip angle, in radians, at which lateral force peaks.</summary>
    public float SlipAngleAtPeakRadians { get; init; }

    /// <summary>Slip ratio at which longitudinal force peaks.</summary>
    public float SlipRatioAtPeak { get; init; }

    /// <summary>Friction of a fully sliding tire as a fraction of the peak, in (0, 1].</summary>
    public float SlidingFriction { get; init; }

    /// <summary>Grip multiplier of the front axle; with <see cref="RearGripScale"/> it sets the handling balance.</summary>
    public float FrontGripScale { get; init; }

    /// <summary>Grip multiplier of the rear axle.</summary>
    public float RearGripScale { get; init; }

    /// <summary>Rotational inertia of one wheel, in kg·m².</summary>
    public float WheelInertia { get; init; }

    /// <summary>Rolling resistance torque as a fraction of normal load times wheel radius.</summary>
    public float RollingResistanceCoefficient { get; init; }

    /// <summary>Full-throttle torque curve, by increasing rpm; interpolated linearly and held flat past its ends. Copied on enabling.</summary>
    public VehicleTorquePoint[]? TorqueCurve { get; init; }

    public float IdleRpm { get; init; }

    /// <summary>Rev limiter: the engine stops driving the wheels above this speed.</summary>
    public float RedlineRpm { get; init; }

    /// <summary>Speed the engine holds at full throttle while the clutch slips from a standstill.</summary>
    public float LaunchRpm { get; init; }

    /// <summary>Engine drag torque with the throttle closed at redline, fading to zero at idle.</summary>
    public float EngineBrakingTorqueNewtonMetres { get; init; }

    /// <summary>Forward gear ratios from first to top, strictly decreasing. Copied on enabling.</summary>
    public float[]? GearRatios { get; init; }

    public float ReverseGearRatio { get; init; }

    public float FinalDriveRatio { get; init; }

    /// <summary>Automatic shifting goes up a gear above this road-speed engine rpm.</summary>
    public float UpshiftRpm { get; init; }

    /// <summary>Automatic shifting goes down a gear below this road-speed engine rpm.</summary>
    public float DownshiftRpm { get; init; }

    /// <summary>Time without drive torque during a gear change.</summary>
    public float ShiftTimeSeconds { get; init; }

    /// <summary>When true, forward gears change only through <see cref="VehicleWheelDynamics.ShiftUp"/> and <see cref="VehicleWheelDynamics.ShiftDown"/>.</summary>
    public bool ManualShifting { get; init; }

    /// <summary>Share of the drive torque sent to the front axle: 0 is rear-wheel, 1 front-wheel drive.</summary>
    public float FrontDriveShare { get; init; }

    /// <summary>Driven axle differential: share of the left-right speed difference removed every 1/60 s. 0 is open, 1 locked.</summary>
    public float DifferentialLock { get; init; }

    /// <summary>Share of the brake force on the front axle.</summary>
    public float FrontBrakeShare { get; init; }

    /// <summary>Anti-lock braking holds slip ratio within this value; 0 turns it off. The handbrake bypasses it.</summary>
    public float AbsSlipLimit { get; init; }

    /// <summary>Traction control holds driven slip ratio within this value; 0 turns it off.</summary>
    public float TractionControlSlipLimit { get; init; }

    /// <summary>Aerodynamic drag in newtons per (m/s)², about half air density times drag area.</summary>
    public float DragNewtonsPerSpeedSquared { get; init; }

    /// <summary>Downforce in newtons per (m/s)² of forward speed.</summary>
    public float DownforceNewtonsPerSpeedSquared { get; init; }

    /// <summary>Share of the downforce on the front axle.</summary>
    public float FrontDownforceShare { get; init; }

    /// <summary>A road car starting point, sized for <see cref="VehicleSettings.DefaultUtility"/>.</summary>
    public static VehicleDynamicsSettings Default => new()
    {
        PeakFriction = 1.05f,
        SlipAngleAtPeakRadians = 0.14f,
        SlipRatioAtPeak = 0.10f,
        SlidingFriction = 0.75f,
        FrontGripScale = 1f,
        RearGripScale = 1.05f,
        WheelInertia = 1.2f,
        RollingResistanceCoefficient = 0.015f,
        TorqueCurve =
        [
            new(1000f, 250f), new(3000f, 330f), new(4500f, 340f), new(6000f, 300f), new(6500f, 270f)
        ],
        IdleRpm = 900f,
        RedlineRpm = 6500f,
        LaunchRpm = 2800f,
        EngineBrakingTorqueNewtonMetres = 50f,
        GearRatios = [3.6f, 2.2f, 1.5f, 1.15f, 0.92f],
        ReverseGearRatio = 3.4f,
        FinalDriveRatio = 3.9f,
        UpshiftRpm = 5600f,
        DownshiftRpm = 2800f,
        ShiftTimeSeconds = 0.2f,
        FrontDriveShare = 0.4f,
        DifferentialLock = 0.1f,
        FrontBrakeShare = 0.62f,
        DragNewtonsPerSpeedSquared = 0.72f,
        DownforceNewtonsPerSpeedSquared = 0.25f,
        FrontDownforceShare = 0.45f
    };

    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> naming the first invalid parameter.</summary>
    public void Validate()
    {
        Positive(PeakFriction, nameof(PeakFriction));
        Positive(SlipAngleAtPeakRadians, nameof(SlipAngleAtPeakRadians));
        Positive(SlipRatioAtPeak, nameof(SlipRatioAtPeak));
        Positive(SlidingFriction, nameof(SlidingFriction));
        Share(SlidingFriction, nameof(SlidingFriction));
        Positive(FrontGripScale, nameof(FrontGripScale));
        Positive(RearGripScale, nameof(RearGripScale));
        Positive(WheelInertia, nameof(WheelInertia));
        NonNegative(RollingResistanceCoefficient, nameof(RollingResistanceCoefficient));
        NonNegative(IdleRpm, nameof(IdleRpm));
        Positive(RedlineRpm, nameof(RedlineRpm));
        if (IdleRpm >= RedlineRpm)
            Fail(nameof(IdleRpm), "IdleRpm must be below RedlineRpm.");
        if (!(LaunchRpm >= IdleRpm && LaunchRpm <= RedlineRpm))
            Fail(nameof(LaunchRpm), "LaunchRpm must lie between IdleRpm and RedlineRpm.");
        NonNegative(EngineBrakingTorqueNewtonMetres, nameof(EngineBrakingTorqueNewtonMetres));

        if (TorqueCurve is not { Length: > 0 })
            Fail(nameof(TorqueCurve), "TorqueCurve needs at least one point.");
        var previousRpm = -1f;
        foreach (var point in TorqueCurve!)
        {
            if (!float.IsFinite(point.Rpm) || point.Rpm <= previousRpm)
                Fail(nameof(TorqueCurve), "TorqueCurve rpm values must be non-negative and strictly increasing.");
            NonNegative(point.TorqueNewtonMetres, nameof(TorqueCurve));
            previousRpm = point.Rpm;
        }

        Positive(ReverseGearRatio, nameof(ReverseGearRatio));
        Positive(FinalDriveRatio, nameof(FinalDriveRatio));
        if (GearRatios is not { Length: > 0 })
            Fail(nameof(GearRatios), "GearRatios needs at least one forward gear.");
        for (var i = 0; i < GearRatios!.Length; i++)
        {
            Positive(GearRatios[i], nameof(GearRatios));
            if (i > 0 && GearRatios[i] >= GearRatios[i - 1])
                Fail(nameof(GearRatios), "GearRatios must be strictly decreasing.");
        }

        NonNegative(ShiftTimeSeconds, nameof(ShiftTimeSeconds));
        if (!ManualShifting)
        {
            Positive(UpshiftRpm, nameof(UpshiftRpm));
            NonNegative(DownshiftRpm, nameof(DownshiftRpm));
            if (UpshiftRpm > RedlineRpm)
                Fail(nameof(UpshiftRpm), "UpshiftRpm must not exceed RedlineRpm.");
            // An upshift must not land below the downshift point, or the gearbox hunts.
            for (var i = 1; i < GearRatios.Length; i++)
            {
                if (UpshiftRpm * GearRatios[i] / GearRatios[i - 1] <= DownshiftRpm)
                    Fail(nameof(DownshiftRpm), $"DownshiftRpm is too high for the step into gear {i + 1}; the gearbox would hunt.");
            }
        }

        Share(FrontDriveShare, nameof(FrontDriveShare));
        Share(DifferentialLock, nameof(DifferentialLock));
        Share(FrontBrakeShare, nameof(FrontBrakeShare));
        NonNegative(AbsSlipLimit, nameof(AbsSlipLimit));
        NonNegative(TractionControlSlipLimit, nameof(TractionControlSlipLimit));
        NonNegative(DragNewtonsPerSpeedSquared, nameof(DragNewtonsPerSpeedSquared));
        NonNegative(DownforceNewtonsPerSpeedSquared, nameof(DownforceNewtonsPerSpeedSquared));
        Share(FrontDownforceShare, nameof(FrontDownforceShare));
    }

    private static void Positive(float value, string name)
    {
        if (!float.IsFinite(value) || value <= 0f)
            Fail(name, $"{name} must be finite and positive.");
    }

    private static void NonNegative(float value, string name)
    {
        if (!float.IsFinite(value) || value < 0f)
            Fail(name, $"{name} must be finite and non-negative.");
    }

    private static void Share(float value, string name)
    {
        if (!(value >= 0f && value <= 1f))
            Fail(name, $"{name} must be between 0 and 1.");
    }

    private static void Fail(string name, string message) => throw new ArgumentOutOfRangeException(name, message);
}
