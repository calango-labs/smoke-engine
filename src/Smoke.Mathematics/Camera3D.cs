using System.Numerics;

namespace Smoke.Mathematics;

/// <summary>Portable orbit/follow and free-look 3D camera math matching Smoke's row-vector, [0, 1] Vulkan depth conventions.</summary>
public readonly record struct Camera3D(
    Vector3 Eye,
    Vector3 Target,
    Vector3 Up,
    float VerticalFovRadians,
    float NearPlane,
    float FarPlane)
{
    /// <summary>Computes the spherical eye offset from yaw, pitch and distance around the origin.</summary>
    public static Vector3 ComputeOrbitOffset(float yaw, float pitch, float distance)
    {
        var horizontalDistance = distance * MathF.Cos(pitch);
        return new Vector3(
            horizontalDistance * MathF.Sin(yaw),
            distance * MathF.Sin(pitch),
            horizontalDistance * MathF.Cos(yaw));
    }

    /// <summary>Computes the world-space eye position of an orbit or follow camera.</summary>
    public static Vector3 ComputeOrbitEye(Vector3 target, float yaw, float pitch, float distance) =>
        target + ComputeOrbitOffset(yaw, pitch, distance);

    /// <summary>Creates a standard orbit/follow camera using the default viewport vertical FOV (~62.5°).</summary>
    public static Camera3D CreateOrbit(Vector3 target, float yaw, float pitch, float distance,
        float verticalFovRadians = 2f * 0.5449974f, float nearPlane = 0.1f, float farPlane = 200f) =>
        new(ComputeOrbitEye(target, yaw, pitch, distance), target, Vector3.UnitY, verticalFovRadians, nearPlane, farPlane);

    /// <summary>Computes an orthonormal (Right, Up, Forward) basis in world space, guarding vertical singularities.</summary>
    public void ComputeBasis(out Vector3 right, out Vector3 up, out Vector3 forward)
    {
        var rawForward = Target - Eye;
        forward = rawForward.LengthSquared() > 1e-12f ? Vector3.Normalize(rawForward) : -Vector3.UnitZ;
        var referenceUp = MathF.Abs(Vector3.Dot(forward, Up)) > 0.999f ? Vector3.UnitZ : Up;
        right = Vector3.Normalize(Vector3.Cross(forward, referenceUp));
        up = Vector3.Cross(right, forward);
    }

    /// <summary>Builds a row-vector view matrix where +X is right, +Y is up, and +Z is forward.</summary>
    public Matrix4x4 CreateViewMatrix()
    {
        ComputeBasis(out var right, out var up, out var forward);
        return new Matrix4x4(
            right.X, up.X, forward.X, 0f,
            right.Y, up.Y, forward.Y, 0f,
            right.Z, up.Z, forward.Z, 0f,
            -Vector3.Dot(Eye, right), -Vector3.Dot(Eye, up), -Vector3.Dot(Eye, forward), 1f);
    }

    /// <summary>Builds a row-vector Vulkan perspective projection matrix with Y-down clip space and depth in [0, 1].</summary>
    public Matrix4x4 CreateVulkanProjectionMatrix(float aspect)
    {
        var focalLength = 1f / MathF.Tan(VerticalFovRadians * 0.5f);
        var depthScale = FarPlane / (FarPlane - NearPlane);
        var depthOffset = -NearPlane * depthScale;
        return new Matrix4x4(
            focalLength / aspect, 0f, 0f, 0f,
            0f, -focalLength, 0f, 0f,
            0f, 0f, depthScale, 1f,
            0f, 0f, depthOffset, 0f);
    }

    /// <summary>Builds the combined row-vector world-to-clip matrix for Vulkan.</summary>
    public Matrix4x4 CreateVulkanViewProjection(float aspect) =>
        CreateViewMatrix() * CreateVulkanProjectionMatrix(aspect);

    /// <summary>Projects 2D ground input (X = strafe right, Y = move forward) into world XZ motion relative to camera yaw.</summary>
    public static Vector2 ProjectGroundMovement(Vector2 input, float cameraYaw)
    {
        if (input == Vector2.Zero)
            return Vector2.Zero;
        var forward = new Vector2(-MathF.Sin(cameraYaw), -MathF.Cos(cameraYaw));
        var right = new Vector2(MathF.Cos(cameraYaw), -MathF.Sin(cameraYaw));
        var move = right * input.X + forward * input.Y;
        var length = move.Length();
        return length > 1f ? move / length : move;
    }
}
