using Smoke.Hosting;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Camera;

/// <summary>Follows a scene entity with a fixed yaw, pitch and distance.</summary>
public sealed class FollowCameraController : ThirdPersonCameraBase
{
    private Entity? _target;
    /// <summary>A world-space offset from the target to the point the camera looks at.</summary>
    public Vector3 TargetOffset { get; set; }

    /// <summary>Creates a camera 7 units from its target, looking slightly down.</summary>
    public FollowCameraController()
    {
        Pitch = -.35f;
        Distance = 7;
    }

    /// <summary>Sets the entity to follow. The camera tracks it without smoothing. Until then, it follows the world origin.</summary>
    public void Follow(Entity target) => _target = target;
    protected override Vector3 ComputePivot(Vector3 anchorPosition) => anchorPosition + TargetOffset;

    /// <summary>Computes the camera for the current target position, with near and far planes at 0.1 and 500 units.</summary>
    public Camera3D GetCamera()
    {
        var pose = ComputePose(_target?.Position ?? Vector3.Zero);
        return new Camera3D(pose.Position, pose.Target, Vector3.UnitY, pose.VerticalFovRadians, .1f, 500);
    }
}
