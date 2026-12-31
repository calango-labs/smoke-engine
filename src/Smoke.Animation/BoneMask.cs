using Smoke.Extensions;

namespace Smoke.Animation;

/// <summary>Per-joint blend weights in [0, 1] for layered animation (e.g., upper-body aiming/melee over locomotion).</summary>
public sealed class BoneMask
{
    private readonly float[] _weights;

    public BoneMask(ReadOnlySpan<float> weights)
    {
        if (weights.IsEmpty || weights.Length > Skeleton.MaximumJoints)
            throw new ArgumentOutOfRangeException(nameof(weights), $"A bone mask requires between 1 and {Skeleton.MaximumJoints} joints.");
        for (var i = 0; i < weights.Length; i++)
        {
            if (!float.IsFinite(weights[i]) || weights[i] is < 0f or > 1f)
                throw new ArgumentOutOfRangeException(nameof(weights), $"Joint weight {i} must lie in [0, 1].");
        }
        _weights = weights.ToArray();
    }

    public int JointCount => _weights.Length;

    /// <summary>The <see cref="Skeleton.Layout"/> that the mask was made for, or null when it was made from plain weights.</summary>
    public ulong? SkeletonLayout { get; init; }

    public ReadOnlySpan<float> Weights => _weights;

    /// <summary>Builds a mask assigning <paramref name="subtreeWeight"/> to <paramref name="rootJoint"/> and all its descendants.</summary>
    public static BoneMask FromSubtree(Skeleton skeleton, int rootJoint, float subtreeWeight = 1f, float outsideWeight = 0f)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if ((uint)rootJoint >= (uint)skeleton.JointCount)
            throw new ArgumentOutOfRangeException(nameof(rootJoint));
        ArgumentOutOfRangeException.ThrowIfNotNormalized(subtreeWeight);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(outsideWeight);

        var weights = new float[skeleton.JointCount];
        Array.Fill(weights, outsideWeight);
        var inSubtree = new bool[skeleton.JointCount];
        inSubtree[rootJoint] = true;
        weights[rootJoint] = subtreeWeight;

        foreach (var joint in skeleton.EvaluationOrder)
        {
            var parent = skeleton.Parents[joint];
            if (parent >= 0 && inSubtree[parent])
            {
                inSubtree[joint] = true;
                weights[joint] = subtreeWeight;
            }
        }
        return new BoneMask(weights) { SkeletonLayout = skeleton.Layout };
    }

    /// <summary>
    /// Builds a mask assigning <paramref name="fingerWeight"/> to all descendant joints strictly below
    /// <paramref name="handJoint"/> (i.e., finger phalanges, excluding the wrist joint itself).
    /// </summary>
    public static BoneMask FromHandFingers(Skeleton skeleton, int handJoint, float fingerWeight = 1f)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if ((uint)handJoint >= (uint)skeleton.JointCount)
            throw new ArgumentOutOfRangeException(nameof(handJoint));
        ArgumentOutOfRangeException.ThrowIfNotNormalized(fingerWeight);

        var weights = new float[skeleton.JointCount];
        var inSubtree = new bool[skeleton.JointCount];
        inSubtree[handJoint] = true;

        foreach (var joint in skeleton.EvaluationOrder)
        {
            var parent = skeleton.Parents[joint];
            if (parent >= 0 && inSubtree[parent])
            {
                inSubtree[joint] = true;
                weights[joint] = fingerWeight;
            }
        }
        return new BoneMask(weights) { SkeletonLayout = skeleton.Layout };
    }

    /// <summary>Combines two masks of the same skeleton by taking the per-joint maximum weight.</summary>
    public static BoneMask Union(BoneMask a, BoneMask b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (a.JointCount != b.JointCount)
            throw new ArgumentException("Both masks must have the same joint count.");
        if (a.SkeletonLayout is { } layout && b.SkeletonLayout is { } other && layout != other)
            throw new ArgumentException("Both masks must belong to the same skeleton.");

        var weights = new float[a.JointCount];
        for (var i = 0; i < weights.Length; i++)
            weights[i] = MathF.Max(a._weights[i], b._weights[i]);
        return new BoneMask(weights) { SkeletonLayout = a.SkeletonLayout ?? b.SkeletonLayout };
    }
}
