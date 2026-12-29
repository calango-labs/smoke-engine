using Smoke.Extensions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>Camera-facing alignment mode for a <see cref="WorldSpaceUISurface"/>.</summary>
public enum WorldSpaceUIBillboardMode : byte
{
    /// <summary>Use the surface's explicit world-space <see cref="WorldSpaceUISurface.Orientation"/>.</summary>
    None = 0,

    /// <summary>Face the camera eye completely while aligning local +Y with the camera up vector.</summary>
    Spherical = 1,

    /// <summary>Rotate around world +Y to face the camera horizontally while staying upright.</summary>
    CylindricalY = 2
}

/// <summary>Result of intersecting a 3D <see cref="Ray3"/> with a <see cref="WorldSpaceUISurface"/>.</summary>
public readonly record struct WorldSpaceUIHit(
    Vector3 WorldPoint,
    Vector2 Uv,
    Vector2 PixelPosition,
    float Distance,
    bool IsFrontFace);

/// <summary>
/// Portable description of a 3D diegetic UI quad in world space backed by a <see cref="UIDrawList"/>.
/// Local +X runs left-to-right across the surface, local +Y runs bottom-to-top, and local +Z is the front face normal.
/// UI pixel coordinates have top-left origin <c>(0, 0)</c> and bottom-right <c>(PixelWidth, PixelHeight)</c>.
/// </summary>
public readonly record struct WorldSpaceUISurface
{
    public WorldSpaceUISurface(
        Vector3 position,
        Quaternion orientation,
        float widthMeters,
        float heightMeters,
        float pixelWidth,
        float pixelHeight,
        UIDrawList? drawList,
        bool depthTestEnabled = true,
        WorldSpaceUIBillboardMode billboardMode = WorldSpaceUIBillboardMode.None,
        bool doubleSided = true,
        float emissiveIntensity = 1f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        ValidateOrientation(orientation, nameof(orientation));
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(widthMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(heightMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(pixelWidth);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(pixelHeight);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(emissiveIntensity);

        Position = position;
        Orientation = Quaternion.Normalize(orientation);
        WidthMeters = widthMeters;
        HeightMeters = heightMeters;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        DrawList = drawList;
        DepthTestEnabled = depthTestEnabled;
        BillboardMode = billboardMode;
        DoubleSided = doubleSided;
        EmissiveIntensity = emissiveIntensity;
    }

    public Vector3 Position { get; }
    public Quaternion Orientation { get; }
    public float WidthMeters { get; }
    public float HeightMeters { get; }
    public float PixelWidth { get; }
    public float PixelHeight { get; }
    public UIDrawList? DrawList { get; }
    public bool DepthTestEnabled { get; }
    public WorldSpaceUIBillboardMode BillboardMode { get; }
    public bool DoubleSided { get; }
    public float EmissiveIntensity { get; }

    /// <summary>True when this surface has a non-empty draw list with at least one panel or glyph.</summary>
    public bool HasContent => DrawList is { } list && (list.PanelCount > 0 || list.GlyphCount > 0);

    /// <summary>
    /// Computes the orthonormal world-space (Right, Up, Normal) basis for this surface using its explicit orientation.
    /// </summary>
    public void ComputeBasis(out Vector3 right, out Vector3 up, out Vector3 normal)
    {
        var q = Orientation.LengthSquared() > 1e-12f ? Quaternion.Normalize(Orientation) : Quaternion.Identity;
        right = Vector3.Transform(Vector3.UnitX, q);
        up = Vector3.Transform(Vector3.UnitY, q);
        normal = Vector3.Transform(Vector3.UnitZ, q);
    }

    /// <summary>
    /// Computes the orthonormal world-space (Right, Up, Normal) basis for this surface, applying
    /// <see cref="BillboardMode"/> relative to <paramref name="cameraEye"/> and <paramref name="cameraUp"/>.
    /// </summary>
    public void ComputeBasis(Vector3 cameraEye, Vector3 cameraUp, out Vector3 right, out Vector3 up, out Vector3 normal)
    {
        if (BillboardMode == WorldSpaceUIBillboardMode.None)
        {
            ComputeBasis(out right, out up, out normal);
            return;
        }

        if (BillboardMode == WorldSpaceUIBillboardMode.CylindricalY)
        {
            var toCameraXZ = new Vector3(cameraEye.X - Position.X, 0f, cameraEye.Z - Position.Z);
            if (toCameraXZ.LengthSquared() <= 1e-12f)
            {
                ComputeBasis(out right, out up, out normal);
                return;
            }

            normal = Vector3.Normalize(toCameraXZ);
            up = Vector3.UnitY;
            right = Vector3.Normalize(Vector3.Cross(up, normal));
            return;
        }

        var toCamera = cameraEye - Position;
        if (toCamera.LengthSquared() <= 1e-12f)
        {
            ComputeBasis(out right, out up, out normal);
            return;
        }

        normal = Vector3.Normalize(toCamera);
        var normalizedUp = cameraUp.LengthSquared() > 1e-12f ? Vector3.Normalize(cameraUp) : Vector3.UnitY;
        var referenceUp = MathF.Abs(Vector3.Dot(normal, normalizedUp)) > 0.999f ? Vector3.UnitZ : normalizedUp;
        right = Vector3.Normalize(Vector3.Cross(referenceUp, normal));
        up = Vector3.Cross(normal, right);
    }

    /// <summary>Computes the surface basis relative to <paramref name="camera"/>.</summary>
    public void ComputeBasis(in Camera3D camera, out Vector3 right, out Vector3 up, out Vector3 normal) =>
        ComputeBasis(camera.Eye, camera.Up, out right, out up, out normal);

    /// <summary>
    /// Builds a row-vector matrix mapping surface pixel coordinates <c>(px, py, 0, 1)</c> in
    /// <c>[0, PixelWidth] x [0, PixelHeight]</c> (top-left origin) into world space.
    /// </summary>
    public Matrix4x4 CreatePixelToWorldMatrix()
    {
        ComputeBasis(out var right, out var up, out var normal);
        return BuildPixelToWorldMatrix(right, up, normal);
    }

    /// <summary>
    /// Builds a row-vector matrix mapping surface pixel coordinates into world space, resolving
    /// <see cref="BillboardMode"/> against <paramref name="cameraEye"/> and <paramref name="cameraUp"/>.
    /// </summary>
    public Matrix4x4 CreatePixelToWorldMatrix(Vector3 cameraEye, Vector3 cameraUp)
    {
        ComputeBasis(cameraEye, cameraUp, out var right, out var up, out var normal);
        return BuildPixelToWorldMatrix(right, up, normal);
    }

    /// <summary>Builds the pixel-to-world matrix resolved against <paramref name="camera"/>.</summary>
    public Matrix4x4 CreatePixelToWorldMatrix(in Camera3D camera) =>
        CreatePixelToWorldMatrix(camera.Eye, camera.Up);

    /// <summary>Maps a surface pixel coordinate to its 3D world-space position.</summary>
    public Vector3 PixelToWorld(Vector2 pixelPosition)
    {
        ComputeBasis(out var right, out var up, out _);
        return MapUvToWorld(new Vector2(pixelPosition.X / PixelWidth, pixelPosition.Y / PixelHeight), right, up);
    }

    /// <summary>Maps a surface pixel coordinate to its 3D world-space position using the camera for billboarding.</summary>
    public Vector3 PixelToWorld(Vector2 pixelPosition, Vector3 cameraEye, Vector3 cameraUp)
    {
        ComputeBasis(cameraEye, cameraUp, out var right, out var up, out _);
        return MapUvToWorld(new Vector2(pixelPosition.X / PixelWidth, pixelPosition.Y / PixelHeight), right, up);
    }

    /// <summary>Maps a surface pixel coordinate to its 3D world-space position using <paramref name="camera"/>.</summary>
    public Vector3 PixelToWorld(Vector2 pixelPosition, in Camera3D camera) =>
        PixelToWorld(pixelPosition, camera.Eye, camera.Up);

    /// <summary>Maps a normalized surface UV in <c>[0, 1]^2</c> (top-left origin) to its 3D world-space position.</summary>
    public Vector3 UvToWorld(Vector2 uv)
    {
        ComputeBasis(out var right, out var up, out _);
        return MapUvToWorld(uv, right, up);
    }

    /// <summary>Maps a normalized surface UV in <c>[0, 1]^2</c> (top-left origin) to world space using the camera for billboarding.</summary>
    public Vector3 UvToWorld(Vector2 uv, Vector3 cameraEye, Vector3 cameraUp)
    {
        ComputeBasis(cameraEye, cameraUp, out var right, out var up, out _);
        return MapUvToWorld(uv, right, up);
    }

    /// <summary>Maps a normalized surface UV in <c>[0, 1]^2</c> (top-left origin) to world space using <paramref name="camera"/>.</summary>
    public Vector3 UvToWorld(Vector2 uv, in Camera3D camera) =>
        UvToWorld(uv, camera.Eye, camera.Up);

    /// <summary>
    /// Intersects a 3D ray with this surface using its explicit orientation and returns the UV and UI pixel coordinates.
    /// </summary>
    public bool TryRaycast(Ray3 ray, out WorldSpaceUIHit hit, bool includeBackFace = false)
    {
        ComputeBasis(out var right, out var up, out var normal);
        return TryRaycastBasis(ray, right, up, normal, includeBackFace, out hit);
    }

    /// <summary>
    /// Intersects a 3D ray with this surface, resolving <see cref="BillboardMode"/> against
    /// <paramref name="cameraEye"/> and <paramref name="cameraUp"/>.
    /// </summary>
    public bool TryRaycast(Ray3 ray, Vector3 cameraEye, Vector3 cameraUp, out WorldSpaceUIHit hit, bool includeBackFace = false)
    {
        ComputeBasis(cameraEye, cameraUp, out var right, out var up, out var normal);
        return TryRaycastBasis(ray, right, up, normal, includeBackFace, out hit);
    }

    /// <summary>Intersects a 3D ray with this surface, resolving <see cref="BillboardMode"/> against <paramref name="camera"/>.</summary>
    public bool TryRaycast(Ray3 ray, in Camera3D camera, out WorldSpaceUIHit hit, bool includeBackFace = false) =>
        TryRaycast(ray, camera.Eye, camera.Up, out hit, includeBackFace);

    /// <summary>
    /// Projects an arbitrary 3D world point orthogonally onto the surface plane, returning surface UV, UI pixel
    /// coordinates, and signed perpendicular distance along the front normal. Returns true when inside the quad bounds.
    /// </summary>
    public bool TryProjectWorldPoint(
        Vector3 worldPoint,
        Vector3 cameraEye,
        Vector3 cameraUp,
        out Vector2 uv,
        out Vector2 pixelPosition,
        out float signedDistance)
    {
        ComputeBasis(cameraEye, cameraUp, out var right, out var up, out var normal);
        var offset = worldPoint - Position;
        signedDistance = Vector3.Dot(offset, normal);
        var localX = Vector3.Dot(offset, right);
        var localY = Vector3.Dot(offset, up);
        var u = localX / WidthMeters + 0.5f;
        var v = 0.5f - localY / HeightMeters;
        uv = new Vector2(u, v);
        pixelPosition = new Vector2(u * PixelWidth, v * PixelHeight);
        return u is >= 0f and <= 1f && v is >= 0f and <= 1f;
    }

    /// <summary>
    /// Constructs a world-space 3D picking ray from a normalized viewport coordinate <c>(0, 0)</c> top-left to
    /// <c>(1, 1)</c> bottom-right matching <see cref="Camera3D.CreateVulkanViewProjection"/>.
    /// </summary>
    public static Ray3 CreateScreenRay(in Camera3D camera, float aspect, Vector2 normalizedScreenUv)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(aspect);
        ArgumentOutOfRangeException.ThrowIfNotFinite(normalizedScreenUv.X);
        ArgumentOutOfRangeException.ThrowIfNotFinite(normalizedScreenUv.Y);

        camera.ComputeBasis(out var right, out var up, out var forward);
        var ndcX = normalizedScreenUv.X * 2f - 1f;
        var ndcY = 1f - normalizedScreenUv.Y * 2f;
        var tanHalfFov = MathF.Tan(camera.VerticalFovRadians * 0.5f);
        var direction = forward + right * (ndcX * tanHalfFov * aspect) + up * (ndcY * tanHalfFov);
        return new Ray3(camera.Eye, direction);
    }

    private Matrix4x4 BuildPixelToWorldMatrix(Vector3 right, Vector3 up, Vector3 normal)
    {
        var axisX = right * (WidthMeters / PixelWidth);
        var axisY = -up * (HeightMeters / PixelHeight);
        var origin = Position - right * (0.5f * WidthMeters) + up * (0.5f * HeightMeters);
        return new Matrix4x4(
            axisX.X, axisX.Y, axisX.Z, 0f,
            axisY.X, axisY.Y, axisY.Z, 0f,
            normal.X, normal.Y, normal.Z, 0f,
            origin.X, origin.Y, origin.Z, 1f);
    }

    private Vector3 MapUvToWorld(Vector2 uv, Vector3 right, Vector3 up) =>
        Position + right * ((uv.X - 0.5f) * WidthMeters) + up * ((0.5f - uv.Y) * HeightMeters);

    private bool TryRaycastBasis(
        Ray3 ray,
        Vector3 right,
        Vector3 up,
        Vector3 normal,
        bool includeBackFace,
        out WorldSpaceUIHit hit)
    {
        var denom = Vector3.Dot(ray.Direction, normal);
        if (MathF.Abs(denom) < 1e-6f)
        {
            hit = default;
            return false;
        }

        var isFrontFace = denom < 0f;
        if (!isFrontFace && !includeBackFace)
        {
            hit = default;
            return false;
        }

        var distance = Vector3.Dot(Position - ray.Origin, normal) / denom;
        if (distance < 0f)
        {
            hit = default;
            return false;
        }

        var worldPoint = ray.GetPoint(distance);
        var offset = worldPoint - Position;
        var u = Vector3.Dot(offset, right) / WidthMeters + 0.5f;
        var v = 0.5f - Vector3.Dot(offset, up) / HeightMeters;
        if (u < 0f || u > 1f || v < 0f || v > 1f)
        {
            hit = default;
            return false;
        }

        hit = new WorldSpaceUIHit(
            worldPoint,
            new Vector2(u, v),
            new Vector2(u * PixelWidth, v * PixelHeight),
            distance,
            isFrontFace);
        return true;
    }

    private static void ValidateOrientation(Quaternion orientation, string paramName)
    {
        var lenSq = orientation.LengthSquared();
        if (!float.IsFinite(orientation.X) || !float.IsFinite(orientation.Y) ||
            !float.IsFinite(orientation.Z) || !float.IsFinite(orientation.W) ||
            !float.IsFinite(lenSq) || lenSq <= 1e-12f)
        {
            throw new ArgumentOutOfRangeException(paramName, "Orientation quaternion must be finite and non-zero.");
        }
    }
}
