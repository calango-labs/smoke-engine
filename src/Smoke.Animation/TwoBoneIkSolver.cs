using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Animation;

/// <summary>Input description for analytical 3D Two-Bone IK (e.g. support hand to <c>Socket_Grip_Support</c>).</summary>
public readonly struct TwoBoneIkTarget
{
    public TwoBoneIkTarget(
        Vector3 rootPosition,
        Vector3 targetPosition,
        Vector3 poleVector,
        float upperBoneLength,
        float lowerBoneLength)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(rootPosition);
        ArgumentOutOfRangeException.ThrowIfNotFinite(targetPosition);
        ArgumentOutOfRangeException.ThrowIfNotFinite(poleVector);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(upperBoneLength);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(lowerBoneLength);

        RootPosition = rootPosition;
        TargetPosition = targetPosition;
        PoleVector = poleVector;
        UpperBoneLength = upperBoneLength;
        LowerBoneLength = lowerBoneLength;
    }

    public Vector3 RootPosition { get; }
    public Vector3 TargetPosition { get; }
    public Vector3 PoleVector { get; }
    public float UpperBoneLength { get; }
    public float LowerBoneLength { get; }
}

/// <summary>Solved joint position, clamped effector position, and bone orientations (+Z aim convention).</summary>
public readonly struct TwoBoneIkSolution
{
    public TwoBoneIkSolution(
        Vector3 jointPosition,
        Vector3 effectorPosition,
        Quaternion upperRotation,
        Quaternion lowerRotation,
        bool targetReached)
    {
        JointPosition = jointPosition;
        EffectorPosition = effectorPosition;
        UpperRotation = upperRotation;
        LowerRotation = lowerRotation;
        TargetReached = targetReached;
    }

    public Vector3 JointPosition { get; }
    public Vector3 EffectorPosition { get; }
    public Quaternion UpperRotation { get; }
    public Quaternion LowerRotation { get; }
    public bool TargetReached { get; }
}

/// <summary>Allocation-free analytical 3D Two-Bone IK solver for runtime effector placement.</summary>
public static class TwoBoneIkSolver
{
    /// <summary>Reachable distances excluding fully folded and straight singularities.</summary>
    public static (float Min, float Max) ReachLimits(float upper, float lower)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(upper);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(lower);
        var margin = MathF.Min(1e-4f, MathF.Min(upper, lower) * 0.5f);
        return (MathF.Abs(upper - lower) + margin, upper + lower - margin);
    }

    public static TwoBoneIkSolution Solve(in TwoBoneIkTarget target)
    {
        var l1 = target.UpperBoneLength;
        var l2 = target.LowerBoneLength;
        var toTarget = target.TargetPosition - target.RootPosition;
        var rawDistance = toTarget.Length();

        var (minReach, maxReach) = ReachLimits(l1, l2);
        var reached = rawDistance >= minReach && rawDistance <= maxReach;
        var clampedDistance = Math.Clamp(rawDistance, minReach, maxReach);

        var dir = rawDistance > 1e-6f ? toTarget / rawDistance : Vector3.UnitZ;
        var orthoPole = target.PoleVector - dir * Vector3.Dot(target.PoleVector, dir);
        if (orthoPole.LengthSquared() < 1e-8f)
        {
            var fallbackAxis = MathF.Abs(dir.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            orthoPole = Vector3.Cross(fallbackAxis, dir);
        }

        var bendDir = Vector3.Normalize(orthoPole);
        var jointPosition = TwoBoneIK.SolveJointPosition(target.RootPosition, dir, bendDir, l1, l2, clampedDistance);
        var effectorPosition = target.RootPosition + dir * clampedDistance;

        var upperDir = Vector3.Normalize(jointPosition - target.RootPosition);
        var lowerDir = Vector3.Normalize(effectorPosition - jointPosition);

        return new TwoBoneIkSolution(
            jointPosition,
            effectorPosition,
            FromToRotation(Vector3.UnitZ, upperDir),
            FromToRotation(Vector3.UnitZ, lowerDir),
            reached);
    }

    private static Quaternion FromToRotation(Vector3 from, Vector3 to)
    {
        var dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        if (dot > 0.99999f)
            return Quaternion.Identity;
        if (dot < -0.99999f)
        {
            var axis = Vector3.Cross(Vector3.UnitX, from);
            if (axis.LengthSquared() < 1e-6f)
                axis = Vector3.Cross(Vector3.UnitY, from);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.PI);
        }

        var cross = Vector3.Cross(from, to);
        var q = new Quaternion(cross.X, cross.Y, cross.Z, 1f + dot);
        return Quaternion.Normalize(q);
    }
}
