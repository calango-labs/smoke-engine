using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Animation;

/// <summary>
/// Inertialization: hides a pose discontinuity (a state change, a cut to another clip) by adding the difference
/// between the old and the new pose on top of the new one and letting that difference die away along a quintic that
/// starts with the old pose's own velocity and ends at rest. The first frame after <see cref="Begin"/> equals the old
/// pose; the new pose then takes over without a blend that would drag two animations through each other (no foot
/// sliding from a crossfade, no pop). The new pose keeps playing underneath at full speed.
/// </summary>
/// <remarks>
/// Per joint, translation and scale fade as vectors and rotation as the rotation vector of the delta that turns the new
/// rotation into the old one (the delta is applied on the parent-space side). Allocation-free after construction.
/// </remarks>
public sealed class PoseInertializer
{
    private readonly Vector3[] _translation;
    private readonly Vector3[] _translationVelocity;
    private readonly Vector3[] _rotation;
    private readonly Vector3[] _rotationVelocity;
    private readonly Vector3[] _scale;
    private readonly Vector3[] _scaleVelocity;
    private float _duration;
    private float _elapsed;

    public PoseInertializer(int jointCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(jointCount);
        _translation = new Vector3[jointCount];
        _translationVelocity = new Vector3[jointCount];
        _rotation = new Vector3[jointCount];
        _rotationVelocity = new Vector3[jointCount];
        _scale = new Vector3[jointCount];
        _scaleVelocity = new Vector3[jointCount];
    }

    public int JointCount => _translation.Length;

    /// <summary>True while an offset is still dying away.</summary>
    public bool IsActive => _duration > 0f && _elapsed < _duration;

    /// <summary>
    /// Starts hiding the jump from <paramref name="source"/> (the pose that was on screen) to <paramref name="target"/>
    /// (the pose that plays from now on). The offset dies away over <paramref name="durationSeconds"/>, starting at rest.
    /// </summary>
    public void Begin(ReadOnlySpan<JointTransform> source, ReadOnlySpan<JointTransform> target, float durationSeconds)
    {
        BeginCore(source, target, durationSeconds);
        Array.Clear(_translationVelocity);
        Array.Clear(_rotationVelocity);
        Array.Clear(_scaleVelocity);
    }

    /// <summary>
    /// As <see cref="Begin(ReadOnlySpan{JointTransform}, ReadOnlySpan{JointTransform}, float)"/>, but the offset starts
    /// with the velocity the source was moving away from the target with, so the motion does not stop dead at the cut.
    /// </summary>
    /// <param name="previousSource">The source pose <paramref name="stepSeconds"/> earlier.</param>
    /// <param name="previousTarget">The target pose <paramref name="stepSeconds"/> earlier (or the target itself when it is at rest).</param>
    public void Begin(ReadOnlySpan<JointTransform> source, ReadOnlySpan<JointTransform> previousSource,
        ReadOnlySpan<JointTransform> target, ReadOnlySpan<JointTransform> previousTarget, float stepSeconds, float durationSeconds)
    {
        if (previousSource.Length != JointCount || previousTarget.Length != JointCount)
            throw new ArgumentException("Every pose must hold one transform per joint.");
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(stepSeconds);
        BeginCore(source, target, durationSeconds);
        var inverseStep = 1f / stepSeconds;
        for (var j = 0; j < JointCount; j++)
        {
            var before = previousSource[j].Translation - previousTarget[j].Translation;
            _translationVelocity[j] = (_translation[j] - before) * inverseStep;
            var rotationBefore = RotationVector(previousSource[j].Rotation * Quaternion.Inverse(previousTarget[j].Rotation));
            _rotationVelocity[j] = (_rotation[j] - rotationBefore) * inverseStep;
            var scaleBefore = previousSource[j].Scale - previousTarget[j].Scale;
            _scaleVelocity[j] = (_scale[j] - scaleBefore) * inverseStep;
        }
    }

    private void BeginCore(ReadOnlySpan<JointTransform> source, ReadOnlySpan<JointTransform> target, float durationSeconds)
    {
        if (source.Length != JointCount || target.Length != JointCount)
            throw new ArgumentException("Both poses must hold one transform per joint.");
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(durationSeconds);
        for (var j = 0; j < JointCount; j++)
        {
            _translation[j] = source[j].Translation - target[j].Translation;
            _rotation[j] = RotationVector(source[j].Rotation * Quaternion.Inverse(target[j].Rotation));
            _scale[j] = source[j].Scale - target[j].Scale;
        }

        _duration = durationSeconds;
        _elapsed = 0f;
    }

    /// <summary>Stops hiding any jump.</summary>
    public void Cancel()
    {
        _duration = 0f;
        _elapsed = 0f;
    }

    /// <summary>Advances time by <paramref name="deltaSeconds"/> and adds the remaining offset to <paramref name="pose"/>.</summary>
    /// <remarks>The first call after <see cref="Begin"/> should pass 0 so that frame shows exactly the source pose.</remarks>
    public void Apply(Span<JointTransform> pose, float deltaSeconds)
    {
        if (pose.Length != JointCount)
            throw new ArgumentException("The pose must hold one transform per joint.", nameof(pose));
        if (!IsActive)
            return;
        if (float.IsFinite(deltaSeconds) && deltaSeconds > 0f)
            _elapsed = MathF.Min(_elapsed + deltaSeconds, _duration);
        if (_elapsed >= _duration)
        {
            _duration = 0f;
            return;
        }

        var t = _elapsed;
        var big = _duration;
        for (var j = 0; j < pose.Length; j++)
        {
            var translation = Decay(_translation[j], _translationVelocity[j], t, big);
            var rotation = Decay(_rotation[j], _rotationVelocity[j], t, big);
            var scale = Decay(_scale[j], _scaleVelocity[j], t, big);
            pose[j] = pose[j] with
            {
                Translation = pose[j].Translation + translation,
                Rotation = Quaternion.Normalize(FromRotationVector(rotation) * pose[j].Rotation),
                Scale = pose[j].Scale + scale
            };
        }
    }

    /// <summary>
    /// The offset <c>x(t)</c> that starts at <paramref name="x0"/> with velocity <paramref name="v0"/> and reaches rest
    /// (zero value, velocity and acceleration) at <paramref name="duration"/>: a quintic with no second-derivative
    /// term at the start.
    /// </summary>
    public static float Decay(float x0, float v0, float t, float duration)
    {
        if (t >= duration)
            return 0f;
        var d = duration;
        var a = (-10f * x0 - 6f * v0 * d) / (d * d * d);
        var b = (15f * x0 + 8f * v0 * d) / (d * d * d * d);
        var c = -(6f * x0 + 3f * v0 * d) / (d * d * d * d * d);
        var t2 = t * t;
        return x0 + v0 * t + a * t2 * t + b * t2 * t2 + c * t2 * t2 * t;
    }

    private static Vector3 Decay(Vector3 x0, Vector3 v0, float t, float duration) =>
        new(Decay(x0.X, v0.X, t, duration), Decay(x0.Y, v0.Y, t, duration), Decay(x0.Z, v0.Z, t, duration));

    internal static Vector3 RotationVector(Quaternion q)
    {
        q = Quaternion.Normalize(q);
        if (q.W < 0f)
            q = new Quaternion(-q.X, -q.Y, -q.Z, -q.W);
        var sine = MathF.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z);
        if (sine < 1e-6f)
            return new Vector3(q.X, q.Y, q.Z) * 2f;
        var angle = 2f * MathF.Atan2(sine, q.W);
        return new Vector3(q.X, q.Y, q.Z) * (angle / sine);
    }

    internal static Quaternion FromRotationVector(Vector3 r)
    {
        var angle = r.Length();
        return angle < 1e-6f ? Quaternion.Normalize(new Quaternion(r * 0.5f, 1f)) : Quaternion.CreateFromAxisAngle(r / angle, angle);
    }
}
