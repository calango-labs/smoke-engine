using System.Numerics;
using Smoke.Extensions;

namespace Smoke.Animation;

/// <summary>Joint indices and knee pole hint for one leg chain solved by <see cref="FootIkSolver"/>.</summary>
public readonly record struct FootIkChain(
    int ThighJoint,
    int ShinJoint,
    int FootJoint,
    Vector3 KneePoleLocalOffset);

/// <summary>Ground contact sample in character model space for one foot.</summary>
public readonly record struct FootIkGroundTarget(
    bool HasGround,
    float GroundYModelSpace,
    Vector3 GroundNormalModelSpace,
    float FootSoleHeightOffset = 0.08f,
    float Weight = 1f,
    Vector2? FootHorizontalModelSpace = null);

/// <summary>
/// Allocation-free bipedal Foot IK solver built on <see cref="TwoBoneIK"/> that adjusts pelvis height and
/// plants both feet on uneven slopes, steps, and stairs.
/// </summary>
public static class FootIkSolver
{
    /// <summary>
    /// Lifts a penetrating forefoot about the solved ankle. If an optional tip still penetrates
    /// at the ankle limit, the toe base can flex independently up to its own limit.
    /// Supply world up expressed in model space and signed clearance in meters from a terrain probe.
    /// The foot and descendant model transforms are stale after a correction.
    /// </summary>
    public static bool LiftToe(Skeleton skeleton, Span<JointTransform> localPose, ReadOnlySpan<Matrix4x4> model,
        int foot, int toe, Vector3 up, float clearanceMeters, float maxPitchRadians,
        int tip = -1, float tipClearanceMeters = 0f, float maxToePitchRadians = 0f)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        ArgumentOutOfRangeException.ThrowIfNotFinite(clearanceMeters);
        ArgumentOutOfRangeException.ThrowIfNotInRange(maxPitchRadians, 0f, MathF.PI / 2);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonZero(up);
        ArgumentOutOfRangeException.ThrowIfNotFinite(tipClearanceMeters);
        ArgumentOutOfRangeException.ThrowIfNotInRange(maxToePitchRadians, 0f, MathF.PI / 2);
        if (clearanceMeters >= 0 && (tip < 0 || tipClearanceMeters >= 0))
            return false;

        up = Vector3.Normalize(up);
        var ankle = model[foot].Translation;
        var delta = ClearanceRotation(model[toe].Translation - ankle, up, clearanceMeters, maxPitchRadians);
        var changed = false;
        if (tip >= 0 && tipClearanceMeters < 0)
        {
            var reach = model[tip].Translation - ankle;
            var tipDelta = ClearanceRotation(reach, up, tipClearanceMeters, maxPitchRadians);
            if (tipDelta.W < delta.W)
                delta = tipDelta;
            var remaining = tipClearanceMeters + Vector3.Dot(Vector3.Transform(reach, delta) - reach, up);
            if (remaining < -1e-5f && maxToePitchRadians > 0)
            {
                // Express world up before the pending ankle rotation so both edits use the same model snapshot.
                var toeDelta = ClearanceRotation(model[tip].Translation - model[toe].Translation,
                    Vector3.Transform(up, Quaternion.Conjugate(delta)), remaining, maxToePitchRadians);
                if (toeDelta != Quaternion.Identity)
                {
                    PoseEdit.RotateInModelSpace(skeleton, localPose, model, toe, toeDelta);
                    changed = true;
                }
            }
        }
        if (delta == Quaternion.Identity)
            return changed;
        PoseEdit.RotateInModelSpace(skeleton, localPose, model, foot, delta);
        return true;
    }

    private static Quaternion ClearanceRotation(Vector3 lever, Vector3 up, float clearance, float limit)
    {
        if (clearance >= 0f)
            return Quaternion.Identity;
        var vertical = Vector3.Dot(lever, up);
        var horizontal = lever - vertical * up;
        var span = horizontal.Length();
        if (span < 1e-5f)
            return Quaternion.Identity;
        var pitch = MathF.Asin(Math.Clamp((vertical - clearance) / lever.Length(), -1f, 1f))
            - MathF.Atan2(vertical, span);
        return Quaternion.CreateFromAxisAngle(Vector3.Cross(horizontal / span, up), Math.Clamp(pitch, 0f, limit));
    }

    /// <summary>
    /// Applies pelvis vertical adjustment and two-bone leg IK in place on <paramref name="localPose"/>.
    /// Returns the applied pelvis vertical offset in model units (negative when lowering the hips).
    /// </summary>
    public static float SolveBiped(
        Skeleton skeleton,
        Span<JointTransform> localPose,
        Span<Matrix4x4> modelTransforms,
        int hipsJoint,
        in FootIkChain leftLeg,
        in FootIkGroundTarget leftTarget,
        in FootIkChain rightLeg,
        in FootIkGroundTarget rightTarget,
        float maxPelvisDropMeters = 0.35f)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if ((uint)hipsJoint >= (uint)skeleton.JointCount)
            throw new ArgumentOutOfRangeException(nameof(hipsJoint));

        SkeletonPose.ComputeModelTransforms(skeleton, localPose, modelTransforms);

        var leftCurrentY = modelTransforms[leftLeg.FootJoint].Translation.Y;
        var rightCurrentY = modelTransforms[rightLeg.FootJoint].Translation.Y;

        var leftDeltaY = leftTarget.HasGround && leftTarget.Weight > 0f
            ? (leftTarget.GroundYModelSpace + leftTarget.FootSoleHeightOffset - leftCurrentY) * leftTarget.Weight
            : 0f;
        var rightDeltaY = rightTarget.HasGround && rightTarget.Weight > 0f
            ? (rightTarget.GroundYModelSpace + rightTarget.FootSoleHeightOffset - rightCurrentY) * rightTarget.Weight
            : 0f;

        // Lower pelvis only enough for the lower foot to remain reachable without over-extending the leg.
        var pelvisOffset = MathF.Min(0f, MathF.Min(leftDeltaY, rightDeltaY));
        pelvisOffset = Math.Clamp(pelvisOffset, -MathF.Max(0f, maxPelvisDropMeters), 0f);

        if (MathF.Abs(pelvisOffset) > 1e-5f)
        {
            var parentIdx = skeleton.Parents[hipsJoint];
            var parentMatrix = parentIdx < 0 ? skeleton.GetRootParentTransform(hipsJoint) : modelTransforms[parentIdx];
            var localDelta = Matrix4x4.Invert(parentMatrix, out var invParent)
                ? Vector3.TransformNormal(new Vector3(0f, pelvisOffset, 0f), invParent)
                : new Vector3(0f, pelvisOffset, 0f);
            var hips = localPose[hipsJoint];
            localPose[hipsJoint] = hips with
            {
                Translation = hips.Translation + localDelta
            };
            SkeletonPose.ComputeModelTransforms(skeleton, localPose, modelTransforms);
        }

        SolveLeg(skeleton, localPose, modelTransforms, in leftLeg, in leftTarget);
        SolveLeg(skeleton, localPose, modelTransforms, in rightLeg, in rightTarget);

        return pelvisOffset;
    }

    private static void SolveLeg(
        Skeleton skeleton,
        Span<JointTransform> localPose,
        Span<Matrix4x4> modelTransforms,
        in FootIkChain leg,
        in FootIkGroundTarget target)
    {
        if (!target.HasGround || target.Weight <= 1e-4f)
            return;

        var currentFoot = modelTransforms[leg.FootJoint].Translation;
        var currentShin = modelTransforms[leg.ShinJoint].Translation;
        var horizontal = target.FootHorizontalModelSpace ?? new Vector2(currentFoot.X, currentFoot.Z);
        var desiredFoot = new Vector3(horizontal.X, target.GroundYModelSpace + target.FootSoleHeightOffset, horizontal.Y);
        var pole = currentShin + leg.KneePoleLocalOffset;

        TwoBoneIK.Solve(
            skeleton,
            localPose,
            modelTransforms,
            leg.ThighJoint,
            leg.ShinJoint,
            leg.FootJoint,
            desiredFoot,
            pole,
            Math.Clamp(target.Weight, 0f, 1f));

        if (float.IsFinite(target.GroundNormalModelSpace.X) &&
            float.IsFinite(target.GroundNormalModelSpace.Y) &&
            float.IsFinite(target.GroundNormalModelSpace.Z) &&
            target.GroundNormalModelSpace.LengthSquared() > 1e-6f)
        {
            var groundNormal = Vector3.Normalize(target.GroundNormalModelSpace);
            var dot = Math.Clamp(Vector3.Dot(Vector3.UnitY, groundNormal), -1f, 1f);
            if (dot < 0.999999f)
            {
                var axis = Vector3.Cross(Vector3.UnitY, groundNormal);
                if (axis.LengthSquared() > 1e-8f)
                {
                    var angle = MathF.Min(MathF.Acos(dot), MathF.PI * 0.25f) * Math.Clamp(target.Weight, 0f, 1f);
                    var tilt = Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), angle);
                    PoseEdit.RotateInModelSpace(skeleton, localPose, modelTransforms, leg.FootJoint, tilt);
                    SkeletonPose.ComputeModelTransforms(skeleton, localPose, modelTransforms);
                }
            }
        }
    }
}
