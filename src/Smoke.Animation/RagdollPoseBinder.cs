using System.Numerics;

namespace Smoke.Animation;

/// <summary>A rigid body center and its orientation in world space.</summary>
public readonly record struct RagdollWorldPose(Vector3 Position, Quaternion Orientation);

/// <summary>
/// Allocation-free mapper that converts physics ragdoll world bone rotations back into
/// a <see cref="Skeleton"/>'s local joint space and blends them into a pose.
/// </summary>
public sealed class RagdollPoseBinder
{
    private readonly int _skeletonJointCount;
    private readonly int[] _jointIndices;
    private readonly int[] _jointToRagdollSlot;

    /// <summary>Creates a binder from explicit skeleton joint indices (use -1 for unmapped ragdoll bones).</summary>
    public RagdollPoseBinder(Skeleton skeleton, ReadOnlySpan<int> jointIndices)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (jointIndices.IsEmpty)
            throw new ArgumentException("At least one ragdoll bone slot is required.", nameof(jointIndices));

        _skeletonJointCount = skeleton.JointCount;
        _jointIndices = jointIndices.ToArray();
        _jointToRagdollSlot = new int[_skeletonJointCount];
        Array.Fill(_jointToRagdollSlot, -1);

        for (var slot = 0; slot < _jointIndices.Length; slot++)
        {
            var joint = _jointIndices[slot];
            if (joint == -1)
                continue;
            if ((uint)joint >= (uint)_skeletonJointCount)
                throw new ArgumentOutOfRangeException(nameof(jointIndices), $"Joint index {joint} at slot {slot} is out of range for skeleton with {_skeletonJointCount} joints.");
            if (_jointToRagdollSlot[joint] != -1)
                throw new ArgumentException($"Skeleton joint {joint} is mapped more than once (slots {_jointToRagdollSlot[joint]} and {slot}).", nameof(jointIndices));
            _jointToRagdollSlot[joint] = slot;
        }
    }

    public int RagdollBoneCount => _jointIndices.Length;
    public ReadOnlySpan<int> MappedJointIndices => _jointIndices;

    /// <summary>Calibrates body frames in each mapped joint's bind space.</summary>
    public void CalibrateBodyFrames(Skeleton skeleton, ReadOnlySpan<Matrix4x4> restBodyFrames, Span<Matrix4x4> bodyToJoint)
    {
        var rest = new Matrix4x4[skeleton.JointCount];
        SkeletonPose.ComputeModelTransforms(skeleton, skeleton.RestPose, rest);
        for (var slot = 0; slot < _jointIndices.Length; slot++)
        {
            var joint = _jointIndices[slot];
            if (joint < 0)
                continue;
            if (!Matrix4x4.Invert(rest[joint], out var inverse))
                throw new ArgumentException("A mapped joint has a singular rest transform.", nameof(skeleton));
            bodyToJoint[slot] = restBodyFrames[slot] * inverse;
        }
    }

    /// <summary>Projects evaluated joint transforms into calibrated world-space body frames.</summary>
    public void ReadWorldBodyPoses(ReadOnlySpan<Matrix4x4> model, Matrix4x4 actorToWorld,
        ReadOnlySpan<Matrix4x4> bodyToJoint, Span<RagdollWorldPose> destination)
    {
        for (var slot = 0; slot < _jointIndices.Length; slot++)
        {
            var joint = _jointIndices[slot];
            if (joint >= 0)
                destination[slot] = ExtractBodyPose(bodyToJoint[slot] * model[joint] * actorToWorld);
        }
    }

    /// <summary>
    /// Blends complete calibrated body poses into already evaluated model transforms. Unmapped joints
    /// inherit their adjusted parent while each mapped joint reaches its independent body target.
    /// </summary>
    public void BlendWorldBodyPoses(Skeleton skeleton, ReadOnlySpan<JointTransform> localPose,
        Span<Matrix4x4> model, Matrix4x4 actorToWorld, ReadOnlySpan<Matrix4x4> bodyToJoint,
        ReadOnlySpan<RagdollWorldPose> bodies, float weight)
    {
        if (weight == 0f)
            return;
        // Work relative to the actor origin so local-frame operations keep their precision far from world zero.
        var origin = actorToWorld.Translation;
        actorToWorld.Translation = Vector3.Zero;
        if (!Matrix4x4.Invert(actorToWorld, out var worldToActor))
            throw new ArgumentException("The actor transform must be invertible.", nameof(actorToWorld));

        foreach (var joint in skeleton.EvaluationOrder)
        {
            var slot = _jointToRagdollSlot[joint];
            if (slot < 0 || bodies[slot].Orientation == default)
            {
                var parent = skeleton.Parents[joint];
                if (parent >= 0)
                    model[joint] = localPose[joint].ToMatrix() * model[parent];
                continue;
            }

            var jointWorld = model[joint] * actorToWorld;
            var current = ExtractBodyPose(bodyToJoint[slot] * jointWorld);
            var target = bodies[slot];
            var orientation = Quaternion.Slerp(current.Orientation, target.Orientation, weight);
            var delta = Quaternion.Normalize(orientation * Quaternion.Conjugate(current.Orientation));
            var position = Vector3.Lerp(current.Position, target.Position - origin, weight);
            var worldDelta = Matrix4x4.CreateFromQuaternion(delta);
            worldDelta.Translation = position - Vector3.Transform(current.Position, delta);
            model[joint] = jointWorld * worldDelta * worldToActor;
        }
    }

    private static RagdollWorldPose ExtractBodyPose(Matrix4x4 frame)
    {
        // Strip scale and shear while preserving the capsule's longitudinal Y axis.
        var y = Vector3.Normalize(new Vector3(frame.M21, frame.M22, frame.M23));
        var z = Vector3.Normalize(Vector3.Cross(new Vector3(frame.M11, frame.M12, frame.M13), y));
        var x = Vector3.Cross(y, z);
        var rigid = new Matrix4x4(x.X, x.Y, x.Z, 0f, y.X, y.Y, y.Z, 0f, z.X, z.Y, z.Z, 0f, 0f, 0f, 0f, 1f);
        return new RagdollWorldPose(frame.Translation, Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(rigid)));
    }

    /// <summary>Creates a binder by matching each ragdoll bone's joint name against <paramref name="skeleton"/>.</summary>
    public static RagdollPoseBinder CreateByJointNames(Skeleton skeleton, ReadOnlySpan<string> boneJointNames)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (boneJointNames.IsEmpty)
            throw new ArgumentException("At least one joint name is required.", nameof(boneJointNames));

        var indices = new int[boneJointNames.Length];
        for (var i = 0; i < boneJointNames.Length; i++)
        {
            var name = boneJointNames[i];
            indices[i] = string.IsNullOrWhiteSpace(name) ? -1 : skeleton.IndexOf(name);
        }

        return new RagdollPoseBinder(skeleton, indices);
    }

    /// <summary>
    /// Evaluates <paramref name="skeleton"/> in parent-first order, converting mapped world-space rotations
    /// from <paramref name="physicalBoneWorldRotations"/> into local joint space and blending them into
    /// <paramref name="localPose"/> without allocating.
    /// </summary>
    public void BlendWorldRotationsIntoLocalPose(
        Skeleton skeleton,
        ReadOnlySpan<Quaternion> physicalBoneWorldRotations,
        Quaternion actorRootWorldRotation,
        Span<JointTransform> localPose,
        Span<Matrix4x4> modelScratch,
        float blendWeight,
        ReadOnlySpan<float> perBoneWeights = default)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (skeleton.JointCount != _skeletonJointCount)
            throw new ArgumentException($"Expected skeleton with {_skeletonJointCount} joints, got {skeleton.JointCount}.", nameof(skeleton));
        if (localPose.Length != _skeletonJointCount)
            throw new ArgumentException($"Expected {skeleton.JointCount} local pose entries, got {localPose.Length}.", nameof(localPose));
        if (modelScratch.Length != _skeletonJointCount)
            throw new ArgumentException($"Expected {skeleton.JointCount} model matrix scratch entries, got {modelScratch.Length}.", nameof(modelScratch));
        if (physicalBoneWorldRotations.Length < _jointIndices.Length)
            throw new ArgumentException($"Expected at least {_jointIndices.Length} physical bone rotations.", nameof(physicalBoneWorldRotations));
        if (!perBoneWeights.IsEmpty && perBoneWeights.Length < _jointIndices.Length)
            throw new ArgumentException($"Expected at least {_jointIndices.Length} per-bone weights.", nameof(perBoneWeights));
        if (!float.IsFinite(blendWeight) || blendWeight < 0f || blendWeight > 1f)
            throw new ArgumentOutOfRangeException(nameof(blendWeight), "Blend weight must lie in [0, 1].");

        var rootRot = ValidateUnitQuaternion(actorRootWorldRotation, nameof(actorRootWorldRotation));
        var parents = skeleton.Parents;
        var order = skeleton.EvaluationOrder;

        for (var i = 0; i < order.Length; i++)
        {
            var joint = order[i];
            var parent = parents[joint];
            var parentModelMatrix = parent < 0 ? skeleton.GetRootParentTransform(joint) : modelScratch[parent];

            var slot = _jointToRagdollSlot[joint];
            if (slot >= 0 && blendWeight > 0f)
            {
                var boneWeight = perBoneWeights.IsEmpty ? 1f : perBoneWeights[slot];
                if (!float.IsFinite(boneWeight) || boneWeight < 0f || boneWeight > 1f)
                    throw new ArgumentOutOfRangeException(nameof(perBoneWeights), "Per-bone blend weights must lie in [0, 1].");

                var effectiveWeight = blendWeight * boneWeight;
                if (effectiveWeight > 0f)
                {
                    var physWorldRot = ValidateUnitQuaternion(physicalBoneWorldRotations[slot], nameof(physicalBoneWorldRotations));
                    var parentModelRot = Matrix4x4.Decompose(parentModelMatrix, out _, out var extractedRot, out _)
                        ? Quaternion.Normalize(extractedRot)
                        : Quaternion.Identity;

                    // Row-vector matrix order: M_local * M_parent * M_root corresponds to q_root * q_parent * q_local.
                    var parentWorldRot = Quaternion.Normalize(rootRot * parentModelRot);
                    var targetLocalRot = Quaternion.Normalize(Quaternion.Conjugate(parentWorldRot) * physWorldRot);

                    ref var current = ref localPose[joint];
                    var currentRot = Quaternion.Normalize(current.Rotation);
                    if (Quaternion.Dot(currentRot, targetLocalRot) < 0f)
                        targetLocalRot = -targetLocalRot;

                    var blendedRot = effectiveWeight >= 1f
                        ? targetLocalRot
                        : Quaternion.Normalize(Quaternion.Slerp(currentRot, targetLocalRot, effectiveWeight));

                    current = current with { Rotation = blendedRot };
                }
            }

            modelScratch[joint] = localPose[joint].ToMatrix() * parentModelMatrix;
        }
    }

    private static Quaternion ValidateUnitQuaternion(Quaternion q, string paramName)
    {
        if (!float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W) ||
            MathF.Abs(q.Length() - 1f) > 1e-3f)
        {
            throw new ArgumentException("Quaternion must be finite and unit-length.", paramName);
        }
        return Quaternion.Normalize(q);
    }
}
