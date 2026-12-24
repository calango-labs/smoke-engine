using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Animation;

/// <summary>
/// Aim IK over a bone chain, in the manner of Final IK's AimIK: after the animation pose, the chain turns so an aim
/// axis carried by an end joint (a weapon's barrel, held by the hand) points at a target. Each iteration walks the
/// chain from its root (CCD) and turns every bone by its share of the remaining error, so the lower spine takes a
/// little and the chest finishes the turn. The pose keeps its animated character; only the aim converges.
/// </summary>
/// <remarks>Positions and directions are in model space. Allocation-free after construction.</remarks>
public sealed class AimChainSolver
{
    private readonly Skeleton _skeleton;
    private readonly int[] _chain;
    private readonly float[] _shares;
    private readonly Quaternion[] _animated;

    /// <param name="skeleton">The skeleton the poses use.</param>
    /// <param name="chain">Bones turned by the solver, from the root of the chain toward the aim joint.</param>
    /// <param name="shares">Share of the remaining error each bone removes per iteration, in (0, 1].</param>
    /// <param name="iterations">Passes over the chain.</param>
    /// <param name="maxAngleRadians">Largest correction applied in one solve; larger errors are only partly corrected.</param>
    public AimChainSolver(Skeleton skeleton, ReadOnlySpan<int> chain, ReadOnlySpan<float> shares, int iterations = 3,
        float maxAngleRadians = 1.2f)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (chain.IsEmpty || shares.Length != chain.Length)
            throw new ArgumentException("Expected a non-empty chain with one share per bone.", nameof(shares));
        foreach (var joint in chain)
        {
            if ((uint)joint >= (uint)skeleton.JointCount)
                throw new ArgumentOutOfRangeException(nameof(chain));
        }
        foreach (var share in shares)
        {
            if (!float.IsFinite(share) || share is <= 0f or > 1f)
                throw new ArgumentOutOfRangeException(nameof(shares));
        }
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(iterations);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxAngleRadians);

        _skeleton = skeleton;
        _chain = chain.ToArray();
        _shares = shares.ToArray();
        _animated = new Quaternion[_chain.Length];
        Iterations = iterations;
        MaxAngleRadians = maxAngleRadians;
    }

    public int Iterations { get; }
    public float MaxAngleRadians { get; }

    /// <summary>Angle between the aim axis and the direction to <paramref name="target"/> for the pose in <paramref name="model"/>.</summary>
    public static float AimError(ReadOnlySpan<Matrix4x4> model, int aimJoint, Vector3 originLocal, Vector3 behindLocal, Vector3 target)
    {
        var origin = Vector3.Transform(originLocal, model[aimJoint]);
        var behind = Vector3.Transform(behindLocal, model[aimJoint]);
        var axis = origin - behind;
        var toTarget = target - origin;
        if (axis.LengthSquared() < 1e-10f || toTarget.LengthSquared() < 1e-10f)
            return 0f;
        return MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(axis), Vector3.Normalize(toTarget)), -1f, 1f));
    }

    /// <summary>
    /// Turns the chain in <paramref name="pose"/> so the axis from <paramref name="behindLocal"/> to
    /// <paramref name="originLocal"/> (points in <paramref name="aimJoint"/>'s space, e.g. ejection port and muzzle)
    /// points at <paramref name="target"/>. Returns the remaining error in radians.
    /// </summary>
    /// <param name="model">Scratch for model transforms, one per joint; holds the solved pose's transforms on return.</param>
    /// <param name="weight">Blend between the animated chain (0) and the solved chain (1), typically the aim pose weight.</param>
    public float Solve(Span<JointTransform> pose, Span<Matrix4x4> model, int aimJoint, Vector3 originLocal, Vector3 behindLocal,
        Vector3 target, float weight)
    {
        if (pose.Length != _skeleton.JointCount || model.Length < _skeleton.JointCount)
            throw new ArgumentException("Pose and scratch must match the skeleton.");
        if ((uint)aimJoint >= (uint)_skeleton.JointCount)
            throw new ArgumentOutOfRangeException(nameof(aimJoint));
        ArgumentOutOfRangeException.ThrowIfNotNormalized(weight);

        SkeletonPose.ComputeModelTransforms(_skeleton, pose, model);
        if (weight <= 0f)
            return AimError(model, aimJoint, originLocal, behindLocal, target);

        for (var i = 0; i < _chain.Length; i++)
            _animated[i] = pose[_chain[i]].Rotation;

        var budget = MaxAngleRadians;
        var parents = _skeleton.Parents;
        for (var iteration = 0; iteration < Iterations && budget > 1e-5f; iteration++)
        {
            for (var i = 0; i < _chain.Length && budget > 1e-5f; i++)
            {
                var origin = Vector3.Transform(originLocal, model[aimJoint]);
                var behind = Vector3.Transform(behindLocal, model[aimJoint]);
                var axis = origin - behind;
                var toTarget = target - origin;
                if (axis.LengthSquared() < 1e-10f || toTarget.LengthSquared() < 1e-10f)
                    return 0f;

                var turn = FromTo(Vector3.Normalize(axis), Vector3.Normalize(toTarget));
                var angle = 2f * MathF.Acos(Math.Clamp(MathF.Abs(turn.W), 0f, 1f));
                var share = MathF.Min(_shares[i], budget / MathF.Max(angle, 1e-6f));
                if (angle * share < 1e-6f)
                    continue;
                budget -= angle * share;

                var step = Quaternion.Slerp(Quaternion.Identity, turn, share);
                var joint = _chain[i];
                var parent = parents[joint];
                var parentRotation = parent >= 0 ? Rotation(model[parent]) : Quaternion.Identity;
                var local = Quaternion.Inverse(parentRotation) * step * parentRotation;
                pose[joint] = pose[joint] with { Rotation = Quaternion.Normalize(local * pose[joint].Rotation) };
                SkeletonPose.ComputeModelTransforms(_skeleton, pose, model);
            }
        }

        if (weight < 1f)
        {
            for (var i = 0; i < _chain.Length; i++)
            {
                var joint = _chain[i];
                pose[joint] = pose[joint] with { Rotation = Quaternion.Normalize(Quaternion.Slerp(_animated[i], pose[joint].Rotation, weight)) };
            }
            SkeletonPose.ComputeModelTransforms(_skeleton, pose, model);
        }

        return AimError(model, aimJoint, originLocal, behindLocal, target);
    }

    private static Quaternion FromTo(Vector3 from, Vector3 to)
    {
        var dot = Vector3.Dot(from, to);
        if (dot > 0.999999f)
            return Quaternion.Identity;
        if (dot < -0.999999f)
        {
            var orthogonal = MathF.Abs(from.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(from, orthogonal)), MathF.PI);
        }
        var cross = Vector3.Cross(from, to);
        return Quaternion.Normalize(new Quaternion(cross, 1f + dot));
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
