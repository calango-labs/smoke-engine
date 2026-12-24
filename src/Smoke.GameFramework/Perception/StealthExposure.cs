using Smoke.Extensions;
using Smoke.Characters;
using System.Numerics;

namespace Smoke.Perception;

/// <summary>Evaluated visual exposure, concealment, acoustic output, and cover state for stealth gameplay.</summary>
public readonly record struct StealthExposureSample(
    float VisualExposure,
    float ConcealmentFactor,
    float AcousticExposure,
    bool InCover);

/// <summary>
/// Allocation-free stealth exposure evaluation combining movement stance, foliage cover,
/// ambient lighting/shadow, flashlight state, and motion.
/// </summary>
public static class StealthExposure
{
    public static StealthExposureSample Evaluate(
        MovementStance stance,
        float foliageCover,
        float ambientLightFactor,
        bool flashlightOn,
        bool isMoving)
    {
        ArgumentOutOfRangeException.ThrowIfNotNormalized(foliageCover);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(ambientLightFactor);

        var profile = StanceProfile.For(stance);
        var rawConcealment = 0f;
        if (!flashlightOn && stance != MovementStance.Sprinting)
        {
            var foliageBonus = stance == MovementStance.Crouched ? foliageCover * 0.55f : foliageCover * 0.18f;
            var shadowBonus = (1f - ambientLightFactor) * (stance == MovementStance.Crouched ? 0.35f : 0.15f);
            rawConcealment = foliageBonus + shadowBonus;
            if (isMoving)
                rawConcealment *= 0.78f;
        }

        var concealment = Math.Clamp(rawConcealment, 0f, 0.72f);
        var visualExposure = flashlightOn
            ? MathF.Max(1.05f, profile.VisibilityMultiplier)
            : Math.Clamp(profile.VisibilityMultiplier * (1f - concealment), 0.15f, 1.5f);
        var acousticExposure = isMoving ? profile.NoiseMultiplier : 0f;
        var inCover = stance == MovementStance.Crouched && !flashlightOn && concealment >= 0.25f;
        return new StealthExposureSample(visualExposure, concealment, acousticExposure, inCover);
    }
}

/// <summary>
/// Allocation-free geometric eligibility check for a silent takedown from behind an unaware target.
/// </summary>
public static class StealthTakedownQuery
{
    public static bool CanTakedown(
        Vector3 attackerPos,
        Vector3 attackerForward,
        Vector3 targetPos,
        Vector2 targetFacing,
        bool targetAlerted,
        float maxRangeMeters = 1.95f,
        bool targetDormant = false,
        float attackerAcousticExposure = 0f,
        float maxAcousticExposure = 0.65f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(attackerPos);
        ArgumentOutOfRangeException.ThrowIfNotFinite(attackerForward);
        ArgumentOutOfRangeException.ThrowIfNotFinite(targetPos);
        ArgumentOutOfRangeException.ThrowIfNotFinite(targetFacing);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxRangeMeters);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(attackerAcousticExposure);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(maxAcousticExposure);

        if (targetAlerted || attackerAcousticExposure > maxAcousticExposure || MathF.Abs(targetPos.Y - attackerPos.Y) > 0.90f)
            return false;

        var toTarget = new Vector2(targetPos.X - attackerPos.X, targetPos.Z - attackerPos.Z);
        var distSq = toTarget.LengthSquared();
        if (distSq <= 1e-6f || distSq > maxRangeMeters * maxRangeMeters)
            return false;

        var attackerFwd = new Vector2(attackerForward.X, attackerForward.Z);
        if (attackerFwd.LengthSquared() <= 1e-6f)
            return false;

        toTarget /= MathF.Sqrt(distSq);
        attackerFwd = Vector2.Normalize(attackerFwd);
        if (Vector2.Dot(attackerFwd, toTarget) < 0.50f)
            return false;

        if (targetDormant)
            return true;

        if (targetFacing.LengthSquared() <= 1e-6f)
            return false;

        var unitTargetFacing = Vector2.Normalize(targetFacing);
        return Vector2.Dot(toTarget, unitTargetFacing) >= 0.25f;
    }
}

/// <summary>
/// Allocation-free geometric eligibility check for finishing an incapacitated target downed on the ground.
/// </summary>
public static class GroundFinisherQuery
{
    public static bool CanFinish(
        Vector3 attackerPos,
        Vector3 attackerForward,
        Vector3 targetPos,
        bool targetIncapacitated,
        float maxRangeMeters = 1.85f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(attackerPos);
        ArgumentOutOfRangeException.ThrowIfNotFinite(attackerForward);
        ArgumentOutOfRangeException.ThrowIfNotFinite(targetPos);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxRangeMeters);

        if (!targetIncapacitated || MathF.Abs(targetPos.Y - attackerPos.Y) > 0.95f)
            return false;

        var toTarget = new Vector2(targetPos.X - attackerPos.X, targetPos.Z - attackerPos.Z);
        var distSq = toTarget.LengthSquared();
        if (distSq <= 1e-6f || distSq > maxRangeMeters * maxRangeMeters)
            return false;

        var attackerFwd = new Vector2(attackerForward.X, attackerForward.Z);
        if (attackerFwd.LengthSquared() <= 1e-6f)
            return false;

        toTarget /= MathF.Sqrt(distSq);
        attackerFwd = Vector2.Normalize(attackerFwd);
        return Vector2.Dot(attackerFwd, toTarget) >= 0.45f;
    }
}
