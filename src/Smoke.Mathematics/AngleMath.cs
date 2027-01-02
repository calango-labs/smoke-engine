using System.Numerics;

namespace Smoke.Mathematics;

/// <summary>Portable radian angle helpers for yaw, camera orbit, and steering.</summary>
public static class AngleMath
{
    /// <summary>Wraps a finite angle in radians into [-π, π].</summary>
    public static float WrapAngle(float angle)
    {
        if (!float.IsFinite(angle))
            throw new ArgumentOutOfRangeException(nameof(angle), "Angle must be finite.");
        angle %= MathF.Tau;
        if (angle > MathF.PI)
            angle -= MathF.Tau;
        else if (angle < -MathF.PI)
            angle += MathF.Tau;
        return angle;
    }

    /// <summary>Advances <paramref name="current"/> toward <paramref name="target"/> along the shorter arc by at most <paramref name="maxDelta"/>.</summary>
    public static float TurnToward(float current, float target, float maxDelta)
    {
        if (!float.IsFinite(maxDelta) || maxDelta < 0f)
            throw new ArgumentOutOfRangeException(nameof(maxDelta), "Maximum turn delta must be finite and non-negative.");
        var delta = WrapAngle(target - current);
        return MathF.Abs(delta) <= maxDelta
            ? WrapAngle(target)
            : WrapAngle(current + MathF.CopySign(maxDelta, delta));
    }

    /// <summary>Turns a direction toward another along the shorter arc by at most <paramref name="maxDelta"/> radians.</summary>
    /// <returns>A unit direction. A zero <paramref name="target"/> keeps the current direction, and a zero <paramref name="current"/> takes the target at once.</returns>
    public static Vector2 TurnToward(Vector2 current, Vector2 target, float maxDelta)
    {
        if (!float.IsFinite(maxDelta) || maxDelta < 0f)
            throw new ArgumentOutOfRangeException(nameof(maxDelta), "Maximum turn delta must be finite and non-negative.");
        if (target == Vector2.Zero)
            return current == Vector2.Zero ? current : Vector2.Normalize(current);
        target = Vector2.Normalize(target);
        if (current == Vector2.Zero)
            return target;
        current = Vector2.Normalize(current);
        var angle = MathF.Atan2(current.X * target.Y - current.Y * target.X, Vector2.Dot(current, target));
        if (MathF.Abs(angle) <= maxDelta)
            return target;
        var (sin, cos) = MathF.SinCos(MathF.CopySign(maxDelta, angle));
        return new(current.X * cos - current.Y * sin, current.X * sin + current.Y * cos);
    }

    /// <summary>Turns a direction toward another along the shorter arc by at most <paramref name="maxDelta"/> radians. Opposite directions turn around +Y.</summary>
    /// <returns>A unit direction. A zero <paramref name="target"/> keeps the current direction, and a zero <paramref name="current"/> takes the target at once.</returns>
    public static Vector3 TurnToward(Vector3 current, Vector3 target, float maxDelta)
    {
        if (!float.IsFinite(maxDelta) || maxDelta < 0f)
            throw new ArgumentOutOfRangeException(nameof(maxDelta), "Maximum turn delta must be finite and non-negative.");
        if (target == Vector3.Zero)
            return current == Vector3.Zero ? current : Vector3.Normalize(current);
        target = Vector3.Normalize(target);
        if (current == Vector3.Zero)
            return target;
        current = Vector3.Normalize(current);
        var axis = Vector3.Cross(current, target);
        var sine = axis.Length();
        if (MathF.Atan2(sine, Vector3.Dot(current, target)) <= maxDelta)
            return target;
        if (sine < 1e-4f)
        {
            // Nearly opposite, so the axis is free. Keep the part of +Y at a right angle to the direction.
            axis = Vector3.UnitY - current * current.Y;
            if (axis.LengthSquared() < 1e-6f)
                axis = Vector3.UnitX - current * current.X;
        }
        return Vector3.Normalize(Vector3.Transform(current, Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), maxDelta)));
    }
}
