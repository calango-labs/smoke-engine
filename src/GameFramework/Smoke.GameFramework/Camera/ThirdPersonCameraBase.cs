using System.Numerics;

namespace Smoke.GameFramework.Camera;

/// <summary>Computed camera pose for a single frame.</summary>
public readonly record struct CameraPose(
    Vector3 Position,
    Vector3 Target,
    Vector3 Forward,
    float VerticalFovRadians);

/// <summary>
/// Extensible third-person orbit/spring-arm camera base class.
/// Games subclass and override only the framing or collision rules that differ
/// (<see cref="ComputePivot"/>, <see cref="ComputeLocalOffset"/>, <see cref="ComputeDesiredDistance"/>,
/// <see cref="ResolveCollisionDistance"/>, <see cref="ComputeVerticalFovRadians"/>).
/// </summary>
public class ThirdPersonCameraBase
{
    public float Yaw { get; set; }
    public float Pitch { get; set; } = 0.22f;
    public float Distance { get; set; } = 3.2f;

    public float MinPitch { get; set; } = -0.45f;
    public float MaxPitch { get; set; } = 0.95f;
    public float MinDistance { get; set; } = 1.5f;
    public float MaxDistance { get; set; } = 8.0f;

    public float MouseSensitivity { get; set; } = 1.0f;
    public bool InvertMouseY { get; set; }
    public float LookRadiansPerPixel { get; set; } = 0.0055f;
    public float DefaultVerticalFovRadians { get; set; } = MathF.PI / 3f;

    public void ApplyLookDelta(float deltaX, float deltaY)
    {
        if (!float.IsFinite(deltaX) || !float.IsFinite(deltaY))
            return;

        var yawStep = LookRadiansPerPixel * MouseSensitivity;
        var pitchStep = yawStep * (InvertMouseY ? -1f : 1f);
        Yaw -= deltaX * yawStep;
        Pitch = Math.Clamp(Pitch + deltaY * pitchStep, MinPitch, MaxPitch);
    }

    public void ApplyZoomDelta(float delta)
    {
        if (!float.IsFinite(delta))
            return;

        Distance = Math.Clamp(Distance + delta, MinDistance, MaxDistance);
    }

    protected void ApplyZoomScale(float scale) =>
        Distance = Math.Clamp(Distance * scale, MinDistance, MaxDistance);

    /// <summary>Computes a normalized orbit direction with positive pitch looking up.</summary>
    protected static Vector3 ComputeOrbitForward(float yaw, float pitch)
    {
        var cosPitch = MathF.Cos(pitch);
        return Vector3.Normalize(new Vector3(
            -MathF.Sin(yaw) * cosPitch,
            MathF.Sin(pitch),
            -MathF.Cos(yaw) * cosPitch));
    }

    /// <summary>Retracts immediately against an obstacle and damps extension as clearance returns.</summary>
    protected static float UpdateBoomReach(float currentReach, float clearReach, float extensionRate, float deltaSeconds) =>
        MathF.Min(clearReach, currentReach + (clearReach - currentReach) * (1f - MathF.Exp(-extensionRate * deltaSeconds)));

    /// <summary>Computes the camera pose around <paramref name="anchorPosition"/> without allocating.</summary>
    public CameraPose ComputePose(Vector3 anchorPosition)
    {
        var rotation = Quaternion.CreateFromYawPitchRoll(Yaw, Pitch, 0f);
        var forward = ComputeOrbitForward(Yaw, Pitch);
        var right = Vector3.Transform(Vector3.UnitX, rotation);
        var up = Vector3.Transform(Vector3.UnitY, rotation);

        var localOffset = ComputeLocalOffset();
        var pivot = ComputePivot(anchorPosition)
            + right * localOffset.X
            + up * localOffset.Y
            + forward * localOffset.Z;

        var desiredDistance = MathF.Max(0.01f, ComputeDesiredDistance());
        var desiredEye = pivot - forward * desiredDistance;
        var resolvedDistance = Math.Clamp(
            ResolveCollisionDistance(pivot, desiredEye, desiredDistance),
            0.01f,
            desiredDistance);

        var position = pivot - forward * resolvedDistance;
        return new CameraPose(position, pivot, forward, ComputeVerticalFovRadians());
    }

    protected virtual Vector3 ComputePivot(Vector3 anchorPosition) => anchorPosition + new Vector3(0f, 1.55f, 0f);

    /// <summary>Camera-local (Right, Up, Forward) offset added to the pivot (e.g. over-the-shoulder offset).</summary>
    protected virtual Vector3 ComputeLocalOffset() => Vector3.Zero;

    protected virtual float ComputeDesiredDistance() => Distance;

    protected virtual float ComputeVerticalFovRadians() => DefaultVerticalFovRadians;

    /// <summary>Override to clamp boom length against physics geometry (raycast/sphere sweep).</summary>
    protected virtual float ResolveCollisionDistance(Vector3 pivot, Vector3 desiredEye, float desiredDistance) => desiredDistance;
}
