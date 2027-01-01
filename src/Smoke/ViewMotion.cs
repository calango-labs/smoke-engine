using Smoke.Mathematics;
using System.Numerics;

namespace Smoke;

/// <summary>Blends the view camera across the last fixed step, like the scene.</summary>
internal struct ViewMotion
{
    private Camera3D _start;
    private Camera3D _end;
    private bool _blending;
    private bool _cut;

    public void BeginStep(in Camera3D camera)
    {
        _start = camera;
        _blending = false;
        _cut = false;
    }

    public void EndSteps(in Camera3D camera)
    {
        _end = camera;
        _blending = !_cut && _start != _end;
    }

    public void Cut()
    {
        _blending = false;
        _cut = true;
    }

    public readonly Camera3D Blend(in Camera3D current, float alpha)
    {
        if (!_blending || alpha >= 1f)
            return current;
        // Changes made since the step ended, such as mouse look, are added in full so they show without delay.
        var up = Vector3.Lerp(_start.Up, _end.Up, alpha) + (current.Up - _end.Up);
        return current with
        {
            Eye = Vector3.Lerp(_start.Eye, _end.Eye, alpha) + (current.Eye - _end.Eye),
            Target = Vector3.Lerp(_start.Target, _end.Target, alpha) + (current.Target - _end.Target),
            Up = up.LengthSquared() > 1e-6f ? Vector3.Normalize(up) : current.Up,
            VerticalFovRadians = float.Lerp(_start.VerticalFovRadians, _end.VerticalFovRadians, alpha)
                + (current.VerticalFovRadians - _end.VerticalFovRadians)
        };
    }
}
