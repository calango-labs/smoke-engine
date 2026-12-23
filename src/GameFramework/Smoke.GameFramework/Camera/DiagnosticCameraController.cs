using Smoke.Extensions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.GameFramework.Camera;

/// <summary>Runtime diagnostic camera mode used to inspect world geometry, physics colliders, and spatial zones.</summary>
public enum DiagnosticCameraMode : byte
{
    Disabled = 0,
    FreeFly = 1,
    OrthographicTopDown = 2
}

/// <summary>Bitmask of runtime diagnostic visualizations associated with <see cref="DiagnosticCameraController"/>.</summary>
[Flags]
public enum DiagnosticOverlayFlags : byte
{
    None = 0,
    PhysicsColliders = 1 << 0,
    NavMeshTiles = 1 << 1,
    OdorPlumes = 1 << 2,
    AcousticZones = 1 << 3,
    FrustumBudgets = 1 << 4
}

/// <summary>
/// Allocation-free runtime diagnostic camera controller supporting free-fly inspection (composing an optional
/// <see cref="FreeLookController"/>) and top-down orthographic inspection with adjustable elevation/zoom.
/// </summary>
public sealed class DiagnosticCameraController
{
    public const float DefaultMoveSpeedMetersPerSecond = 18f;
    public const float DefaultFastMultiplier = 3f;
    public const float DefaultOrthoHeightMeters = 80f;
    public const float MinOrthoHeightMeters = 10f;
    public const float MaxOrthoHeightMeters = 400f;

    private const float MaxFreeFlyPitch = 1.52f;
    private const float TopDownPitchRadians = -1.52f;
    private const float OrthoEquivalentFovRadians = 0.25f;

    private readonly FreeLookController? _freeLook;
    private float _orthoAnchorY;

    public DiagnosticCameraController(ThirdPersonCameraBase? thirdPersonCamera = null)
    {
        _freeLook = thirdPersonCamera is not null ? new FreeLookController(thirdPersonCamera) : null;
    }

    public DiagnosticCameraMode Mode { get; private set; }
    public DiagnosticOverlayFlags Overlays { get; private set; }
    public bool IsActive => Mode != DiagnosticCameraMode.Disabled;
    public Vector3 Eye { get; private set; }
    public float Yaw { get; private set; }
    public float Pitch { get; private set; }
    public float OrthoHeightMeters { get; private set; } = DefaultOrthoHeightMeters;
    public float MoveSpeedMetersPerSecond { get; set; } = DefaultMoveSpeedMetersPerSecond;

    /// <summary>Cycles <see cref="DiagnosticCameraMode"/> through Disabled -> FreeFly -> OrthographicTopDown -> Disabled.</summary>
    public DiagnosticCameraMode CycleMode(in Camera3D seedCamera)
    {
        var next = Mode switch
        {
            DiagnosticCameraMode.Disabled => DiagnosticCameraMode.FreeFly,
            DiagnosticCameraMode.FreeFly => DiagnosticCameraMode.OrthographicTopDown,
            _ => DiagnosticCameraMode.Disabled
        };
        SetMode(next, in seedCamera);
        return Mode;
    }

    /// <summary>Activates a specific diagnostic mode, seeding initial pose from <paramref name="seedCamera"/> when entering from Disabled.</summary>
    public void SetMode(DiagnosticCameraMode mode, in Camera3D seedCamera)
    {
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode));

        if (Mode == mode)
            return;

        if (Mode == DiagnosticCameraMode.Disabled && mode != DiagnosticCameraMode.Disabled)
        {
            Eye = seedCamera.Eye;
            _orthoAnchorY = seedCamera.Target.Y;
            var forward = seedCamera.Target - seedCamera.Eye;
            if (forward.LengthSquared() > 1e-8f)
            {
                var dir = Vector3.Normalize(forward);
                Yaw = MathF.Atan2(-dir.X, -dir.Z);
                Pitch = Math.Clamp(MathF.Asin(Math.Clamp(dir.Y, -1f, 1f)), -MaxFreeFlyPitch, MaxFreeFlyPitch);
            }
            else
            {
                Yaw = 0f;
                Pitch = 0f;
            }
        }

        if (mode == DiagnosticCameraMode.OrthographicTopDown)
            Pitch = TopDownPitchRadians;
        else if (mode == DiagnosticCameraMode.Disabled)
            _freeLook?.Update(false);

        Mode = mode;
    }

    public void ToggleOverlay(DiagnosticOverlayFlags flag) => Overlays ^= flag;

    public void SetOverlays(DiagnosticOverlayFlags flags) => Overlays = flags;

    public void ApplyLookDelta(float deltaYawRadians, float deltaPitchRadians)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(deltaYawRadians);
        ArgumentOutOfRangeException.ThrowIfNotFinite(deltaPitchRadians);
        if (!IsActive)
            return;

        Yaw = AngleMath.WrapAngle(Yaw + deltaYawRadians);
        if (Mode == DiagnosticCameraMode.FreeFly)
            Pitch = Math.Clamp(Pitch + deltaPitchRadians, -MaxFreeFlyPitch, MaxFreeFlyPitch);
    }

    public void ZoomOrtho(float zoomSteps)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(zoomSteps);
        if (zoomSteps == 0f)
            return;

        var scale = MathF.Pow(0.85f, zoomSteps);
        OrthoHeightMeters = Math.Clamp(OrthoHeightMeters * scale, MinOrthoHeightMeters, MaxOrthoHeightMeters);
    }

    /// <summary>Advances the active diagnostic camera position without heap allocations.</summary>
    public void Step(
        Vector2 moveInput,
        float verticalInput,
        float deltaSeconds,
        bool fastMove = false,
        bool freeLookHeld = false)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(verticalInput);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        if (!IsActive || deltaSeconds <= 0f)
            return;

        var clampedMove = moveInput;
        if (!float.IsFinite(clampedMove.X) || !float.IsFinite(clampedMove.Y))
            clampedMove = Vector2.Zero;
        else if (clampedMove.LengthSquared() > 1f)
            clampedMove = Vector2.Normalize(clampedMove);

        var speed = MathF.Max(0.5f, MoveSpeedMetersPerSecond) * (fastMove ? DefaultFastMultiplier : 1f);
        if (Mode == DiagnosticCameraMode.FreeFly)
        {
            _freeLook?.Update(freeLookHeld);
            _freeLook?.UpdateCamera(deltaSeconds);

            var cosPitch = MathF.Cos(Pitch);
            var forward = new Vector3(
                -MathF.Sin(Yaw) * cosPitch,
                MathF.Sin(Pitch),
                -MathF.Cos(Yaw) * cosPitch);
            var right = new Vector3(MathF.Cos(Yaw), 0f, -MathF.Sin(Yaw));
            var delta = (right * clampedMove.X + forward * clampedMove.Y + Vector3.UnitY * Math.Clamp(verticalInput, -1f, 1f))
                * (speed * deltaSeconds);
            Eye += delta;
            return;
        }

        // OrthographicTopDown: pan across XZ plane and zoom with verticalInput.
        var panSpeed = speed * Math.Clamp(OrthoHeightMeters / DefaultOrthoHeightMeters, 0.4f, 4f);
        var groundMove = Camera3D.ProjectGroundMovement(clampedMove, Yaw);
        Eye = new Vector3(
            Eye.X + groundMove.X * panSpeed * deltaSeconds,
            _orthoAnchorY + OrthoHeightMeters,
            Eye.Z + groundMove.Y * panSpeed * deltaSeconds);

        if (MathF.Abs(verticalInput) > 0.01f)
            ZoomOrtho(verticalInput * deltaSeconds * 4f);
    }

    /// <summary>Builds a renderable <see cref="Camera3D"/> matching the active diagnostic mode, or returns <paramref name="baseCamera"/>.</summary>
    public Camera3D BuildCamera(in Camera3D baseCamera)
    {
        if (Mode == DiagnosticCameraMode.Disabled)
            return baseCamera;

        if (Mode == DiagnosticCameraMode.FreeFly)
        {
            var cosPitch = MathF.Cos(Pitch);
            var forward = new Vector3(
                -MathF.Sin(Yaw) * cosPitch,
                MathF.Sin(Pitch),
                -MathF.Cos(Yaw) * cosPitch);
            return new Camera3D(
                Eye,
                Eye + forward * 10f,
                Vector3.UnitY,
                baseCamera.VerticalFovRadians,
                baseCamera.NearPlane,
                MathF.Max(baseCamera.FarPlane, 1000f));
        }

        var topEye = new Vector3(Eye.X, _orthoAnchorY + OrthoHeightMeters, Eye.Z);
        var forwardOffset = new Vector3(-MathF.Sin(Yaw), 0f, -MathF.Cos(Yaw)) * 0.25f;
        var target = new Vector3(Eye.X, _orthoAnchorY, Eye.Z) + forwardOffset;
        return new Camera3D(
            topEye,
            target,
            Vector3.UnitY,
            OrthoEquivalentFovRadians,
            0.5f,
            MathF.Max(baseCamera.FarPlane, OrthoHeightMeters + 500f));
    }

    /// <summary>Builds a true row-vector orthographic view-projection matrix matching Vulkan [0, 1] depth.</summary>
    public Matrix4x4 BuildOrthographicViewProjection(float aspect, float nearPlane = 0.5f, float farPlane = 1000f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(aspect);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(nearPlane);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(farPlane);

        var topEye = new Vector3(Eye.X, _orthoAnchorY + OrthoHeightMeters, Eye.Z);
        var forwardOffset = new Vector3(-MathF.Sin(Yaw), 0f, -MathF.Cos(Yaw)) * 0.25f;
        var target = new Vector3(Eye.X, _orthoAnchorY, Eye.Z) + forwardOffset;
        var view = new Camera3D(topEye, target, Vector3.UnitY, OrthoEquivalentFovRadians, nearPlane, farPlane).CreateViewMatrix();

        var halfHeight = OrthoHeightMeters * 0.5f;
        var halfWidth = halfHeight * aspect;
        var depthScale = 1f / MathF.Max(0.001f, farPlane - nearPlane);
        var ortho = new Matrix4x4(
            1f / halfWidth, 0f, 0f, 0f,
            0f, -1f / halfHeight, 0f, 0f,
            0f, 0f, depthScale, 0f,
            0f, 0f, -nearPlane * depthScale, 1f);
        return view * ortho;
    }
}
