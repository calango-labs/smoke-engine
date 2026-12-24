using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Characters;

/// <summary>
/// Drawn lean of a two-wheeler whose physics chassis stays upright: the bank that balances the turn it is making
/// (tan φ = v·ω / g), followed by a critically damped spring so it rolls into and out of corners, or the tilt onto
/// its side stand while parked. Positive angles lower the right side (a rotation about the forward axis, -Z).
/// </summary>
public struct TwoWheelLean
{
    /// <summary>Current drawn lean in radians; positive leans right.</summary>
    public float Angle { get; private set; }

    private float _velocity;

    /// <summary>
    /// Bank angle that balances a turn at <paramref name="forwardSpeed"/> (m/s along the nose) and
    /// <paramref name="yawRate"/> (rad/s about +Y, positive turning left), limited to ±<paramref name="maxLeanRadians"/>.
    /// </summary>
    public static float BalanceAngle(float forwardSpeed, float yawRate, float gravity, float maxLeanRadians)
    {
        if (!float.IsFinite(forwardSpeed) || !float.IsFinite(yawRate) || !float.IsFinite(gravity) || gravity <= 0f)
            return 0f;
        var limit = float.IsFinite(maxLeanRadians) ? MathF.Abs(maxLeanRadians) : 0f;
        // A right turn (negative yaw rate) moving forward leans right (positive).
        return Math.Clamp(MathF.Atan(-forwardSpeed * yawRate / gravity), -limit, limit);
    }

    /// <summary>Moves <see cref="Angle"/> toward <paramref name="targetRadians"/> over about <paramref name="smoothSeconds"/>.</summary>
    public void Step(float targetRadians, float smoothSeconds, float deltaSeconds)
    {
        if (!float.IsFinite(targetRadians) || !float.IsFinite(deltaSeconds) || deltaSeconds <= 0f)
            return;
        var angle = Angle;
        SpringDamper.StepCriticallyDamped(ref angle, ref _velocity, targetRadians, MathF.Max(smoothSeconds, 1e-3f), deltaSeconds);
        Angle = angle;
    }

    /// <summary>Sets the lean at once (spawn, load), with no roll rate.</summary>
    public void Snap(float angleRadians)
    {
        Angle = float.IsFinite(angleRadians) ? angleRadians : 0f;
        _velocity = 0f;
    }

    /// <summary>
    /// The chassis pose drawn with <paramref name="leanRadians"/> applied about the line where the tyres meet the
    /// ground (<paramref name="groundLocalY"/> below the chassis origin, in its frame), so the wheels stay planted.
    /// </summary>
    public static (Vector3 Position, Quaternion Orientation) Apply(
        Vector3 position, Quaternion orientation, float leanRadians, float groundLocalY)
    {
        var lean = Quaternion.CreateFromAxisAngle(-Vector3.UnitZ, leanRadians);
        var pivot = new Vector3(0f, groundLocalY, 0f);
        var leaned = Quaternion.Normalize(orientation * lean);
        // Keep the pivot fixed in the world: origin = pivotWorld - leaned * pivot.
        var pivotWorld = position + Vector3.Transform(pivot, orientation);
        return (pivotWorld - Vector3.Transform(pivot, leaned), leaned);
    }
}
