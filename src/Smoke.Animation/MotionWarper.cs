using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Animation;

/// <summary>World-space target transform for <see cref="MotionWarper"/>.</summary>
public readonly record struct MotionWarpTarget(
    Vector3 WorldPosition,
    float WorldYawRadians,
    bool WarpPosition = true,
    bool WarpRotation = true);

/// <summary>Normalized clip phase window [StartPhase, EndPhase] during which root warping is active.</summary>
public readonly record struct MotionWarpWindow(float StartPhase, float EndPhase);

/// <summary>
/// Allocation-free root Motion Warping solver (UE5 pattern) that spreads remaining position and yaw error
/// smoothly across an authored phase window so interactions (workbenches, doors, vaults, vehicles) align
/// cleanly without teleporting or altering the authored clip's limb animation.
/// </summary>
public static class MotionWarper
{
    public const float DefaultMaxStepTranslationMeters = 0.25f;
    public const float DefaultMaxStepYawRadians = 0.35f;

    /// <summary>
    /// Computes the per-step root translation delta and yaw delta for the current warp window advance.
    /// Returns true when warping was applied on this step.
    /// </summary>
    public static bool ComputeStepDelta(
        Vector3 currentPosition,
        float currentYawRadians,
        float previousPhase,
        float currentPhase,
        in MotionWarpWindow window,
        in MotionWarpTarget target,
        out Vector3 translationDelta,
        out float yawDeltaRadians,
        float maxStepTranslationMeters = DefaultMaxStepTranslationMeters,
        float maxStepYawRadians = DefaultMaxStepYawRadians)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(currentPosition);
        ArgumentOutOfRangeException.ThrowIfNotFinite(currentYawRadians);
        ArgumentOutOfRangeException.ThrowIfNotFinite(previousPhase);
        ArgumentOutOfRangeException.ThrowIfNotFinite(currentPhase);
        ArgumentOutOfRangeException.ThrowIfNotFinite(window.StartPhase);
        ArgumentOutOfRangeException.ThrowIfNotFinite(window.EndPhase);
        ArgumentOutOfRangeException.ThrowIfNotFinite(target.WorldPosition);
        ArgumentOutOfRangeException.ThrowIfNotFinite(target.WorldYawRadians);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxStepTranslationMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxStepYawRadians);

        translationDelta = Vector3.Zero;
        yawDeltaRadians = 0f;

        if (window.EndPhase <= window.StartPhase || currentPhase <= previousPhase)
            return false;
        if (currentPhase <= window.StartPhase || previousPhase >= window.EndPhase)
            return false;

        var clampedPrev = Math.Clamp(previousPhase, window.StartPhase, window.EndPhase);
        var clampedCur = Math.Clamp(currentPhase, window.StartPhase, window.EndPhase);
        var remaining = window.EndPhase - clampedPrev;
        if (remaining <= 1e-5f)
            return false;

        var fraction = Math.Clamp((clampedCur - clampedPrev) / remaining, 0f, 1f);
        var warped = false;

        if (target.WarpPosition)
        {
            var delta = (target.WorldPosition - currentPosition) * fraction;
            var lenSq = delta.LengthSquared();
            if (lenSq > maxStepTranslationMeters * maxStepTranslationMeters)
                delta *= maxStepTranslationMeters / MathF.Sqrt(lenSq);
            translationDelta = delta;
            warped = true;
        }

        if (target.WarpRotation)
        {
            var rawYaw = WrapAngle(target.WorldYawRadians - currentYawRadians) * fraction;
            yawDeltaRadians = Math.Clamp(rawYaw, -maxStepYawRadians, maxStepYawRadians);
            warped = true;
        }

        return warped;
    }

    private static float WrapAngle(float radians)
    {
        var wrapped = MathF.Atan2(MathF.Sin(radians), MathF.Cos(radians));
        return float.IsFinite(wrapped) ? wrapped : 0f;
    }
}
