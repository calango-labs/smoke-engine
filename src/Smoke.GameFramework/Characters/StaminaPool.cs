using Smoke.Extensions;

namespace Smoke.Characters;

/// <summary>
/// Allocation-free stamina budget with recovery delay and exhaustion hysteresis
/// (remains exhausted until stamina recovers to at least 22% of <see cref="Max"/>).
/// </summary>
public struct StaminaPool
{
    public const float ExhaustionRecoveryThreshold = 0.22f;
    public const float DefaultRecoveryDelaySeconds = 0.65f;

    public float Current { get; private set; }
    public float Max { get; private set; }
    public bool Exhausted { get; private set; }
    public float RecoveryDelayRemaining { get; private set; }

    public readonly float Normalized => Max > 0f ? Math.Clamp(Current / Max, 0f, 1f) : 0f;

    /// <summary>Creates a full stamina pool with the given positive capacity.</summary>
    public static StaminaPool Create(float max = 100f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(max);
        return new StaminaPool
        {
            Current = max,
            Max = max,
            Exhausted = false,
            RecoveryDelayRemaining = 0f
        };
    }

    /// <summary>
    /// Attempts to spend an instantaneous stamina cost (e.g., vault, dodge, or heavy swing).
    /// Returns false when exhausted or below <paramref name="amount"/>.
    /// </summary>
    public bool TryConsume(float amount, float recoveryDelaySeconds = DefaultRecoveryDelaySeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(amount);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(recoveryDelaySeconds);

        if (Exhausted || Current < amount)
            return false;

        Current -= amount;
        RecoveryDelayRemaining = MathF.Max(RecoveryDelayRemaining, recoveryDelaySeconds);
        if (Current <= 0f)
        {
            Current = 0f;
            Exhausted = true;
        }

        return true;
    }

    /// <summary>
    /// Continuously drains stamina at <paramref name="ratePerSecond"/> over <paramref name="deltaSeconds"/>.
    /// Returns false once exhausted.
    /// </summary>
    public bool Drain(float ratePerSecond, float deltaSeconds, float recoveryDelaySeconds = DefaultRecoveryDelaySeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(ratePerSecond);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(recoveryDelaySeconds);

        if (Exhausted)
            return false;

        if (deltaSeconds <= 0f || ratePerSecond <= 0f)
            return true;

        Current = MathF.Max(0f, Current - ratePerSecond * deltaSeconds);
        RecoveryDelayRemaining = MathF.Max(RecoveryDelayRemaining, recoveryDelaySeconds);
        if (Current <= 0f)
            Exhausted = true;

        return !Exhausted;
    }

    /// <summary>Ticks down the recovery delay and restores stamina up to <see cref="Max"/>.</summary>
    public void Recover(float ratePerSecond, float deltaSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(ratePerSecond);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);

        if (deltaSeconds <= 0f)
            return;

        if (RecoveryDelayRemaining > 0f)
        {
            if (deltaSeconds <= RecoveryDelayRemaining)
            {
                RecoveryDelayRemaining -= deltaSeconds;
                return;
            }

            deltaSeconds -= RecoveryDelayRemaining;
            RecoveryDelayRemaining = 0f;
        }

        if (ratePerSecond > 0f && Max > 0f)
            Current = MathF.Min(Max, Current + ratePerSecond * deltaSeconds);

        if (Exhausted && Max > 0f && Current >= Max * ExhaustionRecoveryThreshold)
            Exhausted = false;
    }
}
