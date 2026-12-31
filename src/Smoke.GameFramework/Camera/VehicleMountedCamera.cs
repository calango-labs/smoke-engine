using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Camera;

/// <summary>Per-camera memory of <see cref="VehicleMountedCamera.Damp"/>.</summary>
public struct MountedCameraState
{
    public Quaternion Orientation;

    /// <summary>False until the first update, which snaps instead of blending. Clear it after teleporting.</summary>
    public bool Initialized;
}

/// <summary>
/// Vehicle-mounted views such as hood and cockpit. The camera follows the full vehicle orientation, including pitch and
/// roll, so it stays upright relative to the vehicle through loops and banked turns. The vehicle's nose is local -Z.
/// </summary>
public static class VehicleMountedCamera
{
    /// <param name="vehiclePosition">Drawn (interpolated) vehicle position.</param>
    /// <param name="vehicleOrientation">Drawn vehicle orientation, or the result of <see cref="Damp"/>.</param>
    /// <param name="localOffset">Eye position in vehicle space; +Y up, -Z toward the nose.</param>
    /// <param name="lookBack">Turns the view toward the tail without moving the eye.</param>
    public static Camera3D Create(Vector3 vehiclePosition, Quaternion vehicleOrientation, Vector3 localOffset,
        float verticalFovRadians = VehicleChaseCamera.BaseVerticalFovRadians, bool lookBack = false,
        float nearPlane = 0.1f, float farPlane = 500f)
    {
        var eye = vehiclePosition + Vector3.Transform(localOffset, vehicleOrientation);
        var forward = Vector3.Transform(lookBack ? Vector3.UnitZ : -Vector3.UnitZ, vehicleOrientation);
        // The target sits 10 m out so the view direction keeps its precision far from the world origin.
        return new Camera3D(eye, eye + forward * 10f, Vector3.Transform(Vector3.UnitY, vehicleOrientation),
            verticalFovRadians, nearPlane, farPlane);
    }

    /// <summary>
    /// Smooths chassis vibration out of the view orientation along the shortest rotation, without smoothing position,
    /// which would lag behind at speed. A <paramref name="smoothSeconds"/> of zero is rigid.
    /// </summary>
    public static Quaternion Damp(ref MountedCameraState state, Quaternion vehicleOrientation, float smoothSeconds,
        float deltaSeconds)
    {
        var blend = smoothSeconds > 0f ? 1f - MathF.Exp(-MathF.Max(deltaSeconds, 0f) / smoothSeconds) : 1f;
        state.Orientation = state.Initialized
            ? Quaternion.Normalize(Quaternion.Slerp(state.Orientation, vehicleOrientation, blend))
            : vehicleOrientation;
        state.Initialized = true;
        return state.Orientation;
    }
}
