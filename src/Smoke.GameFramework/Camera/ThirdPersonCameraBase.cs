using System.Numerics;

namespace Smoke.Camera;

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
/// <see cref="ResolveCollisionDistance"/>, <see cref="ComputeVerticalFovRadians"/>, <see cref="ComputeLookSensitivityScale"/>).
/// </summary>
public class ThirdPersonCameraBase
{
    /// <summary>Horizontal angle in radians. Zero looks toward -Z, and positive values turn left.</summary>
    public float Yaw { get; set; }
    /// <summary>Vertical angle in radians. Positive values look up. Setting it directly skips the pitch limits.</summary>
    public float Pitch { get; set; } = 0.22f;
    /// <summary>Desired distance from the pivot in world units. Setting it directly skips the distance limits.</summary>
    public float Distance { get; set; } = 3.2f;

    /// <summary>Lowest pitch in radians that <see cref="ApplyLookDelta"/> can reach.</summary>
    public float MinPitch { get; set; } = -0.45f;
    /// <summary>Highest pitch in radians that <see cref="ApplyLookDelta"/> can reach.</summary>
    public float MaxPitch { get; set; } = 0.95f;
    /// <summary>Shortest distance that zoom input can reach.</summary>
    public float MinDistance { get; set; } = 1.5f;
    /// <summary>Longest distance that zoom input can reach.</summary>
    public float MaxDistance { get; set; } = 8.0f;

    /// <summary>User-facing multiplier for <see cref="LookRadiansPerPixel"/>.</summary>
    public float MouseSensitivity { get; set; } = 1.0f;
    /// <summary>Whether to reverse vertical look input.</summary>
    public bool InvertMouseY { get; set; }
    /// <summary>Rotation in radians for one unit of look input, before <see cref="MouseSensitivity"/>.</summary>
    public float LookRadiansPerPixel { get; set; } = 0.0055f;
    /// <summary>Vertical field of view in radians, unless <see cref="ComputeVerticalFovRadians"/> is overridden.</summary>
    public float DefaultVerticalFovRadians { get; set; } = MathF.PI / 3f;

    /// <summary>Rotates the camera from pointer or stick input and clamps the pitch. Ignores input that is not finite.</summary>
    /// <param name="deltaX">Horizontal input in pixels. Positive values turn right.</param>
    /// <param name="deltaY">Vertical input in pixels. Positive values look up unless <see cref="InvertMouseY"/> is set.</param>
    public void ApplyLookDelta(float deltaX, float deltaY)
    {
        if (!float.IsFinite(deltaX) || !float.IsFinite(deltaY))
            return;

        var yawStep = LookRadiansPerPixel * MouseSensitivity * ComputeLookSensitivityScale();
        var pitchStep = yawStep * (InvertMouseY ? -1f : 1f);
        Yaw -= deltaX * yawStep;
        Pitch = Math.Clamp(Pitch + deltaY * pitchStep, MinPitch, MaxPitch);
    }

    /// <summary>Adds <paramref name="delta"/> world units to the distance within its limits. Negative values move closer.</summary>
    public void ApplyZoomDelta(float delta)
    {
        if (!float.IsFinite(delta))
            return;

        Distance = Math.Clamp(Distance + delta, MinDistance, MaxDistance);
    }

    /// <summary>Multiplies the distance by <paramref name="scale"/> within its limits.</summary>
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

    /// <summary>Override to scale look input, for example while aiming. The default is 1.</summary>
    protected virtual float ComputeLookSensitivityScale() => 1f;

    /// <summary>Override to choose the point the camera orbits. The default is 1.55 units above the anchor.</summary>
    protected virtual Vector3 ComputePivot(Vector3 anchorPosition) => anchorPosition + new Vector3(0f, 1.55f, 0f);

    /// <summary>Camera-local (Right, Up, Forward) offset added to the pivot (e.g. over-the-shoulder offset).</summary>
    protected virtual Vector3 ComputeLocalOffset() => Vector3.Zero;

    /// <summary>Override to change the distance before collision, for example while aiming. The default is <see cref="Distance"/>.</summary>
    protected virtual float ComputeDesiredDistance() => Distance;

    /// <summary>Override to change the field of view in radians. The default is <see cref="DefaultVerticalFovRadians"/>.</summary>
    protected virtual float ComputeVerticalFovRadians() => DefaultVerticalFovRadians;

    /// <summary>Override to clamp boom length against physics geometry (raycast/sphere sweep).</summary>
    protected virtual float ResolveCollisionDistance(Vector3 pivot, Vector3 desiredEye, float desiredDistance) => desiredDistance;
}
