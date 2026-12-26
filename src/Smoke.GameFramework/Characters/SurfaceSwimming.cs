using System.Numerics;

namespace Smoke.Characters;

/// <summary>Swimming and diving rules for the on-foot player. The capsule's feet remain below the waterline.</summary>
public static class SurfaceSwimming
{
    private const float ShoulderSubmersion = 0.11f;
    private const float WristSubmersion = 0.13f;

    /// <summary>Surface presentation offset when the float pose would leave the shoulders too high.</summary>
    public static float ShoulderDrawOffset(float shoulderY, float waterY, float surfaceWeight) =>
        MathF.Min(0f, waterY - ShoulderSubmersion - shoulderY) * surfaceWeight;

    /// <summary>Allows the traveling swimmer to breathe once the body reaches the surface.</summary>
    public static float BreathingDrawOffset(float shoulderY, float headY, float waterY, float travelingSurfaceWeight)
    {
        var proximity = Math.Clamp((shoulderY - waterY + 0.28f) / 0.12f, 0f, 1f);
        return Math.Clamp(waterY + 0.04f - headY, 0f, 0.18f) * travelingSurfaceWeight * proximity;
    }

    /// <summary>Wrist target relative to its shoulder, in the swimmer's heading frame before body pitch.</summary>
    public static Vector3 StrokeHandOffset(float sweep, float reach, float travel, float shoulderY, float waterY, float surfaceWeight)
    {
        var spread = 0.18f + 0.12f * sweep;
        var height = -0.17f + 0.07f * reach;
        var forward = -float.Lerp(0.24f, 0.36f, travel) - 0.12f * reach;
        height = float.Lerp(height, MathF.Min(height, waterY - WristSubmersion - shoulderY), surfaceWeight);
        return new Vector3(spread, height, forward);
    }

    public static bool IsDiving(bool wasDiving, int verticalInput, float waterDepth, float feetBelowSurface) =>
        SwimmingProfile.Default.IsDiving(wasDiving, verticalInput, waterDepth, feetBelowSurface);

    public static float DiveVerticalVelocity(float feetY, float waterY, float groundY, int verticalInput, float deltaSeconds) =>
        SwimmingProfile.Default.DiveVerticalVelocity(feetY, waterY, groundY, verticalInput, deltaSeconds);

    public static bool IsSwimming(bool wasSwimming, float waterDepth, float feetBelowSurface) =>
        SwimmingProfile.Default.IsSwimming(wasSwimming, waterDepth, feetBelowSurface);

    public static Vector2 HorizontalVelocity(Vector2 groundVelocity) =>
        SwimmingProfile.Default.HorizontalVelocity(groundVelocity);

    public static float TargetFeetHeight(float waterY, float groundY) =>
        SwimmingProfile.Default.TargetFeetHeight(waterY, groundY);

    public static float VerticalVelocity(float feetY, float waterY, float nextGroundY) =>
        SwimmingProfile.Default.VerticalVelocity(feetY, waterY, nextGroundY);

    public static float VerticalVelocity(float feetY, float waterY, float nextGroundY, float waterRiseRate) =>
        SwimmingProfile.Default.VerticalVelocity(feetY, waterY, nextGroundY, waterRiseRate);
}

/// <summary>Depths in metres and speed caps in metres per second for a swimmer.</summary>
public readonly record struct SwimmingProfile(float EnterDepth, float ExitDepth, float FloatDepth,
    float MinimumDiveDepth, float MinimumSubmersion, float SpeedScale, float MaxSpeed,
    float DiveSpeed, float AscentSpeed, float MaxSinkSpeed, float MaxRiseSpeed)
{
    public static SwimmingProfile Default => new(1.22f, 1.02f, 1.15f, 2.25f, 0.55f, 0.46f, 1.65f, 1.55f, 1.9f, 2.2f, 4f);

    public bool IsDiving(bool wasDiving, int verticalInput, float waterDepth, float feetBelowSurface) =>
        waterDepth >= MinimumDiveDepth &&
        (verticalInput < 0 || (wasDiving && feetBelowSurface > FloatDepth + 0.06f));

    public float DiveVerticalVelocity(float feetY, float waterY, float groundY, int verticalInput, float deltaSeconds)
    {
        var floor = groundY + 0.08f;
        var surface = TargetFeetHeight(waterY, groundY);
        var requested = verticalInput < 0 ? -DiveSpeed : verticalInput > 0 ? AscentSpeed : 0f;
        return Math.Clamp(requested, MathF.Min(0f, (floor - feetY) / deltaSeconds),
            MathF.Max(0f, (surface - feetY) / deltaSeconds));
    }

    public bool IsSwimming(bool wasSwimming, float waterDepth, float feetBelowSurface) =>
        waterDepth >= (wasSwimming ? ExitDepth : EnterDepth) && feetBelowSurface >= MinimumSubmersion;

    public Vector2 HorizontalVelocity(Vector2 groundVelocity)
    {
        var speed = groundVelocity.Length();
        return speed > 0f ? groundVelocity * (MathF.Min(speed * SpeedScale, MaxSpeed) / speed) : Vector2.Zero;
    }

    public float TargetFeetHeight(float waterY, float groundY) =>
        MathF.Max(waterY - FloatDepth, groundY + 0.06f);

    public float VerticalVelocity(float feetY, float waterY, float nextGroundY) =>
        Math.Clamp((TargetFeetHeight(waterY, nextGroundY) - feetY) * 6f, -MaxSinkSpeed, MaxRiseSpeed);

    /// <summary>
    /// Floating over a moving surface: the proportional pull of <see cref="VerticalVelocity(float, float, float)"/> plus the
    /// surface's own vertical speed, so the swimmer rides the swell instead of trailing it. A rate of zero matches the still-water rule.
    /// </summary>
    public float VerticalVelocity(float feetY, float waterY, float nextGroundY, float waterRiseRate) =>
        Math.Clamp((TargetFeetHeight(waterY, nextGroundY) - feetY) * 6f + waterRiseRate, -MaxSinkSpeed, MaxRiseSpeed);
}
