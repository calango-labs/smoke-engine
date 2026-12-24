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
}
