using Smoke.Extensions;

namespace Smoke.Animation;

/// <summary>Runtime query filters and continuity context for <see cref="MotionMatchingSearcher"/>.</summary>
public readonly record struct MotionMatchingQuery(
    MotionPostureTag Posture,
    bool RequireContactMatch,
    bool LeftFootPlanted,
    bool RightFootPlanted,
    int ContinuingCandidateIndex,
    float DwellSeconds,
    bool AbruptIntent,
    float MaxAcceptableCost = 6.0f);

/// <summary>One ranked candidate returned in optional diagnostic <c>topK</c> span.</summary>
public readonly record struct MotionMatchingCandidateCost(
    int CandidateIndex,
    int ClipIndex,
    float TimeSeconds,
    float Cost);

/// <summary>Exact search outcome, including continuing cost and veto diagnostics.</summary>
public readonly record struct MotionMatchingSearchResult(
    bool Found,
    int CandidateIndex,
    int ClipIndex,
    float TimeSeconds,
    float BestCost,
    float ContinuingCost,
    bool Switched,
    int VetoedCount,
    int TopCount);

/// <summary>
/// Allocation-free deterministic exact nearest-neighbor oracle for <see cref="MotionMatchingDatabase"/>.
/// </summary>
public sealed class MotionMatchingSearcher
{
    public float MinGainToSwitch { get; init; } = 0.08f;
    public float MinDwellSeconds { get; init; } = 0.15f;
    public MotionMatchingWeights Weights { get; init; } = MotionMatchingWeights.Default;

    public MotionMatchingSearchResult Search(
        MotionMatchingDatabase database,
        ReadOnlySpan<float> queryFeatures32,
        in MotionMatchingQuery query,
        Span<MotionMatchingCandidateCost> topK = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        if (queryFeatures32.Length != MotionMatchingDatabase.FeatureDimensions)
            throw new ArgumentException($"Expected {MotionMatchingDatabase.FeatureDimensions} query floats.", nameof(queryFeatures32));
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(query.MaxAcceptableCost);

        var candidates = database.Candidates;
        var invStd = database.InvStdDevs;
        var weights = Weights;
        var topCap = topK.Length;
        var topCount = 0;

        var bestIndex = -1;
        var bestCost = float.PositiveInfinity;
        var continuingCost = float.PositiveInfinity;
        var continuingValid = false;
        var vetoed = 0;

        for (var i = 0; i < candidates.Length; i++)
        {
            ref readonly var candidate = ref candidates[i];
            if (!candidate.IsValid || candidate.Posture != query.Posture ||
                (query.RequireContactMatch &&
                 (candidate.LeftFootPlanted != query.LeftFootPlanted ||
                  candidate.RightFootPlanted != query.RightFootPlanted)))
            {
                vetoed++;
                continue;
            }

            var features = database.GetFeatures(i);
            var cost = ComputeCost(queryFeatures32, features, invStd, in weights, in candidate, in query, i);

            if (i == query.ContinuingCandidateIndex)
            {
                continuingCost = cost;
                continuingValid = cost <= query.MaxAcceptableCost;
            }

            if (cost < bestCost ||
                (cost == bestCost && bestIndex >= 0 && IsBetterTie(in candidate, i, in candidates[bestIndex], bestIndex)))
            {
                bestCost = cost;
                bestIndex = i;
            }

            if (topCap > 0)
                InsertTopK(topK, ref topCount, topCap, new MotionMatchingCandidateCost(i, candidate.ClipIndex, candidate.TimeSeconds, cost), candidates);
        }

        if (bestIndex < 0 || bestCost > query.MaxAcceptableCost)
        {
            return new MotionMatchingSearchResult(false, -1, -1, 0f, bestCost, continuingCost, false, vetoed, topCount);
        }

        var chosenIndex = bestIndex;
        var switched = query.ContinuingCandidateIndex < 0 || chosenIndex != query.ContinuingCandidateIndex;
        if (continuingValid && query.ContinuingCandidateIndex >= 0 && chosenIndex != query.ContinuingCandidateIndex)
        {
            var canSwitch = query.AbruptIntent
                ? bestCost < continuingCost
                : query.DwellSeconds >= MinDwellSeconds && bestCost + MinGainToSwitch < continuingCost;
            if (!canSwitch)
            {
                chosenIndex = query.ContinuingCandidateIndex;
                switched = false;
            }
        }

        ref readonly var chosen = ref candidates[chosenIndex];
        var chosenCost = chosenIndex == bestIndex ? bestCost : continuingCost;
        return new MotionMatchingSearchResult(true, chosenIndex, chosen.ClipIndex, chosen.TimeSeconds,
            chosenCost, continuingCost, switched, vetoed, topCount);
    }

    private static float ComputeCost(
        ReadOnlySpan<float> q,
        ReadOnlySpan<float> x,
        ReadOnlySpan<float> invStd,
        in MotionMatchingWeights w,
        in MotionMatchingCandidate candidate,
        in MotionMatchingQuery query,
        int candidateIndex)
    {
        var traj = GroupMeanSquare(q, x, invStd, 0, 12);
        var feet = GroupMeanSquare(q, x, invStd, 12, 12);
        var pelvis = GroupMeanSquare(q, x, invStd, 24, 4);
        var context = GroupMeanSquare(q, x, invStd, 28, 4);

        var switchPenalty = candidateIndex != query.ContinuingCandidateIndex ? w.SwitchPenalty : 0f;
        var contactMismatch = candidate.LeftFootPlanted != query.LeftFootPlanted ||
                              candidate.RightFootPlanted != query.RightFootPlanted;
        var contactPenalty = contactMismatch ? w.ContactPenalty : 0f;

        return w.Trajectory * traj + w.Feet * feet + w.Pelvis * pelvis + w.Context * context + switchPenalty + contactPenalty;
    }

    private static float GroupMeanSquare(
        ReadOnlySpan<float> q,
        ReadOnlySpan<float> x,
        ReadOnlySpan<float> invStd,
        int start,
        int count)
    {
        var sum = 0f;
        for (var i = 0; i < count; i++)
        {
            var idx = start + i;
            var d = (q[idx] - x[idx]) * invStd[idx];
            sum += d * d;
        }
        return sum / count;
    }

    private static bool IsBetterTie(in MotionMatchingCandidate a, int aIdx, in MotionMatchingCandidate b, int bIdx) =>
        a.ClipIndex < b.ClipIndex || (a.ClipIndex == b.ClipIndex && aIdx < bIdx);

    private static void InsertTopK(
        Span<MotionMatchingCandidateCost> topK,
        ref int topCount,
        int cap,
        in MotionMatchingCandidateCost item,
        ReadOnlySpan<MotionMatchingCandidate> candidates)
    {
        var insertAt = topCount;
        while (insertAt > 0)
        {
            var prev = topK[insertAt - 1];
            if (item.Cost < prev.Cost ||
                (item.Cost == prev.Cost && IsBetterTie(in candidates[item.CandidateIndex], item.CandidateIndex,
                    in candidates[prev.CandidateIndex], prev.CandidateIndex)))
            {
                if (insertAt < cap)
                    topK[insertAt] = prev;
                insertAt--;
            }
            else
            {
                break;
            }
        }

        if (insertAt < cap)
        {
            topK[insertAt] = item;
            if (topCount < cap)
                topCount++;
        }
    }
}
