using System.Numerics;

namespace Smoke.Animation;

/// <summary>
/// Keeps the chest facing the character's heading while the hips follow a locomotion clip that turns the body toward
/// the movement, the spine half of Unreal's Orientation Warping. Directional "strafe" clips that turn the pelvis toward
/// the step (90° for a side step in common packs) also turn the chest, and a weapon held at the chest then points away
/// from the aim. The compensation measures the chest's yaw away from its rest facing and twists the spine bones back,
/// tapered so the bones nearest the chest take most of the turn.
/// </summary>
/// <remarks>Rotations are applied about the model's vertical axis. Allocation-free after construction.</remarks>
public sealed class SpineFacingCompensation
{
    private readonly Skeleton _skeleton;
    private readonly int[] _spine;
    private readonly float[] _shares;
    private readonly int _chest;
    private readonly Quaternion _restChestInverse;

    /// <param name="skeleton">The skeleton the poses use.</param>
    /// <param name="spineJoints">Spine joints from the pelvis upward; the last should be the chest or below it.</param>
    /// <param name="chestJoint">The joint whose facing is kept, normally the last spine joint.</param>
    /// <param name="shares">Share of the counter-rotation per spine joint, summing to 1; null spreads it evenly.</param>
    public SpineFacingCompensation(Skeleton skeleton, ReadOnlySpan<int> spineJoints, int chestJoint, ReadOnlySpan<float> shares = default)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (spineJoints.IsEmpty)
            throw new ArgumentException("At least one spine joint is required.", nameof(spineJoints));
        foreach (var joint in spineJoints)
        {
            if ((uint)joint >= (uint)skeleton.JointCount)
                throw new ArgumentOutOfRangeException(nameof(spineJoints));
        }
        if ((uint)chestJoint >= (uint)skeleton.JointCount)
            throw new ArgumentOutOfRangeException(nameof(chestJoint));
        if (!shares.IsEmpty && shares.Length != spineJoints.Length)
            throw new ArgumentException("Expected one share per spine joint.", nameof(shares));

        _skeleton = skeleton;
        _spine = spineJoints.ToArray();
        _chest = chestJoint;
        _shares = new float[_spine.Length];
        if (shares.IsEmpty)
        {
            Array.Fill(_shares, 1f / _spine.Length);
        }
        else
        {
            var total = 0f;
            foreach (var share in shares)
            {
                if (!float.IsFinite(share) || share < 0f)
                    throw new ArgumentOutOfRangeException(nameof(shares));
                total += share;
            }
            if (total <= 1e-6f)
                throw new ArgumentOutOfRangeException(nameof(shares));
            for (var i = 0; i < _shares.Length; i++)
                _shares[i] = shares[i] / total;
        }

        var model = new Matrix4x4[skeleton.JointCount];
        SkeletonPose.ComputeModelTransforms(skeleton, skeleton.RestPose, model);
        _restChestInverse = Quaternion.Inverse(Rotation(model[chestJoint]));
    }

    /// <summary>Yaw of the chest away from its rest facing in <paramref name="model"/>, in radians (positive turns left about +Y).</summary>
    public float MeasureChestYaw(ReadOnlySpan<Matrix4x4> model)
    {
        var delta = Rotation(model[_chest]) * _restChestInverse;
        var side = Vector3.Transform(Vector3.UnitX, delta);
        return MathF.Atan2(-side.Z, side.X);
    }

    /// <summary>
    /// Twists the spine of <paramref name="pose"/> so the chest turns back toward its rest facing by
    /// <paramref name="weight"/> of its current yaw. Returns the yaw removed, in radians.
    /// </summary>
    /// <param name="model">Scratch for model transforms, one per joint.</param>
    public float Apply(Span<JointTransform> pose, Span<Matrix4x4> model, float weight)
    {
        if (pose.Length != _skeleton.JointCount || model.Length < _skeleton.JointCount)
            throw new ArgumentException("Pose and scratch must match the skeleton.");
        if (!float.IsFinite(weight) || weight is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(weight));
        if (weight <= 0f)
            return 0f;

        SkeletonPose.ComputeModelTransforms(_skeleton, pose, model);
        var correction = -MeasureChestYaw(model) * weight;
        var parents = _skeleton.Parents;
        for (var i = 0; i < _spine.Length; i++)
        {
            var joint = _spine[i];
            var parent = parents[joint];
            var parentRotation = parent >= 0 ? Rotation(model[parent]) : Quaternion.Identity;
            // A turn about the model's vertical axis, expressed in the joint's parent frame. Earlier joints' turns are
            // also about that axis, so the pre-twist parent rotations stay valid for every joint.
            var twist = Quaternion.CreateFromAxisAngle(Vector3.UnitY, correction * _shares[i]);
            var local = Quaternion.Inverse(parentRotation) * twist * parentRotation;
            pose[joint] = pose[joint] with { Rotation = Quaternion.Normalize(local * pose[joint].Rotation) };
        }
        return -correction;
    }

    private static Quaternion Rotation(in Matrix4x4 transform)
    {
        var x = Vector3.Normalize(new Vector3(transform.M11, transform.M12, transform.M13));
        var y = Vector3.Normalize(new Vector3(transform.M21, transform.M22, transform.M23));
        var z = Vector3.Normalize(new Vector3(transform.M31, transform.M32, transform.M33));
        var normalized = new Matrix4x4(x.X, x.Y, x.Z, 0f, y.X, y.Y, y.Z, 0f, z.X, z.Y, z.Z, 0f, 0f, 0f, 0f, 1f);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(normalized));
    }
}
