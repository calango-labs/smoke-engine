using System.Numerics;

namespace Smoke.Animation;

/// <summary>Shared pre-IK locomotion sampling. Each span has one element per joint and must be disjoint.</summary>
public static class HumanoidLocomotionSampler
{
    public static void Evaluate(Skeleton skeleton, in HumanoidLocomotionSample sample, int hips,
        AnimationClip? turnBridge, float bridgeDegrees, Span<JointTransform> pose,
        Span<JointTransform> previousPose, Span<JointTransform> scratch)
    {
        skeleton.RestPose.CopyTo(pose);
        if (sample.Clip is not { Duration: > 1e-4f } active)
            return;
        active.Sample(sample.ClipTime, pose);
        if (sample.PreviousClip is { Duration: > 1e-4f } previous && sample.CrossfadeWeight < 1f)
        {
            skeleton.RestPose.CopyTo(previousPose);
            previous.Sample(sample.PreviousClipTime, previousPose);
            var weight = sample.CrossfadeWeight;
            var dot = MathF.Abs(Quaternion.Dot(previousPose[hips].Rotation, pose[hips].Rotation));
            if (turnBridge is { Duration: > 1e-4f } &&
                float.RadiansToDegrees(2f * MathF.Acos(Math.Clamp(dot, 0f, 1f))) > bridgeDegrees)
            {
                skeleton.RestPose.CopyTo(scratch);
                turnBridge.Sample(sample.GaitPhase * turnBridge.Duration, scratch);
                if (weight < 0.5f)
                    PoseBlend.Lerp(previousPose, scratch, weight * 2f, pose);
                else
                    PoseBlend.Lerp(scratch, pose, (weight - 0.5f) * 2f, pose);
            }
            else
            {
                PoseBlend.Lerp(previousPose, pose, weight, pose);
            }
        }
        if (sample.DescentWeight > 1e-3f && sample.DescentGroundClip is { Duration: > 1e-4f } ground)
        {
            skeleton.RestPose.CopyTo(scratch);
            ground.Sample(sample.DescentGroundTime % ground.Duration, scratch);
            PoseBlend.Lerp(pose, scratch, sample.DescentWeight, pose);
        }
    }
}
