using Smoke.Extensions;

namespace Smoke.AI;

/// <summary>Standard response curves mapping normalized [0, 1] inputs to [0, 1] utility scores.</summary>
public enum UtilityCurve : byte
{
    Linear = 0,
    Quadratic = 1,
    InverseLinear = 2,
    Logistic = 3,
    Step = 4
}

/// <summary>Scored candidate action passed to <see cref="UtilitySelector"/>.</summary>
public readonly record struct UtilityOption(int ActionId, float Score, float Weight = 1f);

/// <summary>Zero-allocation curve evaluation and hysteresis-aware action selection for Utility AI.</summary>
public static class UtilitySelector
{
    /// <summary>Evaluates a response curve over <paramref name="normalizedInput"/> clamped to [0, 1].</summary>
    public static float EvaluateCurve(
        float normalizedInput,
        UtilityCurve curve,
        float steepness = 1f,
        float threshold = 0.5f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(normalizedInput);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(steepness);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(threshold);

        var x = Math.Clamp(normalizedInput, 0f, 1f);
        return curve switch
        {
            UtilityCurve.Linear => x,
            UtilityCurve.Quadratic => MathF.Pow(x, steepness <= 1f ? 2f : steepness),
            UtilityCurve.InverseLinear => 1f - x,
            UtilityCurve.Logistic => 1f / (1f + MathF.Exp(-steepness * 6f * (x - threshold))),
            UtilityCurve.Step => x >= threshold ? 1f : 0f,
            _ => x
        };
    }

    /// <summary>
    /// Selects the highest-utility action meeting <paramref name="minimumScore"/>, applying
    /// <paramref name="hysteresisBonus"/> to <paramref name="currentActionId"/> to prevent rapid oscillation.
    /// Returns <c>-1</c> if no option qualifies.
    /// </summary>
    public static int SelectBest(
        ReadOnlySpan<UtilityOption> options,
        int currentActionId = -1,
        float hysteresisBonus = 0.1f,
        float minimumScore = 0f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(hysteresisBonus);
        ArgumentOutOfRangeException.ThrowIfNotFinite(minimumScore);

        var bestActionId = -1;
        var bestScore = float.NegativeInfinity;

        for (var i = 0; i < options.Length; i++)
        {
            ref readonly var option = ref options[i];
            ArgumentOutOfRangeException.ThrowIfNotFinite(option.Score);
            ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(option.Weight);

            var weighted = option.Score * option.Weight;
            if (weighted < minimumScore)
                continue;

            var effective = option.ActionId == currentActionId ? weighted + hysteresisBonus : weighted;
            if (effective > bestScore)
            {
                bestScore = effective;
                bestActionId = option.ActionId;
            }
        }

        return bestActionId;
    }
}
