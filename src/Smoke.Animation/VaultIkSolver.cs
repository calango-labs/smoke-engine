using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Animation;

/// <summary>Joint indices and elbow pole hint for one arm chain solved by <see cref="VaultIkSolver"/>.</summary>
public readonly record struct VaultArmChain(
    int UpperArmJoint,
    int ForearmJoint,
    int HandJoint,
    Vector3 ElbowPoleLocalOffset);

/// <summary>Model-space hand placement and foot clearance targets during obstacle vaulting or mantling.</summary>
public readonly record struct VaultIkTargets(
    bool HasLeftHand,
    Vector3 LeftHandModelSpace,
    float LeftHandWeight,
    bool HasRightHand,
    Vector3 RightHandModelSpace,
    float RightHandWeight,
    bool HasLeftFoot,
    float LeftFootMinYModelSpace,
    float LeftFootWeight,
    bool HasRightFoot,
    float RightFootMinYModelSpace,
    float RightFootWeight);

/// <summary>
/// Allocation-free Two-Bone IK refinement pass for vaulting and ledge mantling that plants hands onto
/// the obstacle lip and lifts feet above obstacle/terrain clipping thresholds.
/// </summary>
public static class VaultIkSolver
{
    public static void Solve(
        Skeleton skeleton,
        Span<JointTransform> localPose,
        Span<Matrix4x4> modelTransforms,
        in VaultArmChain leftArm,
        in VaultArmChain rightArm,
        in FootIkChain leftLeg,
        in FootIkChain rightLeg,
        in VaultIkTargets targets)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (localPose.Length != skeleton.JointCount)
            throw new ArgumentException($"Expected {skeleton.JointCount} joints, got {localPose.Length}.", nameof(localPose));
        if (modelTransforms.Length != skeleton.JointCount)
            throw new ArgumentException($"Expected {skeleton.JointCount} joints, got {modelTransforms.Length}.", nameof(modelTransforms));

        SkeletonPose.ComputeModelTransforms(skeleton, localPose, modelTransforms);

        SolveArm(skeleton, localPose, modelTransforms, in leftArm, targets.HasLeftHand, targets.LeftHandModelSpace, targets.LeftHandWeight);
        SolveArm(skeleton, localPose, modelTransforms, in rightArm, targets.HasRightHand, targets.RightHandModelSpace, targets.RightHandWeight);

        SolveFootClearance(skeleton, localPose, modelTransforms, in leftLeg, targets.HasLeftFoot, targets.LeftFootMinYModelSpace, targets.LeftFootWeight);
        SolveFootClearance(skeleton, localPose, modelTransforms, in rightLeg, targets.HasRightFoot, targets.RightFootMinYModelSpace, targets.RightFootWeight);
    }

    private static void SolveArm(
        Skeleton skeleton,
        Span<JointTransform> localPose,
        Span<Matrix4x4> modelTransforms,
        in VaultArmChain arm,
        bool hasTarget,
        Vector3 targetModelSpace,
        float weight)
    {
        if (!hasTarget || weight <= 1e-4f)
            return;
        if (arm.UpperArmJoint < 0 || arm.ForearmJoint < 0 || arm.HandJoint < 0)
            return;

        ArgumentOutOfRangeException.ThrowIfNotFinite(targetModelSpace);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(weight);

        var pole = modelTransforms[arm.ForearmJoint].Translation + arm.ElbowPoleLocalOffset;
        TwoBoneIK.Solve(
            skeleton,
            localPose,
            modelTransforms,
            arm.UpperArmJoint,
            arm.ForearmJoint,
            arm.HandJoint,
            targetModelSpace,
            pole,
            weight);
    }

    private static void SolveFootClearance(
        Skeleton skeleton,
        Span<JointTransform> localPose,
        Span<Matrix4x4> modelTransforms,
        in FootIkChain leg,
        bool hasClearance,
        float minYModelSpace,
        float weight)
    {
        if (!hasClearance || weight <= 1e-4f)
            return;
        if (leg.ThighJoint < 0 || leg.ShinJoint < 0 || leg.FootJoint < 0)
            return;

        ArgumentOutOfRangeException.ThrowIfNotFinite(minYModelSpace);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(weight);

        var currentFoot = modelTransforms[leg.FootJoint].Translation;
        if (currentFoot.Y >= minYModelSpace)
            return;

        var desiredFoot = new Vector3(currentFoot.X, minYModelSpace, currentFoot.Z);
        var pole = modelTransforms[leg.ShinJoint].Translation + leg.KneePoleLocalOffset;
        TwoBoneIK.Solve(
            skeleton,
            localPose,
            modelTransforms,
            leg.ThighJoint,
            leg.ShinJoint,
            leg.FootJoint,
            desiredFoot,
            pole,
            weight);
    }
}
