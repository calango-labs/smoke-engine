namespace Smoke.Characters;

/// <summary>Character movement posture controlling speed, acoustic noise, visual exposure, and camera framing.</summary>
public enum MovementStance : byte
{
    Crouched = 0,
    Standing = 1,
    Sprinting = 2
}

/// <summary>Gameplay and camera modifiers associated with a <see cref="MovementStance"/>.</summary>
public readonly record struct StanceProfile(
    float SpeedMultiplier,
    float NoiseMultiplier,
    float VisibilityMultiplier,
    float CameraHeightOffset)
{
    public static StanceProfile Crouched => new(0.58f, 0.38f, 0.55f, -0.42f);
    public static StanceProfile Standing => new(1.0f, 1.0f, 1.0f, 0f);
    public static StanceProfile Sprinting => new(1.63f, 2.10f, 1.25f, 0f);

    /// <summary>Returns the profile corresponding to <paramref name="stance"/>.</summary>
    public static StanceProfile For(MovementStance stance) => stance switch
    {
        MovementStance.Crouched => Crouched,
        MovementStance.Sprinting => Sprinting,
        _ => Standing
    };
}
