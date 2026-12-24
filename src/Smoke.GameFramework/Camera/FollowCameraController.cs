using Smoke.Hosting;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Camera;

/// <summary>Follows a scene entity with a fixed yaw, pitch and distance.</summary>
public sealed class FollowCameraController : ThirdPersonCameraBase
{
    private Entity? _target;
    public Vector3 TargetOffset { get; set; }

    public FollowCameraController()
    {
        Pitch = -.35f;
        Distance = 7;
    }

    public void Follow(Entity target) => _target = target;
    protected override Vector3 ComputePivot(Vector3 anchorPosition) => anchorPosition + TargetOffset;

    public Camera3D GetCamera()
    {
        var pose = ComputePose(_target?.Position ?? Vector3.Zero);
        return new Camera3D(pose.Position, pose.Target, Vector3.UnitY, pose.VerticalFovRadians, .1f, 500);
    }
}
