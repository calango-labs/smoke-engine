using System.Numerics;

namespace Smoke.Physics;

/// <summary>Instantaneous physical motion and sleep metrics for an articulated rig.</summary>
public readonly record struct RigStabilityMetrics(
    float MaxLinearSpeed,
    float MaxAngularSpeed,
    float MeanLinearSpeed,
    float LinearKineticEnergy,
    int AwakeDynamicBodyCount,
    int SleepingDynamicBodyCount,
    int DynamicBodyCount,
    int KinematicBodyCount)
{
    /// <summary>Returns true when all dynamic bodies are below the supplied linear and angular speed thresholds.</summary>
    public bool IsBelowThresholds(float maxLinearSpeedMetersPerSec, float maxAngularSpeedRadPerSec) =>
        DynamicBodyCount > 0 &&
        MaxLinearSpeed <= maxLinearSpeedMetersPerSec &&
        MaxAngularSpeed <= maxAngularSpeedRadPerSec;
}

/// <summary>
/// Explicit temporal accumulator that confirms a rig remains below motion thresholds for a sustained duration
/// before reporting stabilization, preventing single-frame false positives.
/// </summary>
public struct RigStabilityMonitor
{
    private float _stableSeconds;

    public float MaxLinearSpeedMetersPerSec { get; }
    public float MaxAngularSpeedRadPerSec { get; }
    public float RequiredStableSeconds { get; }
    public float AccumulatedStableSeconds => _stableSeconds;
    public bool IsStabilized => _stableSeconds >= RequiredStableSeconds && RequiredStableSeconds > 0f;

    public RigStabilityMonitor(
        float maxLinearSpeedMetersPerSec = 0.15f,
        float maxAngularSpeedRadPerSec = 0.35f,
        float requiredStableSeconds = 0.35f)
    {
        if (!float.IsFinite(maxLinearSpeedMetersPerSec) || maxLinearSpeedMetersPerSec < 0f)
            throw new ArgumentOutOfRangeException(nameof(maxLinearSpeedMetersPerSec));
        if (!float.IsFinite(maxAngularSpeedRadPerSec) || maxAngularSpeedRadPerSec < 0f)
            throw new ArgumentOutOfRangeException(nameof(maxAngularSpeedRadPerSec));
        if (!float.IsFinite(requiredStableSeconds) || requiredStableSeconds <= 0f)
            throw new ArgumentOutOfRangeException(nameof(requiredStableSeconds));

        MaxLinearSpeedMetersPerSec = maxLinearSpeedMetersPerSec;
        MaxAngularSpeedRadPerSec = maxAngularSpeedRadPerSec;
        RequiredStableSeconds = requiredStableSeconds;
        _stableSeconds = 0f;
    }

    /// <summary>Advances the temporal accumulator from the latest <see cref="RigStabilityMetrics"/>.</summary>
    public bool Step(in RigStabilityMetrics metrics, float deltaSeconds)
    {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds));

        if (metrics.IsBelowThresholds(MaxLinearSpeedMetersPerSec, MaxAngularSpeedRadPerSec))
            _stableSeconds = MathF.Min(RequiredStableSeconds, _stableSeconds + deltaSeconds);
        else
            _stableSeconds = 0f;

        return IsStabilized;
    }

    /// <summary>Resets accumulated stabilization time (for example, on a new impact or rig reuse).</summary>
    public void Reset() => _stableSeconds = 0f;
}

/// <summary>Continuous, anatomy-agnostic geometric orientation data for a reference body relative to a support/up axis.</summary>
public readonly record struct RigOrientationResult(
    Vector3 WorldForward,
    Vector3 WorldUpAxis,
    float ForwardDotWorldUp,
    float UpDotWorldUp,
    Vector3 ProjectedPlanarForward,
    float PlanarYawRadians,
    float TiltAngleRadians,
    bool UsedFallbackForward);

/// <summary>
/// Stateless geometric orientation queries for any rigid body segment without assuming humanoid bone names or layout.
/// </summary>
public static class RigOrientationQuery
{
    /// <summary>
    /// Evaluates the orientation of <paramref name="referenceBody"/> relative to <paramref name="worldUp"/> using
    /// caller-defined body-local forward and up axes. Projects a stable planar heading onto the support plane even
    /// when the primary forward axis is nearly parallel to <paramref name="worldUp"/>.
    /// </summary>
    public static RigOrientationResult Evaluate(
        in PhysicsBodyState referenceBody,
        Vector3 localForwardAxis,
        Vector3 localUpAxis,
        Vector3 worldUp,
        Vector3? fallbackPlanarForward = null)
    {
        if (!ArticulatedRigDefinition.IsUnitQuaternion(referenceBody.Orientation))
            throw new ArgumentException("Reference body orientation must be a finite unit quaternion.", nameof(referenceBody));
        if (!ArticulatedRigDefinition.IsFinite(localForwardAxis) || localForwardAxis.LengthSquared() <= 1e-12f)
            throw new ArgumentException("Local forward axis must be finite and non-zero.", nameof(localForwardAxis));
        if (!ArticulatedRigDefinition.IsFinite(localUpAxis) || localUpAxis.LengthSquared() <= 1e-12f)
            throw new ArgumentException("Local up axis must be finite and non-zero.", nameof(localUpAxis));
        if (!ArticulatedRigDefinition.IsFinite(worldUp) || worldUp.LengthSquared() <= 1e-12f)
            throw new ArgumentException("World up axis must be finite and non-zero.", nameof(worldUp));

        var q = Quaternion.Normalize(referenceBody.Orientation);
        var unitLocalFwd = Vector3.Normalize(localForwardAxis);
        var unitLocalUp = Vector3.Normalize(localUpAxis);
        var unitWorldUp = Vector3.Normalize(worldUp);

        var worldForward = Vector3.Normalize(Vector3.Transform(unitLocalFwd, q));
        var worldBodyUp = Vector3.Normalize(Vector3.Transform(unitLocalUp, q));

        var forwardDotUp = Math.Clamp(Vector3.Dot(worldForward, unitWorldUp), -1f, 1f);
        var upDotUp = Math.Clamp(Vector3.Dot(worldBodyUp, unitWorldUp), -1f, 1f);
        var tiltAngle = MathF.Acos(upDotUp);

        // Project forward onto the plane perpendicular to worldUp; fall back smoothly when nearly vertical.
        var usedFallback = false;
        var projected = worldForward - forwardDotUp * unitWorldUp;
        if (projected.LengthSquared() <= 1e-4f)
        {
            usedFallback = true;
            // When facing straight up/down, use the body's up axis (or -up if inverted) as the longitudinal direction.
            var longitudinal = forwardDotUp >= 0f ? -worldBodyUp : worldBodyUp;
            projected = longitudinal - Vector3.Dot(longitudinal, unitWorldUp) * unitWorldUp;
            if (projected.LengthSquared() <= 1e-4f && fallbackPlanarForward is { } fallback &&
                ArticulatedRigDefinition.IsFinite(fallback))
            {
                projected = fallback - Vector3.Dot(fallback, unitWorldUp) * unitWorldUp;
            }
            if (projected.LengthSquared() <= 1e-6f)
            {
                var arbitrary = MathF.Abs(unitWorldUp.Z) < 0.9f ? Vector3.UnitZ : Vector3.UnitX;
                projected = arbitrary - Vector3.Dot(arbitrary, unitWorldUp) * unitWorldUp;
            }
        }

        var planarForward = Vector3.Normalize(projected);
        var planarYaw = MathF.Atan2(planarForward.X, planarForward.Z);

        return new RigOrientationResult(
            WorldForward: worldForward,
            WorldUpAxis: worldBodyUp,
            ForwardDotWorldUp: forwardDotUp,
            UpDotWorldUp: upDotUp,
            ProjectedPlanarForward: planarForward,
            PlanarYawRadians: planarYaw,
            TiltAngleRadians: tiltAngle,
            UsedFallbackForward: usedFallback);
    }
}

/// <summary>On-demand diagnostic snapshot for an <see cref="ArticulatedBodyRig"/>.</summary>
public readonly record struct ArticulatedRigDiagnostics(
    int ActiveBodyCount,
    int DynamicBodyCount,
    int KinematicBodyCount,
    int AwakeDynamicBodyCount,
    int SleepingDynamicBodyCount,
    int ActiveConstraintCount,
    int ActiveServoCount,
    float MaxLinearSpeed,
    float MaxAngularSpeed,
    float MeanJointAngularErrorRadians,
    float MaxJointAngularErrorRadians);
