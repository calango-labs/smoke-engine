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

    /// <summary>
    /// Computes a world-space root translation delta (meters) and planar yaw delta (radians around +Y)
    /// across a phase advance that may wrap across the clip end (<paramref name="wrapped"/> = <c>true</c>),
    /// enforcing per-step and optional cumulative correction budgets and returning zero delta when the
    /// target is unavailable/lost so the caller never teleports.
    /// The caller owns the character transform and must apply the returned delta exactly once per step.
    /// </summary>
    public static bool ComputeStepDeltaBounded(
        Vector3 currentPosition,
        float currentYawRadians,
        float previousPhase,
        float currentPhase,
        bool wrapped,
        in MotionWarpWindow window,
        in MotionWarpTarget target,
        bool targetAvailable,
        ref float accumulatedTranslationMeters,
        out Vector3 translationDelta,
        out float yawDeltaRadians,
        float maxStepTranslationMeters = DefaultMaxStepTranslationMeters,
        float maxStepYawRadians = DefaultMaxStepYawRadians,
        float maxTotalCorrectionMeters = float.PositiveInfinity)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(currentPosition);
        ArgumentOutOfRangeException.ThrowIfNotFinite(currentYawRadians);
        ArgumentOutOfRangeException.ThrowIfNotFinite(previousPhase);
        ArgumentOutOfRangeException.ThrowIfNotFinite(currentPhase);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(accumulatedTranslationMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxStepTranslationMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxStepYawRadians);
        if (float.IsNaN(maxTotalCorrectionMeters) || maxTotalCorrectionMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(maxTotalCorrectionMeters));

        translationDelta = Vector3.Zero;
        yawDeltaRadians = 0f;

        if (!targetAvailable || window.EndPhase <= window.StartPhase)
            return false;

        // Unwrap phase when the step crosses the clip end boundary [previousPhase -> 1.0] + [0.0 -> currentPhase].
        var effectiveCurrent = wrapped && currentPhase < previousPhase ? currentPhase + 1f : currentPhase;
        if (effectiveCurrent <= previousPhase)
            return false;

        // Evaluate overlap against [window.StartPhase, window.EndPhase] (and shifted +1 if wrapped).
        var applied = ComputeWindowContribution(
            currentPosition,
            currentYawRadians,
            previousPhase,
            effectiveCurrent,
            window.StartPhase,
            window.EndPhase,
            in target,
            ref accumulatedTranslationMeters,
            maxStepTranslationMeters,
            maxStepYawRadians,
            maxTotalCorrectionMeters,
            out var delta1,
            out var yaw1);

        if (wrapped && effectiveCurrent > 1f)
        {
            var remainingStepBudget = MathF.Max(0f, maxStepTranslationMeters - delta1.Length());
            var remainingYawBudget = MathF.Max(0f, maxStepYawRadians - MathF.Abs(yaw1));
            if ((remainingStepBudget > 1e-6f || remainingYawBudget > 1e-6f) &&
                ComputeWindowContribution(
                    currentPosition + delta1,
                    WrapAngle(currentYawRadians + yaw1),
                    previousPhase,
                    effectiveCurrent,
                    window.StartPhase + 1f,
                    window.EndPhase + 1f,
                    in target,
                    ref accumulatedTranslationMeters,
                    MathF.Max(1e-6f, remainingStepBudget),
                    MathF.Max(1e-6f, remainingYawBudget),
                    maxTotalCorrectionMeters,
                    out var delta2,
                    out var yaw2))
            {
                delta1 += delta2;
                yaw1 = WrapAngle(yaw1 + yaw2);
                applied = true;
            }
        }

        translationDelta = delta1;
        yawDeltaRadians = yaw1;
        return applied;
    }

    private static bool ComputeWindowContribution(
        Vector3 currentPosition,
        float currentYawRadians,
        float previousPhase,
        float effectiveCurrent,
        float windowStart,
        float windowEnd,
        in MotionWarpTarget target,
        ref float accumulatedTranslationMeters,
        float maxStepTranslationMeters,
        float maxStepYawRadians,
        float maxTotalCorrectionMeters,
        out Vector3 translationDelta,
        out float yawDeltaRadians)
    {
        translationDelta = Vector3.Zero;
        yawDeltaRadians = 0f;

        if (effectiveCurrent <= windowStart || previousPhase >= windowEnd)
            return false;

        var clampedPrev = Math.Clamp(previousPhase, windowStart, windowEnd);
        var clampedCur = Math.Clamp(effectiveCurrent, windowStart, windowEnd);
        var remaining = windowEnd - clampedPrev;
        if (remaining <= 1e-5f)
            return false;

        var fraction = Math.Clamp((clampedCur - clampedPrev) / remaining, 0f, 1f);
        var warped = false;

        if (target.WarpPosition)
        {
            var remainingTotalBudget = float.IsPositiveInfinity(maxTotalCorrectionMeters)
                ? maxStepTranslationMeters
                : MathF.Max(0f, maxTotalCorrectionMeters - accumulatedTranslationMeters);

            var cap = MathF.Min(maxStepTranslationMeters, remainingTotalBudget);
            if (cap > 1e-6f)
            {
                var delta = (target.WorldPosition - currentPosition) * fraction;
                var len = delta.Length();
                if (len > cap)
                {
                    delta *= cap / len;
                    len = cap;
                }

                translationDelta = delta;
                accumulatedTranslationMeters += len;
                warped = true;
            }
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

    /// <summary>
    /// Computes a world-space <see cref="MotionWarpTarget"/> relative to an anchor pose (for example,
    /// positioning a secondary participant relative to a leader or moving object without coupling to physics).
    /// </summary>
    public static MotionWarpTarget ComputeRelativeAnchorTarget(
        Vector3 anchorPosition,
        float anchorYawRadians,
        Vector3 localOffset,
        float localYawOffsetRadians = 0f,
        bool warpPosition = true,
        bool warpRotation = true)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(anchorPosition);
        ArgumentOutOfRangeException.ThrowIfNotFinite(anchorYawRadians);
        ArgumentOutOfRangeException.ThrowIfNotFinite(localOffset);
        ArgumentOutOfRangeException.ThrowIfNotFinite(localYawOffsetRadians);

        var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, anchorYawRadians);
        var worldPos = anchorPosition + Vector3.Transform(localOffset, rot);
        var worldYaw = WrapAngle(anchorYawRadians + localYawOffsetRadians);
        return new MotionWarpTarget(worldPos, worldYaw, warpPosition, warpRotation);
    }

    /// <summary>
    /// Checks whether a participant's current pose lies within caller-authorized distance and yaw limits
    /// of <paramref name="target"/> before beginning a synchronized warp.
    /// </summary>
    public static bool IsWithinAlignmentLimits(
        Vector3 currentPosition,
        float currentYawRadians,
        in MotionWarpTarget target,
        float maxDistanceMeters,
        float maxYawRadians)
    {
        if (!float.IsFinite(maxDistanceMeters) || maxDistanceMeters < 0f ||
            !float.IsFinite(maxYawRadians) || maxYawRadians < 0f)
            return false;

        if (target.WarpPosition)
        {
            if (!IsFinite(currentPosition) || !IsFinite(target.WorldPosition))
                return false;

            var distSq = Vector3.DistanceSquared(currentPosition, target.WorldPosition);
            if (!float.IsFinite(distSq) || distSq > maxDistanceMeters * maxDistanceMeters)
                return false;
        }

        if (target.WarpRotation)
        {
            if (!float.IsFinite(currentYawRadians) || !float.IsFinite(target.WorldYawRadians))
                return false;

            if (MathF.Abs(WrapAngle(target.WorldYawRadians - currentYawRadians)) > maxYawRadians)
                return false;
        }

        return true;
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
