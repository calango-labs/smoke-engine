using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Mathematics;

/// <summary>Result of testing an obstacle against the camera-to-character sightline corridor.</summary>
public enum CameraOcclusionHit
{
    None = 0,
    Blocking = 1,
    InsideCamera = 2
}

/// <summary>
/// Tapered 3D view corridor from the camera eye to a character's vertical span, used to detect and hide foliage or
/// props obstructing the camera's view of the character.
/// </summary>
public readonly struct CameraSightline
{
    private readonly Vector3 _forward;
    private readonly Vector3 _right;
    private readonly Vector3 _up;
    private readonly float _forwardHorizontal;
    private readonly float _rightHorizontal;
    private readonly float _upHorizontal;
    private readonly float _uLow;
    private readonly float _uHigh;
    private readonly bool _valid;

    public CameraSightline(Vector3 eye, Vector3 targetBottom, Vector3 targetTop, float targetRadius, float cameraClearance)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(eye);
        ArgumentOutOfRangeException.ThrowIfNotFinite(targetBottom);
        ArgumentOutOfRangeException.ThrowIfNotFinite(targetTop);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(targetRadius);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(cameraClearance);

        Eye = eye;
        TargetBottom = targetBottom;
        TargetTop = targetTop;
        TargetRadius = targetRadius;
        CameraClearance = cameraClearance;

        var targetCenter = (targetBottom + targetTop) * 0.5f;
        var toTarget = targetCenter - eye;
        Distance = toTarget.Length();
        if (Distance < 1e-4f)
        {
            _valid = false;
            return;
        }

        _valid = true;
        _forward = toTarget / Distance;
        var referenceUp = MathF.Abs(Vector3.Dot(_forward, Vector3.UnitY)) > 0.995f ? Vector3.UnitZ : Vector3.UnitY;
        _right = Vector3.Normalize(Vector3.Cross(_forward, referenceUp));
        _up = Vector3.Cross(_right, _forward);

        _forwardHorizontal = MathF.Sqrt(_forward.X * _forward.X + _forward.Z * _forward.Z);
        _rightHorizontal = MathF.Sqrt(_right.X * _right.X + _right.Z * _right.Z);
        _upHorizontal = MathF.Sqrt(_up.X * _up.X + _up.Z * _up.Z);

        var u0 = Vector3.Dot(targetBottom - eye, _up);
        var u1 = Vector3.Dot(targetTop - eye, _up);
        _uLow = MathF.Min(u0, u1) - 0.15f;
        _uHigh = MathF.Max(u0, u1) + 0.15f;
    }

    public Vector3 Eye { get; }
    public Vector3 TargetBottom { get; }
    public Vector3 TargetTop { get; }
    public float Distance { get; }
    public float TargetRadius { get; }
    public float CameraClearance { get; }

    /// <summary>Tests an upright cylinder against the camera-to-character sightline corridor.</summary>
    public CameraOcclusionHit TestVerticalCylinder(Vector3 baseCenter, float height, float radius, float padding = 0f) =>
        TestVerticalFrustum(baseCenter, height, radius, radius, padding);

    /// <summary>
    /// Tests a vertical frustum (with circular horizontal cross-sections from <paramref name="bottomRadius"/> at
    /// <paramref name="baseCenter"/>.Y to <paramref name="topRadius"/> at <paramref name="baseCenter"/>.Y +
    /// <paramref name="height"/>) against the camera-to-character sightline corridor.
    /// </summary>
    public CameraOcclusionHit TestVerticalFrustum(Vector3 baseCenter, float height, float bottomRadius, float topRadius,
        float padding = 0f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(baseCenter);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(height);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(bottomRadius);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(topRadius);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(padding);

        if (!_valid || height <= 0f)
            return CameraOcclusionHit.None;

        var clearance = CameraClearance + padding;
        var clampedY = Math.Clamp(Eye.Y, baseCenter.Y, baseCenter.Y + height);
        var dy = MathF.Abs(Eye.Y - clampedY);
        if (dy <= clearance)
        {
            var tEye = (clampedY - baseCenter.Y) / height;
            var rEye = bottomRadius + (topRadius - bottomRadius) * tEye + clearance;
            var dxEye = Eye.X - baseCenter.X;
            var dzEye = Eye.Z - baseCenter.Z;
            if (dxEye * dxEye + dzEye * dzEye <= rEye * rEye)
                return CameraOcclusionHit.InsideCamera;
        }

        var rel = baseCenter - Eye;
        var z0 = Vector3.Dot(rel, _forward);
        var dz = _forward.Y * height;
        var x0 = Vector3.Dot(rel, _right);
        var dx = _right.Y * height;
        var u0 = Vector3.Dot(rel, _up);
        var du = _up.Y * height;
        var r0 = bottomRadius;
        var dr = topRadius - bottomRadius;
        var rMax = MathF.Max(bottomRadius, topRadius);

        var frontLimit = MathF.Max(0.10f, Distance - 0.10f);
        var zMin = MathF.Min(z0, z0 + dz) - rMax * _forwardHorizontal;
        var zMax = MathF.Max(z0, z0 + dz) + rMax * _forwardHorizontal;
        if (zMax <= 0.05f || zMin >= frontLimit)
            return CameraOcclusionHit.None;

        var lo = 0f;
        var hi = 1f;

        if (!ClipLinear(dz + dr * _forwardHorizontal, z0 + r0 * _forwardHorizontal - 0.05f, ref lo, ref hi))
            return CameraOcclusionHit.None;
        if (!ClipLinear(-dz + dr * _forwardHorizontal, frontLimit - z0 + r0 * _forwardHorizontal, ref lo, ref hi))
            return CameraOcclusionHit.None;

        var kw = (TargetRadius - CameraClearance) / Distance;
        var latBase = CameraClearance + padding;
        if (!ClipLinear(dr * _rightHorizontal + kw * dz - dx, r0 * _rightHorizontal + latBase + kw * z0 - x0, ref lo, ref hi))
            return CameraOcclusionHit.None;
        if (!ClipLinear(dr * _rightHorizontal + kw * dz + dx, r0 * _rightHorizontal + latBase + kw * z0 + x0, ref lo, ref hi))
            return CameraOcclusionHit.None;

        var kMin = (_uLow + CameraClearance) / Distance;
        var kMax = (_uHigh - CameraClearance) / Distance;
        if (!ClipLinear(du + dr * _upHorizontal - kMin * dz, u0 + r0 * _upHorizontal + CameraClearance + padding - kMin * z0, ref lo, ref hi))
            return CameraOcclusionHit.None;
        if (!ClipLinear(kMax * dz - du + dr * _upHorizontal, CameraClearance + padding + kMax * z0 - u0 + r0 * _upHorizontal, ref lo, ref hi))
            return CameraOcclusionHit.None;

        return CameraOcclusionHit.Blocking;
    }

    private static bool ClipLinear(float a, float b, ref float lo, ref float hi)
    {
        if (MathF.Abs(a) <= 1e-7f)
            return b >= 0f;
        if (a > 0f)
            lo = MathF.Max(lo, -b / a);
        else
            hi = MathF.Min(hi, -b / a);
        return lo <= hi;
    }
}
