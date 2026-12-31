namespace Smoke.Camera;

/// <summary>
/// Tuning for <see cref="VehicleChaseCamera"/>. The defaults are open-world street driving; a racing game typically
/// raises <see cref="FullFramingSpeedMetersPerSecond"/> and the fast distance and field of view. Start from
/// <see cref="Default"/> or <c>new()</c>: <c>default(ChaseCameraSettings)</c> is all zeros.
/// </summary>
public readonly record struct ChaseCameraSettings
{
    public ChaseCameraSettings() { }

    public static ChaseCameraSettings Default => new();

    /// <summary>Speed at which the speed-dependent framing reaches its far setting.</summary>
    public float FullFramingSpeedMetersPerSecond { get; init; } = VehicleChaseCamera.FullFramingSpeedMetersPerSecond;

    /// <summary>Height of the orbit pivot above the vehicle.</summary>
    public float PivotHeightMeters { get; init; } = 2.2f;

    public float RestLookAheadMeters { get; init; } = 1.0f;
    public float FastLookAheadMeters { get; init; } = 2.5f;
    public float RestDistanceMeters { get; init; } = 7.0f;
    public float FastDistanceMeters { get; init; } = 8.6f;
    public float BaseVerticalFovRadians { get; init; } = VehicleChaseCamera.BaseVerticalFovRadians;

    /// <summary>Field of view added at full framing speed.</summary>
    public float FastFovGainRadians { get; init; } = 0.10f;

    public float ReverseFollowSpeedMetersPerSecond { get; init; } = VehicleChaseCamera.ReverseFollowSpeedMetersPerSecond;
    public float ReverseFollowDelaySeconds { get; init; } = VehicleChaseCamera.ReverseFollowDelaySeconds;
    public float ForwardResumeSpeedMetersPerSecond { get; init; } = VehicleChaseCamera.ForwardResumeSpeedMetersPerSecond;

    /// <summary>Forward speed above which the camera swings to trail the vehicle.</summary>
    public float ForwardFollowSpeedMetersPerSecond { get; init; } = 1.2f;

    public float ForwardSmoothSeconds { get; init; } = 0.35f;
    public float ReverseSmoothSeconds { get; init; } = 0.55f;
}
