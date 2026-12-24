using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Animation;

/// <summary>Allocation-free weighted blending of local poses.</summary>
/// <remarks>
/// <para>
/// Translation and scale blend as weighted linear averages. Rotation blends by normalized linear interpolation
/// (nlerp): the weighted quaternions are summed and the sum is normalized. Before summing, each joint's rotation is
/// negated when it lies in the opposite hemisphere from the joint's reference rotation, which is the rotation of the
/// first pose with a positive weight. <c>q</c> and <c>-q</c> are the same rotation, so this keeps the blend on the
/// shortest arc instead of passing through the long way round.
/// </para>
/// <para>
/// Nlerp is used instead of slerp because a weighted average of N rotations has no closed-form slerp: chained
/// pairwise slerps depend on the order of the poses. The normalized weighted sum is commutative, needs no
/// trigonometry and is exact at the endpoints and at the midpoint of two rotations. It eases the angular velocity
/// between them, which matters little for blending poses of the same skeleton that lie close together. Clip keys
/// are still sampled with slerp, as glTF specifies.
/// </para>
/// </remarks>
public static class PoseBlend
{
    /// <summary>Samples an authored layer and blends it over the current local pose before IK or palette evaluation.</summary>
    public static void SampleLayer(AnimationClip clip, float time, float weight, BoneMask? mask,
        ReadOnlySpan<JointTransform> referencePose, Span<JointTransform> pose, Span<JointTransform> scratch)
    {
        if (weight <= 0f)
            return;
        referencePose.CopyTo(scratch);
        clip.Sample(time, scratch);
        if (mask is null)
            Lerp(pose, scratch, weight, pose);
        else
            BlendMasked(pose, scratch, mask, weight, pose);
    }

    /// <summary>Blends <c>weights.Length</c> poses stored back to back in <paramref name="poses"/>.</summary>
    /// <param name="poses">Pose <c>i</c> occupies <c>[i * result.Length, (i + 1) * result.Length)</c>.</param>
    /// <param name="weights">Non-negative finite weights with a positive sum. They are normalized, so only their ratios matter.
    /// A pose with zero weight is skipped and may hold stale data.</param>
    /// <param name="result">The blended pose, one entry per joint. It may not overlap <paramref name="poses"/>.</param>
    public static void Blend(ReadOnlySpan<JointTransform> poses, ReadOnlySpan<float> weights, Span<JointTransform> result)
    {
        var joints = result.Length;
        if (joints == 0 || poses.Length != weights.Length * joints)
            throw new ArgumentException("The poses must hold one pose of result.Length joints per weight.", nameof(poses));
        if (poses.Overlaps(result))
            throw new ArgumentException("The result pose may not overlap the input poses.", nameof(result));
        var total = 0f;
        var reference = -1;
        for (var pose = 0; pose < weights.Length; pose++)
        {
            var weight = weights[pose];
            if (!(float.IsFinite(weight) && weight >= 0f))
                throw new ArgumentOutOfRangeException(nameof(weights), "Blend weights must be finite and non-negative.");
            if (weight > 0f && reference < 0)
                reference = pose;
            total += weight;
        }
        if (!(total > 0f && float.IsFinite(total)))
            throw new ArgumentOutOfRangeException(nameof(weights), "Blend weights must have a positive, finite sum.");

        var scale = 1f / total;
        var first = poses.Slice(reference * joints, joints);
        var firstWeight = weights[reference] * scale;
        for (var joint = 0; joint < joints; joint++)
        {
            var source = first[joint];
            result[joint] = new JointTransform(source.Translation * firstWeight, source.Rotation * firstWeight, source.Scale * firstWeight);
        }
        for (var pose = reference + 1; pose < weights.Length; pose++)
        {
            var weight = weights[pose] * scale;
            if (weight <= 0f)
                continue;
            var source = poses.Slice(pose * joints, joints);
            for (var joint = 0; joint < joints; joint++)
            {
                ref var target = ref result[joint];
                var value = source[joint];
                // Hemisphere alignment against the reference pose keeps the sum on the shortest arc.
                var rotationWeight = Quaternion.Dot(value.Rotation, first[joint].Rotation) < 0f ? -weight : weight;
                target = new JointTransform(target.Translation + value.Translation * weight,
                    target.Rotation + value.Rotation * rotationWeight, target.Scale + value.Scale * weight);
            }
        }
        for (var joint = 0; joint < joints; joint++)
        {
            ref var target = ref result[joint];
            // Every term has a non-negative dot product with the reference, so the sum cannot vanish.
            target = target with { Rotation = Quaternion.Normalize(target.Rotation) };
        }
    }

    /// <summary>Blends two poses: <paramref name="amount"/> 0 gives <paramref name="from"/> and 1 gives <paramref name="to"/>.</summary>
    /// <remarks>This matches <see cref="Blend"/> with weights <c>(1 - amount, amount)</c>. <paramref name="result"/> may alias either input.</remarks>
    public static void Lerp(ReadOnlySpan<JointTransform> from, ReadOnlySpan<JointTransform> to, float amount, Span<JointTransform> result)
    {
        if (from.Length != result.Length || to.Length != result.Length)
            throw new ArgumentException("Both poses and the result require the same joint count.", nameof(result));
        ArgumentOutOfRangeException.ThrowIfNotNormalized(amount);
        for (var joint = 0; joint < result.Length; joint++)
            result[joint] = Lerp(from[joint], to[joint], amount);
    }

    /// <summary>Blends two joint transforms with nlerp on the shortest arc for rotation.</summary>
    public static JointTransform Lerp(in JointTransform from, in JointTransform to, float amount) => new(
        Vector3.Lerp(from.Translation, to.Translation, amount),
        Nlerp(from.Rotation, to.Rotation, amount),
        Vector3.Lerp(from.Scale, to.Scale, amount));

    /// <summary>Normalized linear interpolation along the shortest arc between two unit quaternions.</summary>
    public static Quaternion Nlerp(Quaternion from, Quaternion to, float amount)
    {
        var toWeight = Quaternion.Dot(from, to) < 0f ? -amount : amount;
        var blended = from * (1f - amount) + to * toWeight;
        return blended.LengthSquared() > 1e-12f ? Quaternion.Normalize(blended) : Quaternion.Identity;
    }

    /// <summary>
    /// Blends <paramref name="overlay"/> over <paramref name="basePose"/> using per-joint weights from <paramref name="mask"/>
    /// scaled by <paramref name="layerWeight"/>. <paramref name="result"/> may alias either input pose.
    /// </summary>
    public static void BlendMasked(ReadOnlySpan<JointTransform> basePose, ReadOnlySpan<JointTransform> overlay,
        BoneMask mask, float layerWeight, Span<JointTransform> result)
    {
        ArgumentNullException.ThrowIfNull(mask);
        var joints = result.Length;
        if (basePose.Length != joints || overlay.Length != joints || mask.JointCount != joints)
            throw new ArgumentException("Poses, mask, and result must have the same joint count.", nameof(result));
        ArgumentOutOfRangeException.ThrowIfNotNormalized(layerWeight);

        var weights = mask.Weights;
        for (var joint = 0; joint < joints; joint++)
        {
            var w = weights[joint] * layerWeight;
            result[joint] = w <= 0f ? basePose[joint] : w >= 1f ? overlay[joint] : Lerp(basePose[joint], overlay[joint], w);
        }
    }

    /// <summary>
    /// Applies an additive pose delta (difference between <paramref name="additivePose"/> and <paramref name="referencePose"/>)
    /// onto <paramref name="basePose"/> scaled by <paramref name="weight"/>. <paramref name="result"/> may alias <paramref name="basePose"/>.
    /// </summary>
    public static void AddAdditive(ReadOnlySpan<JointTransform> basePose, ReadOnlySpan<JointTransform> additivePose,
        ReadOnlySpan<JointTransform> referencePose, float weight, Span<JointTransform> result)
    {
        var joints = result.Length;
        if (basePose.Length != joints || additivePose.Length != joints || referencePose.Length != joints)
            throw new ArgumentException("All poses and result must have the same joint count.", nameof(result));
        ArgumentOutOfRangeException.ThrowIfNotNormalized(weight);

        for (var joint = 0; joint < joints; joint++)
        {
            var baseJoint = basePose[joint];
            if (weight <= 0f)
            {
                result[joint] = baseJoint;
                continue;
            }
            var add = additivePose[joint];
            var reference = referencePose[joint];
            var deltaTranslation = add.Translation - reference.Translation;
            var deltaRotation = Quaternion.Normalize(Quaternion.Inverse(reference.Rotation) * add.Rotation);
            var weightedDelta = Nlerp(Quaternion.Identity, deltaRotation, weight);
            var deltaScale = add.Scale - reference.Scale;
            result[joint] = new JointTransform(
                baseJoint.Translation + deltaTranslation * weight,
                Quaternion.Normalize(baseJoint.Rotation * weightedDelta),
                baseJoint.Scale + deltaScale * weight);
        }
    }
}
