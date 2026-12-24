using Smoke.Extensions;
using Smoke.Characters;

namespace Smoke.Combat;

/// <summary>Aim sway, recoil, and reticle bloom multipliers produced by <see cref="SteadyAimController"/>.</summary>
public readonly record struct SteadyAimState(
    bool IsSteady,
    float SwayMultiplier,
    float RecoilMultiplier,
    float BloomMultiplier);

/// <summary>
/// Allocation-free breath-hold stabilization controller factoring stamina, arm trauma, and thermal exhaustion.
/// </summary>
public struct SteadyAimController
{
    public bool IsActive { get; private set; }

    public SteadyAimState Step(
        bool aiming,
        bool holdBreathRequested,
        ref StaminaPool stamina,
        float armTraumaSeverity,
        float thermalExhaustion,
        float deltaSeconds,
        bool isBraced = false,
        float braceFatigueAttenuation = 0f)
    {
        ArgumentOutOfRangeException.ThrowIfNotNormalized(armTraumaSeverity);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(thermalExhaustion);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(braceFatigueAttenuation);

        var fatiguePenalty = 1f + armTraumaSeverity * 0.55f + thermalExhaustion * 0.45f;
        var braceDrainScale = isBraced
            ? 1f - Math.Clamp(braceFatigueAttenuation, 0.35f, 1f) * 0.65f
            : 1f;
        if (aiming && holdBreathRequested && !stamina.Exhausted &&
            stamina.Drain(14f * (1f + thermalExhaustion * 0.8f) * braceDrainScale, deltaSeconds))
        {
            IsActive = true;
            var sway = Math.Clamp(0.28f * fatiguePenalty, 0.28f, 0.85f);
            var recoil = Math.Clamp(0.68f + armTraumaSeverity * 0.18f, 0.68f, 0.95f);
            var bloom = Math.Clamp(0.55f * fatiguePenalty, 0.55f, 0.95f);
            return new SteadyAimState(true, sway, recoil, bloom);
        }

        IsActive = false;
        return new SteadyAimState(false, fatiguePenalty, 1f + armTraumaSeverity * 0.25f, fatiguePenalty);
    }
}
