using System.Numerics;

namespace Smoke.Animation;

/// <summary>Extracted root translation and yaw delta over one animation step.</summary>
public readonly record struct RootMotionDelta(Vector3 TranslationDelta, float YawDeltaRadians);

/// <summary>
/// Allocation-free root motion extractor for locomotion, vaulting, and melee lunge clips.
/// Computes root joint translation and yaw deltas between two clip timestamps, handling loop wrap-around cleanly.
/// </summary>
public static class RootMotionExtractor
{
    public static RootMotionDelta SampleDelta(
        Skeleton skeleton,
        AnimationClip clip,
        int rootJointIndex,
        float previousTime,
        float currentTime,
        bool loop,
        Span<JointTransform> scratchPrev,
        Span<JointTransform> scratchCurr)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        ArgumentNullException.ThrowIfNull(clip);
        if ((uint)rootJointIndex >= (uint)skeleton.JointCount)
            throw new ArgumentOutOfRangeException(nameof(rootJointIndex));

        var duration = clip.Duration;
        if (duration <= 1e-6f)
            return default;

        var restRoot = skeleton.RestPose[rootJointIndex];
        if (!loop || currentTime >= previousTime)
        {
            var prev = clip.SampleSingleJoint(rootJointIndex, previousTime, in restRoot);
            var curr = clip.SampleSingleJoint(rootJointIndex, currentTime, in restRoot);
            return ComputeDelta(in prev, in curr);
        }

        // Wrapped across loop boundary: (previousTime -> duration) + (0 -> currentTime).
        var tailPrev = clip.SampleSingleJoint(rootJointIndex, previousTime, in restRoot);
        var tailCurr = clip.SampleSingleJoint(rootJointIndex, duration, in restRoot);
        var tail = ComputeDelta(in tailPrev, in tailCurr);

        var headPrev = clip.SampleSingleJoint(rootJointIndex, 0f, in restRoot);
        var headCurr = clip.SampleSingleJoint(rootJointIndex, currentTime, in restRoot);
        var head = ComputeDelta(in headPrev, in headCurr);

        return new RootMotionDelta(
            tail.TranslationDelta + head.TranslationDelta,
            WrapAngle(tail.YawDeltaRadians + head.YawDeltaRadians));
    }

    /// <summary>Zeroes the horizontal XZ translation on the root joint after root motion has been applied to character physics.</summary>
    public static void StripHorizontalRootTranslation(Span<JointTransform> localPose, int rootJointIndex)
    {
        if ((uint)rootJointIndex >= (uint)localPose.Length)
            return;
        var root = localPose[rootJointIndex];
        localPose[rootJointIndex] = root with { Translation = new Vector3(0f, root.Translation.Y, 0f) };
    }

    private static RootMotionDelta ComputeDelta(in JointTransform prev, in JointTransform curr)
    {
        var transDelta = curr.Translation - prev.Translation;
        var yawPrev = ExtractYaw(prev.Rotation);
        var yawCurr = ExtractYaw(curr.Rotation);
        return new RootMotionDelta(transDelta, WrapAngle(yawCurr - yawPrev));
    }

    private static float ExtractYaw(Quaternion q)
    {
        var forward = Vector3.Transform(Vector3.UnitZ, q);
        return MathF.Atan2(forward.X, forward.Z);
    }

    private static float WrapAngle(float radians)
    {
        while (radians > MathF.PI) radians -= MathF.Tau;
        while (radians < -MathF.PI) radians += MathF.Tau;
        return radians;
    }
}
