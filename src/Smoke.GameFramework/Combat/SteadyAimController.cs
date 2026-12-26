using Smoke.Extensions;
using Smoke.Characters;

namespace Smoke.Combat;

/// <summary>Aim sway, recoil, and reticle bloom multipliers produced by <see cref="SteadyAimController"/>.</summary>
public readonly record struct SteadyAimState(
    bool IsSteady,
    float SwayMultiplier,
    float RecoilMultiplier,
    float BloomMultiplier);

/// <summary>Applies the supplied stabilization while the character can pay its stamina cost.</summary>
public struct SteadyAimController
{
    public bool IsActive { get; private set; }

    public SteadyAimState Step(bool requested, ref StaminaPool stamina, float drainPerSecond,
        float deltaSeconds, in SteadyAimState steady, in SteadyAimState relaxed)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(drainPerSecond);
        IsActive = requested && !stamina.Exhausted && stamina.Drain(drainPerSecond, deltaSeconds);
        return IsActive ? steady with { IsSteady = true } : relaxed with { IsSteady = false };
    }
}
