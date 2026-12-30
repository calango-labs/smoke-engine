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

    /// <summary>Gets the skeleton joint index mapped to <paramref name="bodySlot"/>, or -1 if unmapped.</summary>
    public int GetJointForBodySlot(int bodySlot)
    {
        if ((uint)bodySlot >= (uint)_jointIndices.Length)
            throw new ArgumentOutOfRangeException(nameof(bodySlot));
        return _jointIndices[bodySlot];
    }

    /// <summary>Attempts to look up the exact body slot directly mapped to <paramref name="jointIndex"/>. Zero allocations.</summary>
    public bool TryGetBodySlotForJoint(int jointIndex, out int bodySlot)
    {
        if ((uint)jointIndex >= (uint)_skeletonJointCount)
        {
            bodySlot = -1;
            return false;
        }
        bodySlot = _jointToRagdollSlot[jointIndex];
        return bodySlot >= 0;
    }

    /// <summary>
    /// Resolves <paramref name="jointIndex"/> to its directly mapped body slot or, if unmapped, walks up
    /// <see cref="Skeleton.Parents"/> to find the nearest mapped physical ancestor. Never picks an unrelated body.
    /// </summary>
    public bool TryResolveNearestBodySlot(Skeleton skeleton, int jointIndex, out int bodySlot, out int ancestorHopDistance)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (skeleton.JointCount != _skeletonJointCount)
            throw new ArgumentException($"Expected skeleton with {_skeletonJointCount} joints, got {skeleton.JointCount}.", nameof(skeleton));

        if ((uint)jointIndex >= (uint)_skeletonJointCount)
        {
            bodySlot = -1;
            ancestorHopDistance = -1;
            return false;
        }

        var parents = skeleton.Parents;
        var current = jointIndex;
        var hops = 0;
        while (current >= 0)
        {
            var slot = _jointToRagdollSlot[current];
            if (slot >= 0)
            {
                bodySlot = slot;
                ancestorHopDistance = hops;
                return true;
            }
            current = parents[current];
            hops++;
        }

        bodySlot = -1;
        ancestorHopDistance = -1;
        return false;
    }

    /// <summary>Calibrates body frames in each mapped joint's bind space.</summary>
    public void CalibrateBodyFrames(Skeleton skeleton, ReadOnlySpan<Matrix4x4> restBodyFrames, Span<Matrix4x4> bodyToJoint)
    {
        var rest = new Matrix4x4[skeleton.JointCount];
        CalibrateBodyFrames(skeleton, restBodyFrames, rest, bodyToJoint);
    }

    /// <summary>Calibrates body frames in each mapped joint's bind space using caller-owned scratch memory (zero allocations).</summary>
    public void CalibrateBodyFrames(
        Skeleton skeleton,
        ReadOnlySpan<Matrix4x4> restBodyFrames,
        Span<Matrix4x4> restModelScratch,
        Span<Matrix4x4> bodyToJoint)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (skeleton.JointCount != _skeletonJointCount)
            throw new ArgumentException($"Expected skeleton with {_skeletonJointCount} joints, got {skeleton.JointCount}.", nameof(skeleton));
        if (restModelScratch.Length != _skeletonJointCount)
            throw new ArgumentException($"Expected {_skeletonJointCount} rest model scratch entries.", nameof(restModelScratch));
        if (restBodyFrames.Length < _jointIndices.Length)
            throw new ArgumentException($"Expected at least {_jointIndices.Length} rest body frames.", nameof(restBodyFrames));
        if (bodyToJoint.Length < _jointIndices.Length)
            throw new ArgumentException($"Expected at least {_jointIndices.Length} bodyToJoint slots.", nameof(bodyToJoint));

        SkeletonPose.ComputeModelTransforms(skeleton, skeleton.RestPose, restModelScratch);
        for (var slot = 0; slot < _jointIndices.Length; slot++)
        {
            var joint = _jointIndices[slot];
            if (joint < 0)
            {
                bodyToJoint[slot] = Matrix4x4.Identity;
                continue;
            }
            if (!Matrix4x4.Invert(restModelScratch[joint], out var inverse))
                throw new ArgumentException("A mapped joint has a singular rest transform.", nameof(skeleton));
            bodyToJoint[slot] = restBodyFrames[slot] * inverse;
        }
    }

    /// <summary>Builds <paramref name="bodyToJoint"/> frames directly from local center-of-mass offsets and reference rotations.</summary>
    public void CalibrateBodyFramesFromLocalOffsets(
        ReadOnlySpan<Vector3> localCenterOffsets,
        ReadOnlySpan<Quaternion> localReferenceRotations,
        Span<Matrix4x4> bodyToJoint)
    {
        if (localCenterOffsets.Length < _jointIndices.Length)
            throw new ArgumentException($"Expected at least {_jointIndices.Length} local offsets.", nameof(localCenterOffsets));
        if (localReferenceRotations.Length < _jointIndices.Length)
            throw new ArgumentException($"Expected at least {_jointIndices.Length} local reference rotations.", nameof(localReferenceRotations));
        if (bodyToJoint.Length < _jointIndices.Length)
            throw new ArgumentException($"Expected at least {_jointIndices.Length} bodyToJoint slots.", nameof(bodyToJoint));

        for (var slot = 0; slot < _jointIndices.Length; slot++)
        {
            var offset = localCenterOffsets[slot];
            if (!float.IsFinite(offset.X) || !float.IsFinite(offset.Y) || !float.IsFinite(offset.Z))
                throw new ArgumentException($"Local offset at slot {slot} must be finite.", nameof(localCenterOffsets));
            var rot = ValidateUnitQuaternion(localReferenceRotations[slot], nameof(localReferenceRotations));
            var frame = Matrix4x4.CreateFromQuaternion(rot);
            frame.Translation = offset;
            bodyToJoint[slot] = frame;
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

    /// <summary>
    /// Blends complete calibrated body poses into already evaluated model transforms with optional per-body weights
    /// and explicit root-joint control. Unmapped joints and zero-weight joints inherit their adjusted parent cleanly
    /// without drift. Zero heap allocations.
    /// </summary>
    public void BlendWorldBodyPoses(
        Skeleton skeleton,
        ReadOnlySpan<JointTransform> localPose,
        Span<Matrix4x4> model,
        Matrix4x4 actorToWorld,
        ReadOnlySpan<Matrix4x4> bodyToJoint,
        ReadOnlySpan<RagdollWorldPose> bodies,
        float globalWeight,
        ReadOnlySpan<float> perBodyWeights,
        bool affectRootJoints = true)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (skeleton.JointCount != _skeletonJointCount)
            throw new ArgumentException($"Expected skeleton with {_skeletonJointCount} joints, got {skeleton.JointCount}.", nameof(skeleton));
        if (localPose.Length != _skeletonJointCount)
            throw new ArgumentException($"Expected {_skeletonJointCount} local pose entries.", nameof(localPose));
        if (model.Length != _skeletonJointCount)
            throw new ArgumentException($"Expected {_skeletonJointCount} model matrix entries.", nameof(model));
        if (bodyToJoint.Length < _jointIndices.Length)
            throw new ArgumentException($"Expected at least {_jointIndices.Length} bodyToJoint entries.", nameof(bodyToJoint));
        if (bodies.Length < _jointIndices.Length)
            throw new ArgumentException($"Expected at least {_jointIndices.Length} body poses.", nameof(bodies));
        if (!perBodyWeights.IsEmpty && perBodyWeights.Length < _jointIndices.Length)
            throw new ArgumentException($"Expected at least {_jointIndices.Length} per-body weights.", nameof(perBodyWeights));
        if (!float.IsFinite(globalWeight) || globalWeight < 0f || globalWeight > 1f)
            throw new ArgumentOutOfRangeException(nameof(globalWeight), "Global blend weight must lie in [0, 1].");

        if (globalWeight == 0f)
            return;

        // Validate actorToWorld and per-body weights before mutating model transforms.
        var origin = actorToWorld.Translation;
        if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Y) || !float.IsFinite(origin.Z))
            throw new ArgumentException("Actor world translation must be finite.", nameof(actorToWorld));
        actorToWorld.Translation = Vector3.Zero;
        if (!Matrix4x4.Invert(actorToWorld, out var worldToActor))
            throw new ArgumentException("The actor transform must be invertible.", nameof(actorToWorld));

        if (!perBodyWeights.IsEmpty)
        {
            for (var s = 0; s < _jointIndices.Length; s++)
            {
                if (!float.IsFinite(perBodyWeights[s]) || perBodyWeights[s] < 0f || perBodyWeights[s] > 1f)
                    throw new ArgumentOutOfRangeException(nameof(perBodyWeights), $"Per-body weight at slot {s} must lie in [0, 1].");
            }
        }

        var parents = skeleton.Parents;
        var order = skeleton.EvaluationOrder;

        for (var i = 0; i < order.Length; i++)
        {
            var joint = order[i];
            var parent = parents[joint];
            var slot = _jointToRagdollSlot[joint];
            var bodyWeight = slot >= 0 ? (perBodyWeights.IsEmpty ? 1f : perBodyWeights[slot]) : 0f;
            var effectiveWeight = globalWeight * bodyWeight;

            if (slot < 0 || effectiveWeight <= 0f || bodies[slot].Orientation == default || (!affectRootJoints && parent < 0))
            {
                if (parent >= 0)
                    model[joint] = localPose[joint].ToMatrix() * model[parent];
                continue;
            }

            var target = bodies[slot];
            var targetRot = ValidateUnitQuaternion(target.Orientation, nameof(bodies));
            if (!float.IsFinite(target.Position.X) || !float.IsFinite(target.Position.Y) || !float.IsFinite(target.Position.Z))
                throw new ArgumentException($"Body {slot} position must be finite.", nameof(bodies));

            var animatedModel = parent >= 0 ? localPose[joint].ToMatrix() * model[parent] : model[joint];
            var jointWorld = animatedModel * actorToWorld;
            var current = ExtractBodyPose(bodyToJoint[slot] * jointWorld);
            if (Quaternion.Dot(current.Orientation, targetRot) < 0f)
                targetRot = -targetRot;

            var orientation = effectiveWeight >= 1f
                ? targetRot
                : Quaternion.Normalize(Quaternion.Slerp(current.Orientation, targetRot, effectiveWeight));
            var delta = Quaternion.Normalize(orientation * Quaternion.Conjugate(current.Orientation));
            var position = effectiveWeight >= 1f
                ? target.Position - origin
                : Vector3.Lerp(current.Position, target.Position - origin, effectiveWeight);
            var worldDelta = Matrix4x4.CreateFromQuaternion(delta);
            worldDelta.Translation = position - Vector3.Transform(current.Position, delta);
            model[joint] = jointWorld * worldDelta * worldToActor;
        }
    }

    /// <summary>
    /// Extracts local <see cref="JointTransform"/>s from evaluated model-space joint transforms so a reconstructed
    /// physical pose can be fed into local-space pose blenders, inertializers, or dead blenders. Zero allocations.
    /// </summary>
    public static void ExtractLocalPoseFromModelTransforms(
        Skeleton skeleton,
        ReadOnlySpan<Matrix4x4> model,
        Span<JointTransform> destinationLocalPose)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (model.Length != skeleton.JointCount)
            throw new ArgumentException($"Expected {skeleton.JointCount} model transforms.", nameof(model));
        if (destinationLocalPose.Length != skeleton.JointCount)
            throw new ArgumentException($"Expected {skeleton.JointCount} destination local pose entries.", nameof(destinationLocalPose));

        var parents = skeleton.Parents;
        for (var joint = 0; joint < skeleton.JointCount; joint++)
        {
            var parent = parents[joint];
            var parentMatrix = parent < 0 ? skeleton.GetRootParentTransform(joint) : model[parent];
            var localMatrix = Matrix4x4.Invert(parentMatrix, out var invParent)
                ? model[joint] * invParent
                : model[joint];

            if (Matrix4x4.Decompose(localMatrix, out var scale, out var rotation, out var translation))
            {
                destinationLocalPose[joint] = new JointTransform(translation, Quaternion.Normalize(rotation), scale);
            }
            else
            {
                destinationLocalPose[joint] = skeleton.RestPose[joint];
            }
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
