using System.Numerics;

namespace Smoke.Animation;

/// <summary>
/// Stateless, allocation-free pose comparison and best-candidate selection for recovery pose matching.
/// Operates on root-relative local poses with optional <see cref="BoneMask"/> weighting and deterministic tie-breaking.
/// </summary>
public static class PoseMatcher
{
    /// <summary>
    /// Computes a non-negative weighted distance between <paramref name="poseA"/> and <paramref name="poseB"/>.
    /// Rotation distance uses shortest-arc angular difference (invariant to <c>q</c> vs <c>-q</c>).
    /// </summary>
    public static float ComputePoseDistance(
        Skeleton skeleton,
        ReadOnlySpan<JointTransform> poseA,
        ReadOnlySpan<JointTransform> poseB,
        BoneMask? mask = null,
        float rotationWeight = 1f,
        float translationWeight = 1f,
        bool ignoreRootTransform = true)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        var jointCount = skeleton.JointCount;
        if (poseA.Length != jointCount || poseB.Length != jointCount)
            throw new ArgumentException($"Both poses must contain {jointCount} joints.");
        if (mask is not null && mask.JointCount != jointCount)
            throw new ArgumentException($"BoneMask has {mask.JointCount} joints, expected {jointCount}.", nameof(mask));
        if (!float.IsFinite(rotationWeight) || rotationWeight < 0f)
            throw new ArgumentOutOfRangeException(nameof(rotationWeight));
        if (!float.IsFinite(translationWeight) || translationWeight < 0f)
            throw new ArgumentOutOfRangeException(nameof(translationWeight));

        var parents = skeleton.Parents;
        var weights = mask is not null ? mask.Weights : ReadOnlySpan<float>.Empty;
        var totalCost = 0f;
        var totalWeight = 0f;

        for (var j = 0; j < jointCount; j++)
        {
            if (ignoreRootTransform && parents[j] < 0)
                continue;

            var w = weights.IsEmpty ? 1f : weights[j];
            if (w <= 0f)
                continue;

            var qA = Quaternion.Normalize(poseA[j].Rotation);
            var qB = Quaternion.Normalize(poseB[j].Rotation);
            var dot = Math.Clamp(MathF.Abs(Quaternion.Dot(qA, qB)), 0f, 1f);
            var angleRad = 2f * MathF.Acos(dot);

            var posDist = Vector3.Distance(poseA[j].Translation, poseB[j].Translation);
            totalCost += w * (rotationWeight * angleRad + translationWeight * posDist);
            totalWeight += w;
        }

        return totalWeight > 0f ? totalCost / totalWeight : 0f;
    }

    /// <summary>
    /// Evaluates <paramref name="candidateCount"/> packed poses (each of length <see cref="Skeleton.JointCount"/>)
    /// against <paramref name="queryPose"/> and selects the closest candidate with deterministic lowest-index tie-breaking.
    /// Zero heap allocations.
    /// </summary>
    public static bool TryFindBestCandidate(
        Skeleton skeleton,
        ReadOnlySpan<JointTransform> queryPose,
        ReadOnlySpan<JointTransform> packedCandidatePoses,
        int candidateCount,
        out int bestCandidateIndex,
        out float bestDistance,
        BoneMask? mask = null,
        float rotationWeight = 1f,
        float translationWeight = 1f,
        bool ignoreRootTransform = true)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        var jointCount = skeleton.JointCount;
        if (candidateCount <= 0)
        {
            bestCandidateIndex = -1;
            bestDistance = float.PositiveInfinity;
            return false;
        }
        if (packedCandidatePoses.Length < candidateCount * jointCount)
            throw new ArgumentException($"Expected at least {candidateCount * jointCount} joint transforms.", nameof(packedCandidatePoses));

        bestCandidateIndex = -1;
        bestDistance = float.PositiveInfinity;

        for (var i = 0; i < candidateCount; i++)
        {
            var candidate = packedCandidatePoses.Slice(i * jointCount, jointCount);
            var distance = ComputePoseDistance(
                skeleton, queryPose, candidate, mask, rotationWeight, translationWeight, ignoreRootTransform);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                bestCandidateIndex = i;
            }
        }

        return bestCandidateIndex >= 0;
    }
}
