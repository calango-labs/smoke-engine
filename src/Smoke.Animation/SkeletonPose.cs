using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Smoke.Animation;

/// <summary>Allocation-free pose evaluation for a <see cref="Skeleton"/>.</summary>
/// <remarks>
/// Matrices use <c>System.Numerics</c> row-vector order: a child's model transform is <c>local * parentModel</c>, and a
/// palette entry is <c>inverseBind * model</c>, so a bind-space vertex <c>v</c> skins to <c>v * palette[joint]</c>.
/// </remarks>
public static class SkeletonPose
{
    /// <summary>Copies the skeleton's rest pose into <paramref name="pose"/>.</summary>
    public static void CopyRestPose(Skeleton skeleton, Span<JointTransform> pose)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        CheckLength(skeleton, pose.Length, nameof(pose));
        skeleton.RestPose.CopyTo(pose);
    }

    /// <summary>Composes local joint transforms into model-space joint matrices.</summary>
    public static void ComputeModelTransforms(Skeleton skeleton, ReadOnlySpan<JointTransform> localPose, Span<Matrix4x4> model)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        CheckLength(skeleton, localPose.Length, nameof(localPose));
        CheckLength(skeleton, model.Length, nameof(model));
        var parents = skeleton.Parents;
        var order = skeleton.EvaluationOrder;
        ref var localRef = ref MemoryMarshal.GetReference(localPose);
        ref var modelRef = ref MemoryMarshal.GetReference(model);
        ref var parentsRef = ref MemoryMarshal.GetReference(parents);
        ref var orderRef = ref MemoryMarshal.GetReference(order);
        var count = order.Length;
        for (var i = 0; i < count; i++)
        {
            var joint = Unsafe.Add(ref orderRef, i);
            var local = Unsafe.Add(ref localRef, joint).ToMatrix();
            var parent = Unsafe.Add(ref parentsRef, joint);
            Unsafe.Add(ref modelRef, joint) = parent < 0
                ? local * skeleton.GetRootParentTransform(joint)
                : local * Unsafe.Add(ref modelRef, parent);
        }
    }

    /// <summary>Computes skinning matrices: <c>palette[j] = inverseBind[j] * model[j]</c>.</summary>
    public static void ComputeJointPalette(Skeleton skeleton, ReadOnlySpan<Matrix4x4> model, Span<Matrix4x4> palette)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        CheckLength(skeleton, model.Length, nameof(model));
        CheckLength(skeleton, palette.Length, nameof(palette));
        var inverseBind = skeleton.InverseBindMatrices;
        ref var invRef = ref MemoryMarshal.GetReference(inverseBind);
        ref var modelRef = ref MemoryMarshal.GetReference(model);
        ref var paletteRef = ref MemoryMarshal.GetReference(palette);
        var count = palette.Length;
        for (var joint = 0; joint < count; joint++)
            Unsafe.Add(ref paletteRef, joint) = Unsafe.Add(ref invRef, joint) * Unsafe.Add(ref modelRef, joint);
    }

    /// <summary>Evaluates a local pose into model-space joint transforms and skinning matrices using caller-owned buffers.</summary>
    public static void EvaluatePalette(Skeleton skeleton, ReadOnlySpan<JointTransform> localPose,
        Span<Matrix4x4> model, Span<Matrix4x4> palette)
    {
        ComputeModelTransforms(skeleton, localPose, model);
        ComputeJointPalette(skeleton, model, palette);
    }

    /// <summary>
    /// Samples a looping clip and writes its joint palette. <paramref name="localScratch"/> and
    /// <paramref name="modelScratch"/> must hold one entry per joint; they are overwritten.
    /// </summary>
    public static void EvaluateLoopingPalette(Skeleton skeleton, AnimationClip clip, float time,
        Span<JointTransform> localScratch, Span<Matrix4x4> modelScratch, Span<Matrix4x4> palette)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        ArgumentNullException.ThrowIfNull(clip);
        if (clip.JointCount != skeleton.JointCount)
            throw new ArgumentException("The clip was built for a skeleton with a different joint count.", nameof(clip));
        CopyRestPose(skeleton, localScratch);
        clip.Sample(clip.WrapTime(time), localScratch);
        EvaluatePalette(skeleton, localScratch, modelScratch, palette);
    }

    /// <summary>Computes a tight model-space bounding box over evaluated joint translations with zero allocations.</summary>
    public static void ComputePoseBounds(ReadOnlySpan<Matrix4x4> modelTransforms, float paddingMeters,
        out Vector3 min, out Vector3 max)
    {
        if (modelTransforms.IsEmpty)
        {
            min = Vector3.Zero;
            max = Vector3.Zero;
            return;
        }

        var pad = MathF.Max(0f, paddingMeters);
        var lo = modelTransforms[0].Translation;
        var hi = lo;
        for (var i = 1; i < modelTransforms.Length; i++)
        {
            var p = modelTransforms[i].Translation;
            lo = Vector3.Min(lo, p);
            hi = Vector3.Max(hi, p);
        }

        var extent = new Vector3(pad);
        min = lo - extent;
        max = hi + extent;
    }

    private static void CheckLength(Skeleton skeleton, int length, string parameter)
    {
        if (length != skeleton.JointCount)
            throw new ArgumentException($"Expected {skeleton.JointCount} joints, got {length}.", parameter);
    }
}
