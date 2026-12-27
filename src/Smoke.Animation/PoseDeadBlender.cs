using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Animation;

/// <summary>
/// Allocation-free Dead Blending transition blender (Daniel Holden, 2023).
/// Captures only the outgoing pose and its finite-difference velocity at the cut, extrapolates it forward with
/// exponential velocity decay, and crossfades smoothly into the incoming destination pose without needing to
/// rewind or re-sample the destination clip.
/// </summary>
public sealed class PoseDeadBlender
{
    private const float Ln2 = 0.69314718056f;
    private const float MaxLinearSpeed = 25f;
    private const float MaxAngularSpeedRadPerSec = 30f;

    private readonly JointTransform[] _lastPose;
    private readonly Vector3[] _lastLinearVelocity;
    private readonly Vector3[] _lastAngularVelocity;
    private readonly JointTransform[] _extrapolatedPose;
    private readonly Vector3[] _extrapolatedLinearVelocity;
    private readonly Vector3[] _extrapolatedAngularVelocity;
    private readonly float _halfLifeSeconds;

    private bool _hasLastPose;
    private float _duration;
    private float _elapsed;

    public PoseDeadBlender(int jointCount, float velocityDecayHalfLifeSeconds = 0.08f)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(jointCount);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(velocityDecayHalfLifeSeconds);

        JointCount = jointCount;
        _halfLifeSeconds = velocityDecayHalfLifeSeconds;
        _lastPose = new JointTransform[jointCount];
        _lastLinearVelocity = new Vector3[jointCount];
        _lastAngularVelocity = new Vector3[jointCount];
        _extrapolatedPose = new JointTransform[jointCount];
        _extrapolatedLinearVelocity = new Vector3[jointCount];
        _extrapolatedAngularVelocity = new Vector3[jointCount];
    }

    public int JointCount { get; }
    public bool IsActive => _duration > 0f && _elapsed < _duration;
    public float BlendWeight => _duration > 0f ? SmoothStep01(_elapsed / _duration) : 1f;

    public void Cancel()
    {
        _duration = 0f;
        _elapsed = 0f;
    }

    public void Reset()
    {
        Cancel();
        _hasLastPose = false;
        Array.Clear(_lastLinearVelocity);
        Array.Clear(_lastAngularVelocity);
    }

    /// <summary>Records the latest evaluated pose and updates clamped finite-difference velocities.</summary>
    public void Observe(ReadOnlySpan<JointTransform> pose, float deltaSeconds)
    {
        if (pose.Length != JointCount)
            throw new ArgumentException($"Pose must contain {JointCount} joints.", nameof(pose));
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);

        if (_hasLastPose && deltaSeconds > 1e-4f)
        {
            var invDt = 1f / deltaSeconds;
            for (var j = 0; j < JointCount; j++)
            {
                var linVel = (pose[j].Translation - _lastPose[j].Translation) * invDt;
                _lastLinearVelocity[j] = ClampMagnitude(linVel, MaxLinearSpeed);

                var rotDelta = pose[j].Rotation * Quaternion.Conjugate(Quaternion.Normalize(_lastPose[j].Rotation));
                var angVel = PoseInertializer.RotationVector(rotDelta) * invDt;
                _lastAngularVelocity[j] = ClampMagnitude(angVel, MaxAngularSpeedRadPerSec);
            }
        }
        else
        {
            Array.Clear(_lastLinearVelocity);
            Array.Clear(_lastAngularVelocity);
        }

        pose.CopyTo(_lastPose);
        _hasLastPose = true;
    }

    /// <summary>Begins a dead blend from the most recently observed pose and velocity.</summary>
    public void Begin(float blendDurationSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(blendDurationSeconds);
        if (!_hasLastPose || blendDurationSeconds <= 1e-5f)
        {
            Cancel();
            return;
        }

        _lastPose.AsSpan().CopyTo(_extrapolatedPose);
        _lastLinearVelocity.AsSpan().CopyTo(_extrapolatedLinearVelocity);
        _lastAngularVelocity.AsSpan().CopyTo(_extrapolatedAngularVelocity);
        _duration = blendDurationSeconds;
        _elapsed = 0f;
    }

    /// <summary>Begins a dead blend from an explicit outgoing pose snapshot pair.</summary>
    public void BeginFrom(
        ReadOnlySpan<JointTransform> sourcePose,
        ReadOnlySpan<JointTransform> previousSourcePose,
        float stepSeconds,
        float blendDurationSeconds)
    {
        if (sourcePose.Length != JointCount || previousSourcePose.Length != JointCount)
            throw new ArgumentException($"Both poses must contain {JointCount} joints.");
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(stepSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(blendDurationSeconds);

        if (blendDurationSeconds <= 1e-5f)
        {
            Cancel();
            return;
        }

        sourcePose.CopyTo(_extrapolatedPose);
        if (stepSeconds > 1e-4f)
        {
            var invDt = 1f / stepSeconds;
            for (var j = 0; j < JointCount; j++)
            {
                var linVel = (sourcePose[j].Translation - previousSourcePose[j].Translation) * invDt;
                _extrapolatedLinearVelocity[j] = ClampMagnitude(linVel, MaxLinearSpeed);

                var rotDelta = sourcePose[j].Rotation * Quaternion.Conjugate(Quaternion.Normalize(previousSourcePose[j].Rotation));
                var angVel = PoseInertializer.RotationVector(rotDelta) * invDt;
                _extrapolatedAngularVelocity[j] = ClampMagnitude(angVel, MaxAngularSpeedRadPerSec);
            }
        }
        else
        {
            Array.Clear(_extrapolatedLinearVelocity);
            Array.Clear(_extrapolatedAngularVelocity);
        }

        _duration = blendDurationSeconds;
        _elapsed = 0f;
    }

    /// <summary>
    /// Extrapolates the outgoing dead-reckoned pose with decaying velocity and blends it smoothly into
    /// <paramref name="destinationPose"/>. Call with <paramref name="deltaSeconds"/> = 0 on the cut frame
    /// for exact pose continuity.
    /// </summary>
    public void Apply(Span<JointTransform> destinationPose, float deltaSeconds)
    {
        if (destinationPose.Length != JointCount)
            throw new ArgumentException($"Pose must contain {JointCount} joints.", nameof(destinationPose));
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);

        if (!IsActive)
            return;

        if (deltaSeconds > 0f)
        {
            _elapsed = MathF.Min(_elapsed + deltaSeconds, _duration);
            if (_elapsed >= _duration)
            {
                _duration = 0f;
                return;
            }

            var lambda = Ln2 / _halfLifeSeconds;
            var decay = MathF.Exp(-lambda * deltaSeconds);
            var integralStep = (1f - decay) / lambda;
            for (var j = 0; j < JointCount; j++)
            {
                var vLin = _extrapolatedLinearVelocity[j];
                var vAng = _extrapolatedAngularVelocity[j];
                var pose = _extrapolatedPose[j];
                var nextRot = Quaternion.Normalize(PoseInertializer.FromRotationVector(vAng * integralStep) * pose.Rotation);
                _extrapolatedPose[j] = pose with
                {
                    Translation = pose.Translation + vLin * integralStep,
                    Rotation = nextRot
                };
                _extrapolatedLinearVelocity[j] = vLin * decay;
                _extrapolatedAngularVelocity[j] = vAng * decay;
            }
        }

        var alpha = SmoothStep01(_elapsed / _duration);
        PoseBlend.Lerp(_extrapolatedPose, destinationPose, alpha, destinationPose);
    }

    private static Vector3 ClampMagnitude(Vector3 v, float maxLength)
    {
        var lenSq = v.LengthSquared();
        if (!float.IsFinite(lenSq))
            return Vector3.Zero;
        if (lenSq <= maxLength * maxLength)
            return v;
        return v * (maxLength / MathF.Sqrt(lenSq));
    }

    private static float SmoothStep01(float x)
    {
        var t = Math.Clamp(x, 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
