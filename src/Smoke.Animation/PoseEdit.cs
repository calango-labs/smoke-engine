using System.Numerics;

namespace Smoke.Animation;

/// <summary>
/// Edits of a local pose expressed in model space, so a turn about the model's vertical axis stays about that axis
/// whatever frame the joint's own axes use (imported rigs often orient bones along their length, not along the body).
/// </summary>
public static class PoseEdit
{
    /// <summary>The rotation of a model-space joint matrix, without its scale.</summary>
    public static Quaternion ModelRotation(in Matrix4x4 model) => TwoBoneIK.ExtractRotation(model);

    /// <summary>
    /// Turns <paramref name="joint"/> about its own pivot by <paramref name="modelDelta"/>, a rotation about model-space
    /// axes (the joint's children follow). <paramref name="model"/> must be current for the joint's parent; the joint's
    /// own matrix and its descendants are stale afterwards.
    /// </summary>
    public static void RotateInModelSpace(Skeleton skeleton, Span<JointTransform> localPose, ReadOnlySpan<Matrix4x4> model,
        int joint, Quaternion modelDelta)
    {
        var parentRotation = ParentRotation(skeleton, model, joint);
        var local = localPose[joint];
        localPose[joint] = local with
        {
            Rotation = Quaternion.Normalize(Quaternion.Inverse(parentRotation) * modelDelta * parentRotation * local.Rotation)
        };
    }

    /// <summary>
    /// Sets the model-space rotation of <paramref name="joint"/> to <paramref name="modelRotation"/> by choosing its
    /// local rotation. <paramref name="model"/> must be current for the joint's parent.
    /// </summary>
    public static void SetModelRotation(Skeleton skeleton, Span<JointTransform> localPose, ReadOnlySpan<Matrix4x4> model,
        int joint, Quaternion modelRotation)
    {
        var parentRotation = ParentRotation(skeleton, model, joint);
        localPose[joint] = localPose[joint] with
        {
            Rotation = Quaternion.Normalize(Quaternion.Inverse(parentRotation) * Quaternion.Normalize(modelRotation))
        };
    }

    private static Quaternion ParentRotation(Skeleton skeleton, ReadOnlySpan<Matrix4x4> model, int joint)
    {
        var parent = skeleton.Parents[joint];
        return TwoBoneIK.ExtractRotation(parent >= 0 ? model[parent] : skeleton.GetRootParentTransform(joint));
    }
}
