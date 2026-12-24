using System.Numerics;

namespace Smoke.Animation;

/// <summary>Prepared blend toward authored rest rotations for selected finger chains.</summary>
public sealed class FingerRelaxation
{
    private readonly (int Joint, Quaternion RestRotation, float Weight)[] _joints;

    public FingerRelaxation(Skeleton skeleton, HandLandmarks hand, float index, float middle, float ring, float little)
    {
        var joints = new List<(int, Quaternion, float)>();
        Add(hand.Index, index);
        Add(hand.Middle, middle);
        Add(hand.Ring, ring);
        Add(hand.Little, little);
        _joints = joints.ToArray();

        void Add(int root, float weight)
        {
            if (!(weight >= 0 && weight <= 1)) throw new ArgumentOutOfRangeException(nameof(weight));
            if (weight == 0) return;
            var mask = BoneMask.FromSubtree(skeleton, root);
            for (var i = 0; i < mask.JointCount; i++)
                if (mask.Weights[i] > 0) joints.Add((i, skeleton.RestPose[i].Rotation, weight));
        }
    }

    public void Apply(Span<JointTransform> pose, float contactWeight)
    {
        if (contactWeight <= 0) return;
        foreach (var (joint, rest, weight) in _joints)
        {
            ref var current = ref pose[joint];
            current = current with { Rotation = Quaternion.Slerp(current.Rotation, rest, weight * MathF.Min(contactWeight, 1f)) };
        }
    }
}
