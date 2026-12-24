using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Animation;

/// <summary>
/// Allocation-free analytical two-bone inverse kinematics solver (e.g., upper arm → forearm → hand for weapon
/// support-grip placement, or thigh → shin → foot for foot placement).
/// </summary>
/// <remarks>
/// Uses <c>System.Numerics</c> row-vector matrix order (<c>childModel = local * parentModel</c>) and Hamilton
/// quaternion composition (<c>world = parentWorld * local</c>), matching <see cref="SkeletonPose"/> and
/// <see cref="HumanoidRetargeter"/>.
/// </remarks>
public static class TwoBoneIK
{
    /// <summary>Finds the middle joint from a solved reach and orthonormal bend axes.</summary>
    public static Vector3 SolveJointPosition(Vector3 root, Vector3 direction, Vector3 bend,
        float upperLength, float lowerLength, float reach)
    {
        var cosine = Math.Clamp((upperLength * upperLength + reach * reach - lowerLength * lowerLength) /
                                (2f * upperLength * reach), -1f, 1f);
        var sine = MathF.Sqrt(MathF.Max(0f, 1f - cosine * cosine));
        return root + direction * (upperLength * cosine) + bend * (upperLength * sine);
    }

    /// <summary>
    /// Solves two-bone IK for the joint chain <paramref name="rootJoint"/> → <paramref name="midJoint"/> →
    /// <paramref name="endJoint"/> so that <paramref name="endJoint"/> reaches <paramref name="targetPosition"/>
    /// in model space while bending toward <paramref name="polePosition"/>.
    /// </summary>
    /// <param name="skeleton">Skeleton owning the pose.</param>
    /// <param name="localPose">Local joint transforms; <paramref name="rootJoint"/>, <paramref name="midJoint"/>
    /// (and <paramref name="endJoint"/> when <paramref name="targetEndRotation"/> is set) are updated in place.</param>
    /// <param name="modelTransforms">Scratch/output model-space joint matrices, updated to reflect the solved pose.</param>
    /// <param name="rootJoint">Top joint of the limb (e.g. shoulder / upper arm).</param>
    /// <param name="midJoint">Middle hinge joint (e.g. elbow / forearm). Must be a child of <paramref name="rootJoint"/>.</param>
    /// <param name="endJoint">End effector joint (e.g. wrist / hand). Must be a child of <paramref name="midJoint"/>.</param>
    /// <param name="targetPosition">Desired model-space position of <paramref name="endJoint"/>.</param>
    /// <param name="polePosition">Model-space pole/hint position indicating the preferred bend direction of <paramref name="midJoint"/>.</param>
    /// <param name="weight">Blend weight in <c>[0, 1]</c>; 0 leaves the pose unchanged and 1 applies the full IK solution.</param>
    /// <param name="targetEndRotation">Optional desired model-space rotation for <paramref name="endJoint"/> (e.g. weapon support-grip orientation).</param>
    public static void Solve(
        Skeleton skeleton,
        Span<JointTransform> localPose,
        Span<Matrix4x4> modelTransforms,
        int rootJoint,
        int midJoint,
        int endJoint,
        Vector3 targetPosition,
        Vector3 polePosition,
        float weight = 1f,
        Quaternion? targetEndRotation = null)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (localPose.Length != skeleton.JointCount)
            throw new ArgumentException($"Expected {skeleton.JointCount} joints, got {localPose.Length}.", nameof(localPose));
        if (modelTransforms.Length != skeleton.JointCount)
            throw new ArgumentException($"Expected {skeleton.JointCount} joints, got {modelTransforms.Length}.", nameof(modelTransforms));
        ValidateChain(skeleton, rootJoint, midJoint, endJoint);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(weight);
        ArgumentOutOfRangeException.ThrowIfNotFinite(targetPosition);
        ArgumentOutOfRangeException.ThrowIfNotFinite(polePosition);

        SkeletonPose.ComputeModelTransforms(skeleton, localPose, modelTransforms);
        if (weight <= 0f)
            return;

        var rootPos = modelTransforms[rootJoint].Translation;
        var midPos = modelTransforms[midJoint].Translation;
        var endPos = modelTransforms[endJoint].Translation;

        var upperVec = midPos - rootPos;
        var lowerVec = endPos - midPos;
        var upperLen = upperVec.Length();
        var lowerLen = lowerVec.Length();
        if (upperLen < 1e-5f || lowerLen < 1e-5f)
            return;

        var upperDirCur = upperVec / upperLen;
        var lowerDirCur = lowerVec / lowerLen;

        var toTarget = targetPosition - rootPos;
        var toTargetLen = toTarget.Length();
        var dirToTarget = toTargetLen > 1e-5f
            ? toTarget / toTargetLen
            : (endPos - rootPos).LengthSquared() > 1e-10f
                ? Vector3.Normalize(endPos - rootPos)
                : upperDirCur;

        var minDist = MathF.Abs(upperLen - lowerLen) + 1e-4f;
        var maxDist = upperLen + lowerLen - 1e-4f;
        if (maxDist <= minDist)
            return;

        var clampedDist = Math.Clamp(toTargetLen, minDist, maxDist);

        // Project the pole vector perpendicular to the root-to-target axis to define the bend plane.
        var poleVec = polePosition - rootPos;
        var bendDir = poleVec - Vector3.Dot(poleVec, dirToTarget) * dirToTarget;
        if (bendDir.LengthSquared() < 1e-8f)
            bendDir = upperVec - Vector3.Dot(upperVec, dirToTarget) * dirToTarget;
        if (bendDir.LengthSquared() < 1e-8f)
            bendDir = OrthogonalUnit(dirToTarget);
        else
            bendDir = Vector3.Normalize(bendDir);

        // Law of cosines for the root-mid-end triangle.
        var midPosDesired = SolveJointPosition(rootPos, dirToTarget, bendDir, upperLen, lowerLen, clampedDist);
        var endPosDesired = rootPos + dirToTarget * clampedDist;

        var upperDirDesired = Vector3.Normalize(midPosDesired - rootPos);
        var lowerDirDesired = Vector3.Normalize(endPosDesired - midPosDesired);

        // 1. Root joint rotation: swing upper limb onto desired direction, then twist into the bend plane.
        var rootSwing = ShortestArc(upperDirCur, upperDirDesired);
        var lowerAfterSwing = Vector3.Transform(lowerDirCur, rootSwing);

        var curPlane = lowerAfterSwing - Vector3.Dot(lowerAfterSwing, upperDirDesired) * upperDirDesired;
        var dstPlane = lowerDirDesired - Vector3.Dot(lowerDirDesired, upperDirDesired) * upperDirDesired;
        var rootTwist = curPlane.LengthSquared() > 1e-8f && dstPlane.LengthSquared() > 1e-8f
            ? ShortestArc(Vector3.Normalize(curPlane), Vector3.Normalize(dstPlane))
            : Quaternion.Identity;

        var rootDeltaWorld = Quaternion.Normalize(rootTwist * rootSwing);

        var rootParent = skeleton.Parents[rootJoint];
        var rootParentMatrix = rootParent < 0 ? skeleton.GetRootParentTransform(rootJoint) : modelTransforms[rootParent];
        var rootParentWorldRot = ExtractRotation(rootParentMatrix);
        var rootWorldCur = Quaternion.Normalize(rootParentWorldRot * localPose[rootJoint].Rotation);
        var rootWorldFull = Quaternion.Normalize(rootDeltaWorld * rootWorldCur);
        var rootLocalFull = Quaternion.Normalize(Quaternion.Inverse(rootParentWorldRot) * rootWorldFull);

        // 2. Mid joint rotation: align the forearm onto the desired elbow-to-target direction.
        var lowerAfterRoot = Vector3.Transform(lowerDirCur, rootDeltaWorld);
        var midDeltaWorld = ShortestArc(lowerAfterRoot, lowerDirDesired);
        var midWorldAfterRoot = Quaternion.Normalize(rootWorldFull * localPose[midJoint].Rotation);
        var midWorldFull = Quaternion.Normalize(midDeltaWorld * midWorldAfterRoot);
        var midLocalFull = Quaternion.Normalize(Quaternion.Inverse(rootWorldFull) * midWorldFull);

        localPose[rootJoint] = localPose[rootJoint] with
        {
            Rotation = weight >= 1f ? rootLocalFull : PoseBlend.Nlerp(localPose[rootJoint].Rotation, rootLocalFull, weight)
        };
        localPose[midJoint] = localPose[midJoint] with
        {
            Rotation = weight >= 1f ? midLocalFull : PoseBlend.Nlerp(localPose[midJoint].Rotation, midLocalFull, weight)
        };

        SkeletonPose.ComputeModelTransforms(skeleton, localPose, modelTransforms);

        if (targetEndRotation is { } desiredEndRot)
        {
            var midWorldFinal = ExtractRotation(modelTransforms[midJoint]);
            var endLocalTarget = Quaternion.Normalize(Quaternion.Inverse(midWorldFinal) * Quaternion.Normalize(desiredEndRot));
            localPose[endJoint] = localPose[endJoint] with
            {
                Rotation = weight >= 1f ? endLocalTarget : PoseBlend.Nlerp(localPose[endJoint].Rotation, endLocalTarget, weight)
            };
            SkeletonPose.ComputeModelTransforms(skeleton, localPose, modelTransforms);
        }
    }

    private static void ValidateChain(Skeleton skeleton, int rootJoint, int midJoint, int endJoint)
    {
        var count = (uint)skeleton.JointCount;
        if ((uint)rootJoint >= count)
            throw new ArgumentOutOfRangeException(nameof(rootJoint));
        if ((uint)midJoint >= count)
            throw new ArgumentOutOfRangeException(nameof(midJoint));
        if ((uint)endJoint >= count)
            throw new ArgumentOutOfRangeException(nameof(endJoint));
        if (skeleton.Parents[midJoint] != rootJoint)
            throw new ArgumentException($"Joint {midJoint} must be a direct child of {rootJoint}.", nameof(midJoint));
        if (skeleton.Parents[endJoint] != midJoint)
            throw new ArgumentException($"Joint {endJoint} must be a direct child of {midJoint}.", nameof(endJoint));
    }

    /// <summary>Extracts the orthonormal rotation from a model matrix, tolerating uniform/non-uniform scale.</summary>
    internal static Quaternion ExtractRotation(in Matrix4x4 matrix)
    {
        var x = new Vector3(matrix.M11, matrix.M12, matrix.M13);
        var y = new Vector3(matrix.M21, matrix.M22, matrix.M23);
        var z = new Vector3(matrix.M31, matrix.M32, matrix.M33);
        var lx = x.Length();
        var ly = y.Length();
        var lz = z.Length();
        if (lx < 1e-6f || ly < 1e-6f || lz < 1e-6f)
            return Quaternion.Identity;
        x /= lx;
        y /= ly;
        z /= lz;
        var basis = new Matrix4x4(
            x.X, x.Y, x.Z, 0f,
            y.X, y.Y, y.Z, 0f,
            z.X, z.Y, z.Z, 0f,
            0f, 0f, 0f, 1f);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(basis));
    }

    internal static Quaternion ShortestArc(Vector3 from, Vector3 to)
    {
        var dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        if (dot > 0.999999f)
            return Quaternion.Identity;
        if (dot < -0.999999f)
            return Quaternion.CreateFromAxisAngle(OrthogonalUnit(from), MathF.PI);
        var axis = Vector3.Cross(from, to);
        var s = MathF.Sqrt((1f + dot) * 2f);
        var invS = 1f / s;
        return Quaternion.Normalize(new Quaternion(axis.X * invS, axis.Y * invS, axis.Z * invS, s * 0.5f));
    }

    private static Vector3 OrthogonalUnit(Vector3 axis)
    {
        var reference = MathF.Abs(axis.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        return Vector3.Normalize(Vector3.Cross(axis, reference));
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
