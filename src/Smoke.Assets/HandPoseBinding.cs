using Smoke.Animation;
using System.Numerics;

namespace Smoke.Assets;

/// <summary>Resolves a named hand in a pose library and in its destination skeleton during loading.</summary>
public static class HandPoseBinding
{
    public static HandLandmarks Resolve(Skeleton skeleton, string wristName)
    {
        int Find(string suffix)
        {
            var name = wristName + suffix;
            var joint = skeleton.IndexOf(name);
            return joint >= 0 ? joint : throw new InvalidDataException($"Missing hand landmark {name}.");
        }
        var hand = new HandLandmarks(Find(""), Find("Index1"), Find("Middle1"), Find("Ring1"), Find("Pinky1"));
        foreach (var finger in new[] { hand.Index, hand.Middle, hand.Ring, hand.Little })
        {
            var joint = finger;
            while (joint >= 0 && joint != hand.Wrist) joint = skeleton.Parents[joint];
            if (joint < 0) throw new InvalidDataException($"Finger outside {wristName}.");
        }
        return hand;
    }

    public static Matrix4x4 Transfer(Skeleton source, AnimationClip sourcePose, HandLandmarks sourceHand,
        Skeleton target, AnimationClip targetPose, HandLandmarks targetHand, in Matrix4x4 attachment)
    {
        var from = sourceHand.Measure(source, sourcePose);
        var to = targetHand.Measure(target, targetPose);
        if (!Matrix4x4.Invert(to, out var inverse))
            throw new InvalidDataException("Singular target palm.");
        return inverse * from * attachment;
    }
}
