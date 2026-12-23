using Smoke.Extensions;
using System.Numerics;

namespace Smoke.GameFramework.Camera;

/// <summary>
/// Smoothly blends from a captured starting <see cref="CameraPose"/> toward a live target pose
/// using smoothstep easing, spherical direction interpolation, and zero allocations.
/// </summary>
public struct CameraPoseBlender
{
    private CameraPose _from;
    private float _elapsed;
    private float _duration;
    private bool _active;

    /// <summary>True while a transition is still in progress.</summary>
    public readonly bool IsBlending => _active;

    /// <summary>Normalized linear blend progress in [0, 1].</summary>
    public readonly float Progress => _active && _duration > 0f ? Math.Clamp(_elapsed / _duration, 0f, 1f) : 1f;

    /// <summary>Begins blending from <paramref name="from"/> over <paramref name="durationSeconds"/>.</summary>
    public void StartBlend(CameraPose from, float durationSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(from.Position);
        ArgumentOutOfRangeException.ThrowIfNotFinite(from.Target);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonZero(from.Forward);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(from.VerticalFovRadians);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(durationSeconds);

        if (durationSeconds <= 0f)
        {
            _active = false;
            _elapsed = 0f;
            _duration = 0f;
            return;
        }

        _from = new CameraPose(
            from.Position,
            from.Target,
            Vector3.Normalize(from.Forward),
            from.VerticalFovRadians);
        _elapsed = 0f;
        _duration = durationSeconds;
        _active = true;
    }

    /// <summary>Cancels any active transition so subsequent steps return the target pose directly.</summary>
    public void Cancel()
    {
        _active = false;
        _elapsed = 0f;
        _duration = 0f;
    }

    /// <summary>Advances the transition by <paramref name="dt"/> seconds and returns the blended pose toward <paramref name="target"/>.</summary>
    public CameraPose Step(float dt, CameraPose target)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(dt);
        ArgumentOutOfRangeException.ThrowIfNotFinite(target.Position);
        ArgumentOutOfRangeException.ThrowIfNotFinite(target.Target);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonZero(target.Forward);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(target.VerticalFovRadians);

        var normalizedTargetForward = Vector3.Normalize(target.Forward);
        if (!_active)
            return new CameraPose(target.Position, target.Target, normalizedTargetForward, target.VerticalFovRadians);

        _elapsed += dt;
        if (_elapsed >= _duration)
        {
            _active = false;
            _elapsed = _duration;
            return new CameraPose(target.Position, target.Target, normalizedTargetForward, target.VerticalFovRadians);
        }

        var t = Math.Clamp(_elapsed / _duration, 0f, 1f);
        var eased = t * t * (3f - 2f * t);

        var pos = Vector3.Lerp(_from.Position, target.Position, eased);
        var tgt = Vector3.Lerp(_from.Target, target.Target, eased);
        var fwd = SlerpDirection(_from.Forward, normalizedTargetForward, eased);
        var fov = float.Lerp(_from.VerticalFovRadians, target.VerticalFovRadians, eased);
        return new CameraPose(pos, tgt, fwd, fov);
    }

    private static Vector3 SlerpDirection(Vector3 a, Vector3 b, float t)
    {
        var dot = Math.Clamp(Vector3.Dot(a, b), -1f, 1f);
        if (dot > 0.9995f)
            return Vector3.Normalize(Vector3.Lerp(a, b, t));

        if (dot < -0.9995f)
        {
            var refAxis = MathF.Abs(a.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            var ortho = Vector3.Normalize(Vector3.Cross(refAxis, a));
            var (sin, cos) = MathF.SinCos(MathF.PI * t);
            return a * cos + ortho * sin;
        }

        var theta = MathF.Acos(dot) * t;
        var relative = Vector3.Normalize(b - a * dot);
        var (s, c) = MathF.SinCos(theta);
        return a * c + relative * s;
    }
}
