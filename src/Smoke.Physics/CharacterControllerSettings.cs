using Smoke.Extensions;

namespace Smoke.Physics;

/// <summary>Shape and movement limits for a <see cref="CharacterController"/>. Distances are meters, speeds meters per second.</summary>
/// <remarks>The character stands upright along world +Y. <see cref="Height"/> includes both hemispheres.</remarks>
public sealed record CharacterControllerSettings
{
    /// <summary>Capsule radius. A collider closer than this to the capsule axis blocks the character.</summary>
    public float Radius { get; init; } = 0.35f;

    /// <summary>Total capsule height from the feet to the top of the head. Must exceed twice the radius.</summary>
    public float Height { get; init; } = 1.8f;

    /// <summary>The tallest ledge above the feet the character climbs while grounded. Must be below the radius.</summary>
    public float MaxStepHeight { get; init; } = 0.3f;

    /// <summary>The steepest surface, in degrees from horizontal, that supports the character. Steeper surfaces block horizontal movement and the character slides down them.</summary>
    public float MaxSlopeDegrees { get; init; } = 45f;

    /// <summary>How far below the feet a grounded character searches for ground to stay attached when walking down slopes and steps.</summary>
    public float GroundSnapDistance { get; init; } = 0.3f;

    /// <summary>The upward speed a jump request sets while grounded. Zero disables jumping.</summary>
    public float JumpSpeed { get; init; } = 5f;

    /// <summary>How long, in seconds, after losing the ground without jumping a jump still counts as a ground jump. Zero disables it.</summary>
    /// <remarks>
    /// Rounded to the nearest whole number of steps. When this or <see cref="MaxAirJumps"/> is set, every jump needs a
    /// new press: a step with <see cref="CharacterInput.Jump"/> after one without it.
    /// </remarks>
    public float CoyoteTime { get; init; }

    /// <summary>How many times the character can jump again before landing. Zero disables air jumps.</summary>
    /// <remarks>An air jump sets the upward speed to <see cref="JumpSpeed"/>, unless the character already rises faster.</remarks>
    public int MaxAirJumps { get; init; }

    /// <summary>The horizontal force, in newtons, applied to a dynamic body the character walks into. Zero disables pushing.</summary>
    public float PushForce { get; init; }

    /// <summary>Includes the capsule in contacts with opted-in characters and allows moving dynamic bodies to displace it.</summary>
    public bool EnableCharacterContacts { get; init; }

    /// <summary>Effective mass in kilograms when momentum is exchanged with a vehicle.</summary>
    public float VehicleContactMassKg { get; init; } = 75f;

    /// <summary>The separation the character keeps from colliders so that sweeps start outside them.</summary>
    /// <remarks>Queries use a capsule shrunk by this distance, so the nominal capsule still touches what it stands on.</remarks>
    public float ContactSkin { get; init; } = 0.005f;

    internal float MinGroundNormalY => MathF.Cos(MaxSlopeDegrees * (MathF.PI / 180));

    internal void Validate()
    {
        RequirePositive(Radius, nameof(Radius));
        RequirePositive(Height, nameof(Height));
        if (Height <= 2 * Radius)
            throw new ArgumentOutOfRangeException(nameof(Height), "Height must exceed twice the radius.");
        RequireNonNegative(MaxStepHeight, nameof(MaxStepHeight));
        if (MaxStepHeight >= Radius)
            throw new ArgumentOutOfRangeException(nameof(MaxStepHeight), "The step height must be below the radius.");
        if (!float.IsFinite(MaxSlopeDegrees) || MaxSlopeDegrees <= 0 || MaxSlopeDegrees >= 90)
            throw new ArgumentOutOfRangeException(nameof(MaxSlopeDegrees), "The slope limit must be between 0 and 90 degrees.");
        RequireNonNegative(GroundSnapDistance, nameof(GroundSnapDistance));
        RequireNonNegative(JumpSpeed, nameof(JumpSpeed));
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(CoyoteTime);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxAirJumps);
        RequireNonNegative(PushForce, nameof(PushForce));
        RequirePositive(VehicleContactMassKg, nameof(VehicleContactMassKg));
        RequirePositive(ContactSkin, nameof(ContactSkin));
        if (ContactSkin > Radius * 0.25f)
            throw new ArgumentOutOfRangeException(nameof(ContactSkin), "The contact skin must be at most a quarter of the radius.");
    }

    private static void RequirePositive(float value, string name)
    {
        if (!float.IsFinite(value) || value <= 0)
            throw new ArgumentOutOfRangeException(name, "The value must be finite and positive.");
    }

    private static void RequireNonNegative(float value, string name)
    {
        if (!float.IsFinite(value) || value < 0)
            throw new ArgumentOutOfRangeException(name, "The value must be finite and non-negative.");
    }
}
