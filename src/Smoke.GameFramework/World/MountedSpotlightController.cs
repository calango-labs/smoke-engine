using Smoke.Extensions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.World;

/// <summary>Tunable physical envelope and damping parameters for a body-mounted spotlight.</summary>
public readonly record struct MountedSpotlightProfile(
    float ExplorationTiltRadians,
    float MaxYawCorrectionRadians,
    float MaxPitchDownRadians,
    float MaxPitchUpRadians,
    float DirectionSmoothingSeconds,
    float AimBlendSeconds,
    float MinAimDistanceMeters = 1.25f)
{
    /// <summary>Default profile calibrated for a compact waist/belt tactical flashlight.</summary>
    public static MountedSpotlightProfile BeltFlashlight { get; } = new(
        ExplorationTiltRadians: 0.14f,       // ~8.0 deg downward: illuminates near ground and 25–30 m ahead
        MaxYawCorrectionRadians: 0.42f,      // ~24 deg physical mount swivel left/right
        MaxPitchDownRadians: 0.58f,          // ~33 deg downward max during steep close-aim
        MaxPitchUpRadians: 0.24f,            // ~14 deg upward max when aiming at elevated targets
        DirectionSmoothingSeconds: 0.085f,   // steady beam during walk/run without perceptible lag
        AimBlendSeconds: 0.09f,
        MinAimDistanceMeters: 1.5f);

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(ExplorationTiltRadians);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(MaxYawCorrectionRadians);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(MaxPitchDownRadians);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(MaxPitchUpRadians);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(DirectionSmoothingSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(AimBlendSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(MinAimDistanceMeters);
    }
}

/// <summary>Resolved frame emission pose for a body-mounted spotlight.</summary>
public readonly record struct MountedSpotlightPose(Vector3 Origin, Vector3 Direction, Vector3 Up, bool IsActive);

/// <summary>
/// Zero-allocation controller that stabilizes a body-mounted spotlight (e.g. belt flashlight) against locomotion
/// oscillation while optionally converging the beam angle toward a world aim point within physical limits.
/// The emission origin always remains anchored to the presented physical socket.
/// </summary>
public struct MountedSpotlightController
{
    private Vector3 _smoothedDirection;
    private float _aimWeight;
    private bool _initialized;

    public readonly bool IsInitialized => _initialized;
    public readonly Vector3 CurrentDirection => _smoothedDirection;
    public readonly float CurrentAimWeight => _aimWeight;

    public void Reset()
    {
        _smoothedDirection = Vector3.Zero;
        _aimWeight = 0f;
        _initialized = false;
    }

    /// <summary>
    /// Updates the stabilized spotlight pose for the current frame.
    /// </summary>
    /// <param name="socketOrigin">World position of the physical emitter lens socket.</param>
    /// <param name="bodyForward">Normalized horizontal/body forward axis (never free-look camera forward).</param>
    /// <param name="bodyUp">Normalized up axis (typically <see cref="Vector3.UnitY"/>).</param>
    /// <param name="isEnabled">Whether the user switched the light on.</param>
    /// <param name="isSuspended">When true (e.g. driving inside a cab), suppresses emission without losing initialization.</param>
    /// <param name="isAiming">Whether the carrier is aiming a weapon or looking down sights.</param>
    /// <param name="aimTargetWorld">Optional world point under the crosshair used for beam convergence.</param>
    /// <param name="deltaSeconds">Frame delta time in seconds.</param>
    /// <param name="profile">Physical tilt, clamp, and damping parameters.</param>
    public MountedSpotlightPose Update(
        Vector3 socketOrigin,
        Vector3 bodyForward,
        Vector3 bodyUp,
        bool isEnabled,
        bool isSuspended,
        bool isAiming,
        Vector3? aimTargetWorld,
        float deltaSeconds,
        in MountedSpotlightProfile profile)
    {
        if (!isEnabled || isSuspended || !socketOrigin.IsAllFinite)
        {
            return new MountedSpotlightPose(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY, IsActive: false);
        }

        var up = bodyUp.IsAllFinite && bodyUp.LengthSquared() > 1e-6f
            ? Vector3.Normalize(bodyUp)
            : Vector3.UnitY;

        // Project body forward orthogonal to up for a stable horizon reference.
        var flatForward = bodyForward - up * Vector3.Dot(bodyForward, up);
        if (!flatForward.IsAllFinite || flatForward.LengthSquared() <= 1e-6f)
        {
            flatForward = -Vector3.UnitZ - up * Vector3.Dot(-Vector3.UnitZ, up);
            if (flatForward.LengthSquared() <= 1e-6f)
                flatForward = Vector3.UnitX;
        }
        flatForward = Vector3.Normalize(flatForward);
        var right = Vector3.Normalize(Vector3.Cross(flatForward, up));

        var dt = float.IsFinite(deltaSeconds) && deltaSeconds > 0f ? MathF.Min(deltaSeconds, 0.25f) : 0f;

        // Smoothly blend aim convergence weight.
        var wantAim = isAiming && aimTargetWorld is { IsAllFinite: true };
        var aimTargetWeight = wantAim ? 1f : 0f;
        if (profile.AimBlendSeconds <= 1e-4f || dt <= 0f || !_initialized)
            _aimWeight = aimTargetWeight;
        else
            _aimWeight = float.Lerp(_aimWeight, aimTargetWeight, 1f - MathF.Exp(-dt / profile.AimBlendSeconds));

        // Base exploration direction: body forward tilted down slightly to read near ground & mid-range threats.
        var explorePitch = -Math.Clamp(profile.ExplorationTiltRadians, -profile.MaxPitchUpRadians, profile.MaxPitchDownRadians);
        var targetYawOffset = 0f;
        var targetPitch = explorePitch;

        if (_aimWeight > 1e-4f && aimTargetWorld is { IsAllFinite: true } target)
        {
            var toTarget = target - socketOrigin;
            var distSq = toTarget.LengthSquared();
            if (distSq >= profile.MinAimDistanceMeters * profile.MinAimDistanceMeters)
            {
                var aimDir = toTarget / MathF.Sqrt(distSq);
                var horizX = Vector3.Dot(aimDir, right);
                var horizZ = Vector3.Dot(aimDir, flatForward);
                var vertY = Vector3.Dot(aimDir, up);
                var rawYaw = MathF.Atan2(horizX, MathF.Max(horizZ, 1e-4f));
                // Only converge when target lies in front of the carrier.
                if (horizZ > 0.1f)
                {
                    var clampedYaw = Math.Clamp(rawYaw, -profile.MaxYawCorrectionRadians, profile.MaxYawCorrectionRadians);
                    var horizLen = MathF.Sqrt(horizX * horizX + horizZ * horizZ);
                    var rawPitch = MathF.Atan2(vertY, MathF.Max(horizLen, 1e-4f));
                    var clampedPitch = Math.Clamp(rawPitch, -profile.MaxPitchDownRadians, profile.MaxPitchUpRadians);
                    targetYawOffset = clampedYaw * _aimWeight;
                    targetPitch = float.Lerp(explorePitch, clampedPitch, _aimWeight);
                }
            }
        }

        var cosPitch = MathF.Cos(targetPitch);
        var sinPitch = MathF.Sin(targetPitch);
        var yawedForward = flatForward * MathF.Cos(targetYawOffset) + right * MathF.Sin(targetYawOffset);
        var desiredDir = Vector3.Normalize(yawedForward * cosPitch + up * sinPitch);

        if (!_initialized || !_smoothedDirection.IsAllFinite || _smoothedDirection.LengthSquared() <= 1e-6f ||
            profile.DirectionSmoothingSeconds <= 1e-4f || dt <= 0f)
        {
            _smoothedDirection = desiredDir;
            _initialized = true;
        }
        else
        {
            var alpha = 1f - MathF.Exp(-dt / profile.DirectionSmoothingSeconds);
            var blended = Vector3.Lerp(_smoothedDirection, desiredDir, alpha);
            // Snap if nearly antiparallel or degenerate.
            if (!blended.IsAllFinite || blended.LengthSquared() <= 1e-4f || Vector3.Dot(_smoothedDirection, desiredDir) < -0.5f)
                _smoothedDirection = desiredDir;
            else
                _smoothedDirection = Vector3.Normalize(blended);
        }

        var beamRight = Vector3.Cross(_smoothedDirection, up);
        var beamUp = beamRight.LengthSquared() > 1e-6f
            ? Vector3.Normalize(Vector3.Cross(Vector3.Normalize(beamRight), _smoothedDirection))
            : up;

        return new MountedSpotlightPose(socketOrigin, _smoothedDirection, beamUp, IsActive: true);
    }
}
