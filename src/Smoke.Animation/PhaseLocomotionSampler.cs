namespace Smoke.Animation;

/// <summary>Samples authored gaits using speed and stride phase supplied by the simulation.</summary>
public sealed class PhaseLocomotionSampler(float idleSpeed, float walkSpeed, float runSpeed, float emphasizedRunWeight)
{
    private readonly BlendSpace1D _speeds = new([idleSpeed, walkSpeed, runSpeed]);
    private readonly float _emphasizedRunWeight = emphasizedRunWeight;

    public void Sample(Skeleton skeleton, AnimationClip? idle, AnimationClip? walk, AnimationClip? run, float speed,
        float gaitPhase, float idleTime, bool emphasizeRun, Span<JointTransform> pose, Span<JointTransform> scratch)
    {
        idle ??= walk ?? run;
        if (idle is null)
            return;
        walk ??= idle;
        run ??= walk;

        Span<float> weights = stackalloc float[3];
        _speeds.Evaluate(speed, weights);
        var transitioningFromIdle = speed < _speeds.Positions[1];
        var from = transitioningFromIdle ? idle : walk;
        var to = transitioningFromIdle ? walk : run;
        var fromTime = transitioningFromIdle ? idleTime : gaitPhase * from.Duration;
        SampleLoop(from, fromTime, pose);
        var weight = transitioningFromIdle ? weights[1] : weights[2];
        if (!transitioningFromIdle && emphasizeRun)
            weight = MathF.Max(weight, _emphasizedRunWeight);
        if (ReferenceEquals(from, to) || weight <= 1e-3f || to.Duration <= 1e-4f)
            return;
        SkeletonPose.CopyRestPose(skeleton, scratch);
        SampleLoop(to, gaitPhase * to.Duration, scratch);
        PoseBlend.Lerp(pose, scratch, weight, pose);
    }

    private static void SampleLoop(AnimationClip clip, float time, Span<JointTransform> pose)
    {
        if (clip.Duration > 1e-4f)
            clip.Sample(time % clip.Duration, pose);
    }
}
