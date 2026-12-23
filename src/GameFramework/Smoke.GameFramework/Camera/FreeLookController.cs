using Smoke.Mathematics;

namespace Smoke.GameFramework.Camera;

/// <summary>Orbits independently of the movement yaw and eases back when released.</summary>
public sealed class FreeLookController(ThirdPersonCameraBase camera)
{
    private const float MaxYawRadians = 2.6f;
    private const float ReturnSharpness = 10f;
    private bool _active;
    private bool _returning;
    private float _anchorYaw;

    /// <summary>Yaw that steers movement and facing: the camera yaw, or the anchor while free look holds it.</summary>
    public float MovementYaw => _active || _returning ? _anchorYaw : camera.Yaw;

    /// <summary>Starts or ends free look from the caller's resolved command.</summary>
    public void Update(bool held)
    {
        if (held && !_active && !_returning)
            _anchorYaw = camera.Yaw;
        if (!held && _active)
            _returning = true;
        if (held)
            _returning = false;
        _active = held;
    }

    /// <summary>Limits the camera's swing while held and eases it back behind the character after release.</summary>
    public void UpdateCamera(float renderDt)
    {
        var offset = AngleMath.WrapAngle(camera.Yaw - _anchorYaw);
        if (_active)
        {
            if (MathF.Abs(offset) > MaxYawRadians)
                camera.Yaw = _anchorYaw + MathF.CopySign(MaxYawRadians, offset);
            return;
        }
        if (!_returning)
            return;
        var blend = 1f - MathF.Exp(-ReturnSharpness * MathF.Max(renderDt, 0f));
        offset *= 1f - blend;
        if (MathF.Abs(offset) < 0.002f)
        {
            offset = 0f;
            _returning = false;
        }
        camera.Yaw = _anchorYaw + offset;
    }
}
