using System.Numerics;

namespace Smoke.Animation;

/// <summary>
/// Reusable upper-body weapon layering and left-hand support-grip IK rig for humanoid skeletons.
/// </summary>
/// <remarks>
/// Resolves both Smoke canonical (<c>Spine</c>, <c>UpperArm.L</c>, <c>LowerArm.L</c>, <c>Hand.L</c>) and Mixamo
/// (<c>mixamorig:Spine</c>, <c>mixamorig:LeftArm</c>, <c>mixamorig:LeftForeArm</c>, <c>mixamorig:LeftHand</c>)
/// joint conventions, builds an upper-body <see cref="BoneMask"/>, and applies masked blending, optional additive
/// recoil, and <see cref="TwoBoneIK"/> on the support hand with zero per-frame allocations.
/// </remarks>
public sealed class UpperBodyWeaponLayer
{
    private static readonly string[] SpineNames = ["Spine", "mixamorig:Spine", "B-spine", "spine_01"];
    private static readonly string[] LeftUpperArmNames = ["UpperArm.L", "mixamorig:LeftArm", "B-upperArm.L", "upperarm_l"];
    private static readonly string[] LeftLowerArmNames = ["LowerArm.L", "mixamorig:LeftForeArm", "B-forearm.L", "lowerarm_l"];
    private static readonly string[] LeftHandNames = ["Hand.L", "mixamorig:LeftHand", "B-hand.L", "hand_l"];
    private static readonly string[] RightHandNames = ["Hand.R", "mixamorig:RightHand", "B-hand.R", "hand_r"];
    private static readonly string[] RightHandSocketNames = ["Socket_Hand_R", "Hand.R", "mixamorig:RightHand"];
    private static readonly string[] LeftHandSocketNames = ["Socket_Hand_L", "Hand.L", "mixamorig:LeftHand"];

    public UpperBodyWeaponLayer(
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

    /// <summary>Creates an <see cref="UpperBodyWeaponLayer"/> by resolving standard canonical or Mixamo bone names.</summary>
    public static UpperBodyWeaponLayer CreateHumanoid(Skeleton skeleton)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        var spine = FindFirst(skeleton, SpineNames);
        if (spine < 0)
            throw new ArgumentException("Could not resolve a Spine joint on the skeleton.", nameof(skeleton));

        var mask = BoneMask.FromSubtree(skeleton, spine);
        var leftUpper = FindFirst(skeleton, LeftUpperArmNames);
        var leftLower = FindFirst(skeleton, LeftLowerArmNames);
        var leftHand = FindFirst(skeleton, LeftHandNames);
        var rightHand = FindFirst(skeleton, RightHandNames);
        var rightSocket = FindFirst(skeleton, RightHandSocketNames);
        var leftSocket = FindFirst(skeleton, LeftHandSocketNames);

        return new UpperBodyWeaponLayer(skeleton, mask, spine, leftUpper, leftLower, leftHand, rightHand, rightSocket, leftSocket);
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
    /// Computes the model-space position of a weapon's <c>Socket_Grip_Support</c> given its local offset from
    /// <c>Socket_Grip_Main</c> (attached to <see cref="RightHandSocketJoint"/>).
    /// </summary>
    public Vector3 ComputeSupportGripTarget(ReadOnlySpan<Matrix4x4> modelTransforms, Vector3 weaponSupportGripLocalOffset)
    {
        if (RightHandSocketJoint < 0)
            throw new InvalidOperationException("No right-hand socket joint was resolved on this skeleton.");
        return Vector3.Transform(weaponSupportGripLocalOffset, modelTransforms[RightHandSocketJoint]);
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

    private static int FindFirst(Skeleton skeleton, string[] names)
    {
        foreach (var name in names)
        {
            var index = skeleton.IndexOf(name);
            if (index >= 0)
                return index;
        }
        return -1;
    }
}
