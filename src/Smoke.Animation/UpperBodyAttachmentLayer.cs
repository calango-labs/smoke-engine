using System.Numerics;

namespace Smoke.Animation;

/// <summary>
/// Reusable upper-body attachment layering and left-hand support-grip IK rig for humanoid skeletons.
/// </summary>
/// <remarks>
/// Uses the skeleton’s humanoid profile to build an upper-body mask and apply support-hand IK.
/// </remarks>
public sealed class UpperBodyAttachmentLayer
{
    public UpperBodyAttachmentLayer(
        Skeleton skeleton,
        BoneMask upperBodyMask,
        int spineJoint,
        int leftUpperArmJoint,
        int leftLowerArmJoint,
        int leftHandJoint,
        int rightHandJoint,
        int rightHandSocketJoint,
        int leftHandSocketJoint)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        ArgumentNullException.ThrowIfNull(upperBodyMask);
        if (upperBodyMask.JointCount != skeleton.JointCount)
            throw new ArgumentException("Upper-body mask joint count must match the skeleton.", nameof(upperBodyMask));

        Skeleton = skeleton;
        UpperBodyMask = upperBodyMask;
        SpineJoint = spineJoint;
        LeftUpperArmJoint = leftUpperArmJoint;
        LeftLowerArmJoint = leftLowerArmJoint;
        LeftHandJoint = leftHandJoint;
        RightHandJoint = rightHandJoint;
        RightHandSocketJoint = rightHandSocketJoint;
        LeftHandSocketJoint = leftHandSocketJoint;
    }

    public Skeleton Skeleton { get; }
    public BoneMask UpperBodyMask { get; }
    public int SpineJoint { get; }
    public int LeftUpperArmJoint { get; }
    public int LeftLowerArmJoint { get; }
    public int LeftHandJoint { get; }
    public int RightHandJoint { get; }
    public int RightHandSocketJoint { get; }
    public int LeftHandSocketJoint { get; }

    /// <summary>True when a valid 3-joint left-arm chain was resolved for Two-Bone IK.</summary>
    public bool HasSupportHandIK =>
        LeftUpperArmJoint >= 0 &&
        LeftLowerArmJoint >= 0 &&
        LeftHandJoint >= 0 &&
        Skeleton.Parents[LeftLowerArmJoint] == LeftUpperArmJoint &&
        Skeleton.Parents[LeftHandJoint] == LeftLowerArmJoint;

    /// <summary>Creates an <see cref="UpperBodyAttachmentLayer"/> by resolving the skeleton’s humanoid landmarks.</summary>
    public static UpperBodyAttachmentLayer CreateHumanoid(Skeleton skeleton)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        var spine = skeleton.Humanoid[HumanoidBone.Spine];
        if (spine < 0)
            throw new ArgumentException("Could not resolve a Spine joint on the skeleton.", nameof(skeleton));

        var mask = BoneMask.FromSubtree(skeleton, spine);
        var leftUpper = skeleton.Humanoid[HumanoidBone.LeftUpperArm];
        var leftLower = skeleton.Humanoid[HumanoidBone.LeftLowerArm];
        var leftHand = skeleton.Humanoid[HumanoidBone.LeftHand];
        var rightHand = skeleton.Humanoid[HumanoidBone.RightHand];
        var rightSocket = skeleton.IndexOf("Socket_Hand_R");
        var leftSocket = skeleton.IndexOf("Socket_Hand_L");

        return new UpperBodyAttachmentLayer(skeleton, mask, spine, leftUpper, leftLower, leftHand, rightHand,
            rightSocket >= 0 ? rightSocket : rightHand, leftSocket >= 0 ? leftSocket : leftHand);
    }

    /// <summary>
    /// Blends <paramref name="upperBodyPose"/> over <paramref name="localPose"/> using <see cref="UpperBodyMask"/>,
    /// computes model transforms, and optionally locks the left hand onto <paramref name="supportGripModelPosition"/>
    /// with <see cref="TwoBoneIK"/>.
    /// </summary>
    public void Apply(
        Span<JointTransform> localPose,
        ReadOnlySpan<JointTransform> upperBodyPose,
        float upperBodyWeight,
        Span<Matrix4x4> modelTransforms,
        Vector3? supportGripModelPosition = null,
        Vector3? elbowPoleModelPosition = null,
        float supportHandIKWeight = 1f,
        Quaternion? supportGripModelRotation = null)
    {
        if (upperBodyWeight > 0f)
            PoseBlend.BlendMasked(localPose, upperBodyPose, UpperBodyMask, upperBodyWeight, localPose);

        if (supportGripModelPosition is { } target && supportHandIKWeight > 0f && HasSupportHandIK)
        {
            SkeletonPose.ComputeModelTransforms(Skeleton, localPose, modelTransforms);
            var pole = elbowPoleModelPosition ?? ComputeDefaultLeftElbowPole(modelTransforms);
            TwoBoneIK.Solve(
                Skeleton,
                localPose,
                modelTransforms,
                LeftUpperArmJoint,
                LeftLowerArmJoint,
                LeftHandJoint,
                target,
                pole,
                supportHandIKWeight,
                supportGripModelRotation);
        }
        else
        {
            SkeletonPose.ComputeModelTransforms(Skeleton, localPose, modelTransforms);
        }
    }

    /// <summary>
    /// Applies masked upper-body blending plus an additive recoil pose (difference between <paramref name="recoilPose"/>
    /// and <paramref name="recoilReferencePose"/>), then solves left-hand support-grip IK.
    /// </summary>
    public void ApplyWithAdditiveRecoil(
        Span<JointTransform> localPose,
        ReadOnlySpan<JointTransform> upperBodyPose,
        float upperBodyWeight,
        ReadOnlySpan<JointTransform> recoilPose,
        ReadOnlySpan<JointTransform> recoilReferencePose,
        float recoilWeight,
        Span<Matrix4x4> modelTransforms,
        Vector3? supportGripModelPosition = null,
        Vector3? elbowPoleModelPosition = null,
        float supportHandIKWeight = 1f,
        Quaternion? supportGripModelRotation = null)
    {
        if (upperBodyWeight > 0f)
            PoseBlend.BlendMasked(localPose, upperBodyPose, UpperBodyMask, upperBodyWeight, localPose);

        if (recoilWeight > 0f)
            PoseBlend.AddAdditive(localPose, recoilPose, recoilReferencePose, recoilWeight, localPose);

        if (supportGripModelPosition is { } target && supportHandIKWeight > 0f && HasSupportHandIK)
        {
            SkeletonPose.ComputeModelTransforms(Skeleton, localPose, modelTransforms);
            var pole = elbowPoleModelPosition ?? ComputeDefaultLeftElbowPole(modelTransforms);
            TwoBoneIK.Solve(
                Skeleton,
                localPose,
                modelTransforms,
                LeftUpperArmJoint,
                LeftLowerArmJoint,
                LeftHandJoint,
                target,
                pole,
                supportHandIKWeight,
                supportGripModelRotation);
        }
        else
        {
            SkeletonPose.ComputeModelTransforms(Skeleton, localPose, modelTransforms);
        }
    }

    /// <summary>
    /// Computes the model-space position of an object's secondary grip given its local offset from
    /// its primary grip (attached to <see cref="RightHandSocketJoint"/>).
    /// </summary>
    public Vector3 ComputeSupportGripTarget(ReadOnlySpan<Matrix4x4> modelTransforms, Vector3 secondaryGripLocalOffset)
    {
        if (RightHandSocketJoint < 0)
            throw new InvalidOperationException("No right-hand socket joint was resolved on this skeleton.");
        return Vector3.Transform(secondaryGripLocalOffset, modelTransforms[RightHandSocketJoint]);
    }

    private Vector3 ComputeDefaultLeftElbowPole(ReadOnlySpan<Matrix4x4> modelTransforms)
    {
        var shoulder = modelTransforms[LeftUpperArmJoint].Translation;
        var elbow = modelTransforms[LeftLowerArmJoint].Translation;
        // Bias the elbow naturally downward and outward from the torso.
        var outward = elbow - shoulder;
        outward.Y = 0f;
        var side = outward.LengthSquared() > 1e-6f ? Vector3.Normalize(outward) : new Vector3(-1f, 0f, 0f);
        return elbow + side * 0.25f + new Vector3(0f, -0.35f, 0f);
    }
}
