namespace Smoke.Navigation;

/// <summary>What a vehicle can do, used to build a <see cref="CourseDriveProfile"/>. Keep some reserve below the tires' limits.</summary>
/// <param name="MaxSpeed">Top speed in m/s.</param>
/// <param name="LateralAcceleration">Cornering acceleration in m/s² that the tires hold on flat ground.</param>
/// <param name="BrakingDeceleration">Straight-line braking in m/s².</param>
/// <param name="Acceleration">Straight-line acceleration in m/s².</param>
/// <param name="HalfWidth">Half the vehicle width in meters.</param>
public readonly record struct CourseDriveLimits(
    float MaxSpeed, float LateralAcceleration, float BrakingDeceleration, float Acceleration, float HalfWidth)
{
    /// <summary>Distance in meters kept between the vehicle side and the course edge.</summary>
    public float EdgeMargin { get; init; } = 0.5f;

    /// <summary>Gravity along -Y in m/s².</summary>
    public float Gravity { get; init; } = 9.81f;

    internal void Validate()
    {
        Positive(MaxSpeed, nameof(MaxSpeed));
        Positive(LateralAcceleration, nameof(LateralAcceleration));
        Positive(BrakingDeceleration, nameof(BrakingDeceleration));
        Positive(Acceleration, nameof(Acceleration));
        Positive(HalfWidth, nameof(HalfWidth));
        Positive(Gravity, nameof(Gravity));
        if (!(EdgeMargin >= 0f && float.IsFinite(EdgeMargin)))
            throw new ArgumentOutOfRangeException(nameof(EdgeMargin), "EdgeMargin must be finite and non-negative.");
    }

    private static void Positive(float value, string name)
    {
        if (!(value > 0f && float.IsFinite(value)))
            throw new ArgumentOutOfRangeException(name, $"{name} must be finite and positive.");
    }
}
