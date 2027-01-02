using System.Numerics;

namespace Smoke.Animation;

/// <summary>A looping clip placed in a locomotion blend space.</summary>
/// <param name="Clip">The looping clip.</param>
/// <param name="StrideLength">The ground distance one loop covers, in the character's model units, or zero for a
/// stationary clip such as an idle. The clip's blend position is its natural speed, <c>StrideLength / Duration</c>.</param>
public readonly record struct LocomotionClip(AnimationClip Clip, float StrideLength)
{
    /// <summary>The ground speed at which the clip plays at its authored rate, in model units per second.</summary>
    public float Speed => StrideLength / Clip.Duration;
    public bool IsStationary => StrideLength == 0f;
}

/// <summary>Per-character state of a <see cref="LocomotionBlend"/>.</summary>
/// <param name="Phase">The normalized cycle position of the moving clips, in [0, 1).</param>
/// <param name="StationaryTime">The clip time of the stationary clip, in seconds.</param>
/// <param name="Speed">The smoothed ground speed that selects the blend, in model units per second.</param>
public record struct LocomotionBlendState(float Phase, float StationaryTime, float Speed);

/// <summary>Reusable per-thread scratch storage for thread-safe <see cref="LocomotionBlend"/> evaluation.</summary>
public sealed class LocomotionWorkspace
{
    internal readonly JointTransform[] SecondaryPose;
    internal readonly JointTransform[] LocalPose;
    internal readonly Matrix4x4[] ModelPose;

    public LocomotionWorkspace(int jointCount)
    {
        if (jointCount is <= 0 or > Skeleton.MaximumJoints)
            throw new ArgumentOutOfRangeException(nameof(jointCount));
        JointCount = jointCount;
        SecondaryPose = new JointTransform[jointCount];
        LocalPose = new JointTransform[jointCount];
        ModelPose = new Matrix4x4[jointCount];
    }

    public int JointCount { get; }
}

/// <summary>A speed-driven 1D locomotion blend, such as idle, walk and run, with phase-synchronized moving clips.</summary>
/// <remarks>
/// <para>
/// <see cref="Advance"/> is stateless and thread-safe. For parallel pose/palette evaluation across worker threads,
/// create one <see cref="LocomotionWorkspace"/> per worker and pass it to the workspace overloads. The single-argument
/// overloads reuse an internal workspace and are single-threaded.
/// </para>
/// </remarks>
public sealed class LocomotionBlend
{
    private readonly Skeleton _skeleton;
    private readonly LocomotionClip[] _clips;
    private readonly BlendSpace1D _space;
    private readonly float _maxSyncedSpeed;
    private readonly LocomotionWorkspace _defaultWorkspace;

    public LocomotionBlend(Skeleton skeleton, ReadOnlySpan<LocomotionClip> clips, float maxPlaybackRate, float speedResponseTime)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (clips.IsEmpty)
            throw new ArgumentException("A locomotion blend requires at least one clip.", nameof(clips));
        if (!(float.IsFinite(maxPlaybackRate) && maxPlaybackRate >= 1f))
            throw new ArgumentOutOfRangeException(nameof(maxPlaybackRate), "The maximum playback rate must be at least 1.");
        if (!(float.IsFinite(speedResponseTime) && speedResponseTime >= 0f))
            throw new ArgumentOutOfRangeException(nameof(speedResponseTime), "The speed response time must be non-negative and finite.");
        Span<float> positions = clips.Length <= 32 ? stackalloc float[clips.Length] : new float[clips.Length];
        for (var index = 0; index < clips.Length; index++)
        {
            var clip = clips[index];
            ArgumentNullException.ThrowIfNull(clip.Clip, nameof(clips));
            if (clip.Clip.JointCount != skeleton.JointCount)
                throw new ArgumentException($"Clip '{clip.Clip.Name}' was built for a different joint count.", nameof(clips));
            if (!(clip.Clip.Duration > 0f))
                throw new ArgumentException($"Clip '{clip.Clip.Name}' must have a positive duration to loop.", nameof(clips));
            if (!(float.IsFinite(clip.StrideLength) && clip.StrideLength >= 0f) || (clip.IsStationary && index > 0))
                throw new ArgumentException("Strides must be finite and positive, except a stationary first clip.", nameof(clips));
            positions[index] = clip.Speed;
        }

        _skeleton = skeleton;
        _clips = clips.ToArray();
        _space = new BlendSpace1D(positions);
        _maxSyncedSpeed = _clips[^1].Speed * maxPlaybackRate;
        MaxPlaybackRate = maxPlaybackRate;
        SpeedResponseTime = speedResponseTime;
        _defaultWorkspace = new LocomotionWorkspace(skeleton.JointCount);
    }

    public Skeleton Skeleton => _skeleton;
    public ReadOnlySpan<LocomotionClip> Clips => _clips;
    public BlendSpace1D Space => _space;
    public float MaxPlaybackRate { get; }
    public float SpeedResponseTime { get; }

    /// <summary>Creates a scratch workspace sized for this blend's skeleton, enabling parallel evaluation.</summary>
    public LocomotionWorkspace CreateWorkspace() => new(_skeleton.JointCount);

    /// <summary>Advances one character by <paramref name="deltaSeconds"/> at an observed <paramref name="groundSpeed"/>. Thread-safe and allocation-free.</summary>
    public void Advance(ref LocomotionBlendState state, float groundSpeed, float deltaSeconds)
    {
        if (!(float.IsFinite(groundSpeed) && groundSpeed >= 0f))
            throw new ArgumentOutOfRangeException(nameof(groundSpeed), "The ground speed must be non-negative and finite.");
        if (!(float.IsFinite(deltaSeconds) && deltaSeconds >= 0f))
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds), "The time step must be non-negative and finite.");
        state.Speed = SpeedResponseTime > 0f
            ? state.Speed + (groundSpeed - state.Speed) * (1f - MathF.Exp(-deltaSeconds / SpeedResponseTime))
            : groundSpeed;

        var (syncedSpeed, stride) = GetCycle(state.Speed);
        if (stride > 0f)
            state.Phase = WrapUnit(state.Phase + syncedSpeed / stride * deltaSeconds);
        if (_clips[0].IsStationary)
            state.StationaryTime = _clips[0].Clip.WrapTime(state.StationaryTime + deltaSeconds);
    }

    /// <summary>The speed the cycle can follow and the ground distance of one cycle at <paramref name="speed"/>. The distance is zero while standing.</summary>
    internal (float Speed, float Stride) GetCycle(float speed)
    {
        Span<float> weights = _clips.Length <= 32 ? stackalloc float[_clips.Length] : new float[_clips.Length];
        _space.Evaluate(speed, weights);
        var movingWeight = 0f;
        var stride = 0f;
        for (var index = 0; index < _clips.Length; index++)
        {
            if (_clips[index].IsStationary)
                continue;
            movingWeight += weights[index];
            stride += weights[index] * _clips[index].StrideLength;
        }
        return (MathF.Min(speed, _maxSyncedSpeed), movingWeight > 0f ? stride / movingWeight : 0f);
    }

    /// <summary>Writes the blend weights for a smoothed speed, one per clip.</summary>
    public void GetWeights(float speed, Span<float> weights) => _space.Evaluate(speed, weights);

    /// <summary>The clip time at which a clip is sampled for <paramref name="state"/>.</summary>
    public float GetClipTime(int clip, in LocomotionBlendState state)
    {
        var entry = _clips[clip];
        return entry.IsStationary ? entry.Clip.WrapTime(state.StationaryTime) : state.Phase * entry.Clip.Duration;
    }

    /// <summary>Samples the weighted clips and writes the blended local pose using the internal workspace (single-threaded).</summary>
    public void EvaluateLocalPose(in LocomotionBlendState state, Span<JointTransform> localPose) =>
        EvaluateLocalPose(state, localPose, _defaultWorkspace);

    /// <summary>Thread-safe pose evaluation using a caller-owned <paramref name="workspace"/>.</summary>
    public void EvaluateLocalPose(in LocomotionBlendState state, Span<JointTransform> localPose, LocomotionWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var joints = _skeleton.JointCount;
        if (localPose.Length != joints)
            throw new ArgumentException($"The pose must contain {joints} joints.", nameof(localPose));
        if (workspace.JointCount != joints)
            throw new ArgumentException($"The workspace must match the skeleton's {joints} joints.", nameof(workspace));

        Span<float> weights = _clips.Length <= 32 ? stackalloc float[_clips.Length] : new float[_clips.Length];
        _space.Evaluate(state.Speed, weights);

        var firstClip = -1;
        var secondClip = -1;
        for (var clip = 0; clip < _clips.Length; clip++)
        {
            if (weights[clip] <= 0f)
                continue;
            if (firstClip < 0)
                firstClip = clip;
            else
            {
                secondClip = clip;
                break;
            }
        }

        var rest = _skeleton.RestPose;
        rest.CopyTo(localPose);
        _clips[firstClip].Clip.Sample(GetClipTime(firstClip, state), localPose);
        if (secondClip < 0)
            return;

        var secondary = workspace.SecondaryPose.AsSpan();
        rest.CopyTo(secondary);
        _clips[secondClip].Clip.Sample(GetClipTime(secondClip, state), secondary);
        var total = weights[firstClip] + weights[secondClip];
        PoseBlend.Lerp(localPose, secondary, weights[secondClip] / total, localPose);
    }

    /// <summary>Evaluates the blended pose for <paramref name="state"/> into a joint palette (single-threaded).</summary>
    public void EvaluatePalette(in LocomotionBlendState state, Span<Matrix4x4> palette) =>
        EvaluatePalette(state, palette, _defaultWorkspace);

    /// <summary>Thread-safe palette evaluation using a caller-owned <paramref name="workspace"/>.</summary>
    public void EvaluatePalette(in LocomotionBlendState state, Span<Matrix4x4> palette, LocomotionWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        EvaluateLocalPose(state, workspace.LocalPose, workspace);
        SkeletonPose.EvaluatePalette(_skeleton, workspace.LocalPose, workspace.ModelPose, palette);
    }

    private static float WrapUnit(float value)
    {
        var wrapped = value - MathF.Floor(value);
        return wrapped >= 1f ? 0f : wrapped;
    }
}
