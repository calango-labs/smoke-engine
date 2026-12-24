using System.Numerics;

namespace Smoke.Animation;

/// <summary>Joint indices of one wrist and its four finger bases. Resolve once on the destination rig.</summary>
public readonly record struct HandLandmarks(int Wrist, int Index, int Middle, int Ring, int Little)
{
    /// <summary>Rigid palm frame in wrist coordinates, measured without assuming a bone roll or side.</summary>
    public Matrix4x4 Measure(ReadOnlySpan<Matrix4x4> model)
    {
        if (!Matrix4x4.Invert(model[Wrist], out var inverse))
            throw new ArgumentException("Singular wrist.", nameof(model));
        var index = Vector3.Transform(model[Index].Translation, inverse);
        var little = Vector3.Transform(model[Little].Translation, inverse);
        var middle = Vector3.Transform(model[Middle].Translation, inverse);
        var ring = Vector3.Transform(model[Ring].Translation, inverse);
        var across = Vector3.Normalize(index - little);
        var normal = Vector3.Normalize(Vector3.Cross(across, middle));
        var forward = Vector3.Cross(normal, across);
        var center = (middle + ring) * 0.5f;
        if (!float.IsFinite(forward.LengthSquared()) || !float.IsFinite(center.LengthSquared()))
            throw new ArgumentException("Invalid or collinear palm landmarks.", nameof(model));
        return Matrix4x4.CreateWorld(center, -normal, forward);
    }

    /// <summary>Sample a reference pose during rig preparation.</summary>
    public Matrix4x4 Measure(Skeleton skeleton, AnimationClip pose)
    {
        if (pose.JointCount != skeleton.JointCount)
            throw new ArgumentException("Pose and skeleton differ.", nameof(pose));
        var local = skeleton.RestPose.ToArray();
        pose.Sample(0f, local);
        var model = new Matrix4x4[skeleton.JointCount];
        SkeletonPose.ComputeModelTransforms(skeleton, local, model);
        return Measure(model);
    }
}

/// <summary>Blend authored finger rotations with independent masks and weights. Scratch belongs to the caller.</summary>
public static class HandPose
{
    public static void Apply(Span<JointTransform> pose, Span<JointTransform> scratch,
        AnimationClip? primary, BoneMask? primaryMask, float primaryWeight,
        AnimationClip? support, BoneMask? supportMask, float supportWeight)
    {
        if (scratch.Length != pose.Length || pose.Overlaps(scratch))
            throw new ArgumentException("Provide a separate pose buffer of equal length.", nameof(scratch));
        var main = primary is not null && primaryMask is not null && primaryWeight > 0f;
        var other = support is not null && supportMask is not null && supportWeight > 0f;
        if (main)
        {
            pose.CopyTo(scratch);
            primary!.Sample(0f, scratch);
            PoseBlend.BlendMasked(pose, scratch, primaryMask!, Math.Clamp(primaryWeight, 0f, 1f), pose);
        }
        if (other)
        {
            if (!main || !ReferenceEquals(primary, support))
            {
                pose.CopyTo(scratch);
                support!.Sample(0f, scratch);
            }
            PoseBlend.BlendMasked(pose, scratch, supportMask!, Math.Clamp(supportWeight, 0f, 1f), pose);
        }
    }
}
