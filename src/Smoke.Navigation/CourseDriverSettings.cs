namespace Smoke.Navigation;

/// <summary>Per-car geometry and tuning of a <see cref="CourseDriver"/>.</summary>
/// <param name="Wheelbase">Distance between the axles in meters.</param>
/// <param name="MaxSteerAngle">Front wheel angle in radians at full steering input and low speed.</param>
public readonly record struct CourseDriverSettings(float Wheelbase, float MaxSteerAngle)
{
    /// <summary>
    /// For vehicles that reduce the steering angle with speed: the angle scales by <c>1 - speed / SteerFadeSpeed</c>,
    /// not below <see cref="MinSteerFactor"/>.
    /// </summary>
    public float SteerFadeSpeed { get; init; } = float.PositiveInfinity;

    /// <summary>Smallest share of <see cref="MaxSteerAngle"/> left at speed.</summary>
    public float MinSteerFactor { get; init; } = 1f;

    /// <summary>Share of the profile's cornering grip this car uses; speeds scale by its square root.</summary>
    public float GripScale { get; init; } = 1f;

    /// <summary>Speed cap in m/s.</summary>
    public float TopSpeed { get; init; } = float.PositiveInfinity;

    /// <summary>Offset in meters added to the profile's line; positive is right.</summary>
    public float LateralBias { get; init; }

    /// <summary>Steering lookahead in meters at standstill.</summary>
    public float LookaheadDistance { get; init; } = 3.5f;

    /// <summary>Lookahead added per m/s, in seconds.</summary>
    public float LookaheadSeconds { get; init; } = 0.35f;

    /// <summary>Vehicle length in meters, used against opponents.</summary>
    public float Length { get; init; } = 4.5f;

    /// <summary>Bumper-to-bumper gap in meters kept when stuck behind a car.</summary>
    public float FollowGap { get; init; } = 3f;

    /// <summary>Side-to-side gap in meters kept when passing.</summary>
    public float SideClearance { get; init; } = 1.2f;

    /// <summary>How fast the car leaves or rejoins the line for traffic, in m/s sideways.</summary>
    public float LateralRate { get; init; } = 3f;

    internal void Validate()
    {
        Require(Wheelbase > 0f && float.IsFinite(Wheelbase), nameof(Wheelbase));
        Require(MaxSteerAngle > 0f && MaxSteerAngle < MathF.PI / 2f, nameof(MaxSteerAngle));
        Require(SteerFadeSpeed > 0f, nameof(SteerFadeSpeed));
        Require(MinSteerFactor is > 0f and <= 1f, nameof(MinSteerFactor));
        Require(GripScale > 0f && float.IsFinite(GripScale), nameof(GripScale));
        Require(TopSpeed >= 0f, nameof(TopSpeed));
        Require(float.IsFinite(LateralBias), nameof(LateralBias));
        Require(LookaheadDistance > 0f && float.IsFinite(LookaheadDistance), nameof(LookaheadDistance));
        Require(LookaheadSeconds >= 0f && float.IsFinite(LookaheadSeconds), nameof(LookaheadSeconds));
        Require(Length > 0f && float.IsFinite(Length), nameof(Length));
        Require(FollowGap >= 0f && float.IsFinite(FollowGap), nameof(FollowGap));
        Require(SideClearance >= 0f && float.IsFinite(SideClearance), nameof(SideClearance));
        Require(LateralRate > 0f && float.IsFinite(LateralRate), nameof(LateralRate));
    }

    private static void Require(bool valid, string name)
    {
        if (!valid) throw new ArgumentOutOfRangeException(name, $"{name} is out of range.");
    }
}
