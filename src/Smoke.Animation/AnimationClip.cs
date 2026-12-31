using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Animation;

public enum AnimationPath { Translation, Rotation, Scale }

/// <summary>Keyframe interpolation. glTF CUBICSPLINE is not supported.</summary>
public enum AnimationInterpolation
{
    /// <summary>Linear interpolation for translation and scale; spherical linear interpolation for rotation.</summary>
    Linear,
    /// <summary>Holds each key's value until the next key time.</summary>
    Step
}

/// <summary>Keyframes for one transform component of one joint.</summary>
/// <remarks>
/// Times are in seconds, finite, non-negative and strictly increasing. Translation and scale values use XYZ and
/// ignore W. Rotation values are unit quaternions stored as XYZW.
/// </remarks>
public sealed class AnimationTrack
{
    private readonly float[] _times;
    private readonly Vector4[] _values;
    private readonly float _uniformInverseStep;

    public AnimationTrack(int joint, AnimationPath path, AnimationInterpolation interpolation,
        ReadOnlySpan<float> times, ReadOnlySpan<Vector4> values)
        : this(joint, path, interpolation, times, values, false) { }

    /// <summary>Restore validated track data without rounding unit rotations a second time.</summary>
    public static AnimationTrack FromNormalizedKeys(int joint, AnimationPath path, AnimationInterpolation interpolation,
        ReadOnlySpan<float> times, ReadOnlySpan<Vector4> values) =>
        new(joint, path, interpolation, times, values, true);

    private AnimationTrack(int joint, AnimationPath path, AnimationInterpolation interpolation,
        ReadOnlySpan<float> times, ReadOnlySpan<Vector4> values, bool normalized)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(joint);
        if (!Enum.IsDefined(path))
            throw new ArgumentOutOfRangeException(nameof(path));
        if (!Enum.IsDefined(interpolation))
            throw new ArgumentOutOfRangeException(nameof(interpolation));
        if (times.IsEmpty || times.Length != values.Length)
            throw new ArgumentException("A track requires at least one key and one value per key.", nameof(values));
        for (var key = 0; key < times.Length; key++)
        {
            if (!float.IsFinite(times[key]) || times[key] < 0f || (key > 0 && times[key] <= times[key - 1]))
                throw new ArgumentException("Key times must be finite, non-negative and strictly increasing.", nameof(times));
            var value = values[key];
            if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z) ||
                (path == AnimationPath.Rotation && (!float.IsFinite(value.W) || value.LengthSquared() < 1e-12f)))
                throw new ArgumentException($"Key {key} has a non-finite value or a zero rotation.", nameof(values));
            if (normalized && path == AnimationPath.Rotation && MathF.Abs(value.LengthSquared() - 1f) > 1e-5f)
                throw new ArgumentException($"Key {key} is not a unit rotation.", nameof(values));
        }

        Joint = joint;
        Path = path;
        Interpolation = interpolation;
        _times = times.ToArray();
        _values = values.ToArray();
        if (path == AnimationPath.Rotation && !normalized)
            for (var key = 0; key < _values.Length; key++)
                _values[key] = Vector4.Normalize(_values[key]);

        _uniformInverseStep = DetectUniformInverseStep(_times);
    }

    private static float DetectUniformInverseStep(float[] times)
    {
        if (times.Length < 3)
            return 0f;
        var step = times[1] - times[0];
        if (step <= 1e-6f)
            return 0f;
        var tolerance = MathF.Max(1e-4f, step * 1e-3f);
        for (var i = 2; i < times.Length; i++)
        {
            if (MathF.Abs((times[i] - times[i - 1]) - step) > tolerance)
                return 0f;
        }
        return 1f / step;
    }

    public int Joint { get; }
    public AnimationPath Path { get; }
    public AnimationInterpolation Interpolation { get; }
    public ReadOnlySpan<float> Times => _times;
    public ReadOnlySpan<Vector4> Values => _values;
    public float EndTime => _times[^1];

    /// <summary>Samples the track at a clip-local time. Times outside the keys clamp to the first or last key.</summary>
    public Vector4 Sample(float time)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(time);
        var times = _times;
        if (time <= times[0])
            return _values[0];
        if (time >= times[^1])
            return _values[^1];

        int low;
        int high;
        if (_uniformInverseStep > 0f)
        {
            // O(1) direct index for uniformly-spaced tracks (e.g. Blender 30 fps baked NLA clips).
            var idx = (int)((time - times[0]) * _uniformInverseStep);
            low = Math.Clamp(idx, 0, times.Length - 2);
            while (low + 1 < times.Length - 1 && times[low + 1] <= time)
                low++;
            while (low > 0 && times[low] > time)
                low--;
            high = low + 1;
        }
        else
        {
            // Binary search for the last key at or before the sample time. No cursor state keeps sampling deterministic.
            low = 0;
            high = times.Length - 1;
            while (high - low > 1)
            {
                var middle = (low + high) >>> 1;
                if (times[middle] <= time)
                    low = middle;
                else
                    high = middle;
            }
        }
        if (Interpolation == AnimationInterpolation.Step)
            return _values[low];

        var amount = (time - times[low]) / (times[high] - times[low]);
        var start = _values[low];
        var end = _values[high];
        if (Path != AnimationPath.Rotation)
            return Vector4.Lerp(start, end, amount);
        // Fast shortest-arc Nlerp when consecutive keys are close (typical 30 fps frames, error < 1e-6);
        // exact Slerp for wide-angle keyframe intervals so glTF LINEAR rotation contract is preserved.
        var dot = Vector4.Dot(start, end);
        if (MathF.Abs(dot) > 0.995f)
        {
            if (dot < 0f)
                end = -end;
            return Vector4.Normalize(Vector4.Lerp(start, end, amount));
        }
        var rotation = Quaternion.Slerp(new Quaternion(start.X, start.Y, start.Z, start.W),
            new Quaternion(end.X, end.Y, end.Z, end.W), amount);
        return new Vector4(rotation.X, rotation.Y, rotation.Z, rotation.W);
    }
}

/// <summary>A named set of joint tracks for one skeleton.</summary>
/// <remarks>
/// Each joint and path has at most one track. Joints and paths without a track keep the pose supplied to
/// <see cref="Sample"/>, normally the skeleton's rest pose. The duration is the last key time across all tracks.
/// </remarks>
public sealed class AnimationClip
{
    private readonly AnimationTrack[] _tracks;

    public AnimationClip(string name, int jointCount, ReadOnlySpan<AnimationTrack> tracks, ClipMotionMetadata? metadata = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (jointCount is <= 0 or > Skeleton.MaximumJoints)
            throw new ArgumentOutOfRangeException(nameof(jointCount));
        var seen = new HashSet<(int, AnimationPath)>();
        var duration = 0f;
        foreach (var track in tracks)
        {
            ArgumentNullException.ThrowIfNull(track, nameof(tracks));
            if (track.Joint >= jointCount)
                throw new ArgumentException($"A track targets joint {track.Joint}, but the skeleton has {jointCount} joints.", nameof(tracks));
            if (!seen.Add((track.Joint, track.Path)))
                throw new ArgumentException($"Joint {track.Joint} has more than one {track.Path} track.", nameof(tracks));
            duration = MathF.Max(duration, track.EndTime);
        }

        Name = name;
        JointCount = jointCount;
        Duration = duration;
        Metadata = metadata;
        _tracks = tracks.ToArray();
    }

    private AnimationClip(string name, int jointCount, float duration, AnimationTrack[] tracks, ClipMotionMetadata? metadata)
    {
        Name = name;
        JointCount = jointCount;
        Duration = duration;
        _tracks = tracks;
        Metadata = metadata;
    }

    public string Name { get; }
    public int JointCount { get; }
    public float Duration { get; }
    public ClipMotionMetadata? Metadata { get; }
    /// <summary>The <see cref="Skeleton.Layout"/> that the clip was made for, or null when its source did not name the joints.</summary>
    public ulong? SkeletonLayout { get; init; }
    public ReadOnlySpan<AnimationTrack> Tracks => _tracks;

    /// <summary>Returns a clip sharing the validated track arrays with updated <see cref="Metadata"/>.</summary>
    public AnimationClip WithMetadata(ClipMotionMetadata? metadata) =>
        ReferenceEquals(Metadata, metadata) ? this : new(Name, JointCount, Duration, _tracks, metadata) { SkeletonLayout = SkeletonLayout };

    /// <summary>Returns a clip that shares the tracks and belongs to another layout with the same joint indices.</summary>
    internal AnimationClip WithLayout(ulong layout) =>
        SkeletonLayout == layout ? this : new(Name, JointCount, Duration, _tracks, Metadata) { SkeletonLayout = layout };

    /// <summary>Maps any finite time to the looping clip interval [0, Duration).</summary>
    public float WrapTime(float time)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(time);
        if (Duration <= 0f)
            return 0f;
        var wrapped = time % Duration;
        return wrapped < 0f ? wrapped + Duration : wrapped;
    }

    /// <summary>Overwrites the animated components of <paramref name="pose"/> with the clip sampled at <paramref name="time"/>.</summary>
    /// <remarks>The time is clip-local and is not wrapped; use <see cref="WrapTime"/> to loop. This method does not allocate.</remarks>
    public void Sample(float time, Span<JointTransform> pose)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(time);
        if (pose.Length != JointCount)
            throw new ArgumentException($"The pose must contain {JointCount} joints.", nameof(pose));
        foreach (var track in _tracks)
        {
            var value = track.Sample(time);
            ref var joint = ref pose[track.Joint];
            joint = track.Path switch
            {
                AnimationPath.Translation => joint with { Translation = new Vector3(value.X, value.Y, value.Z) },
                AnimationPath.Rotation => joint with { Rotation = new Quaternion(value.X, value.Y, value.Z, value.W) },
                _ => joint with { Scale = new Vector3(value.X, value.Y, value.Z) }
            };
        }
    }

    /// <summary>Samples only the tracks belonging to <paramref name="jointIndex"/>, avoiding full-skeleton evaluation.</summary>
    public JointTransform SampleSingleJoint(int jointIndex, float time, in JointTransform restTransform)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(time);
        if ((uint)jointIndex >= (uint)JointCount)
            throw new ArgumentOutOfRangeException(nameof(jointIndex));

        var joint = restTransform;
        foreach (var track in _tracks)
        {
            if (track.Joint != jointIndex)
                continue;
            var value = track.Sample(time);
            joint = track.Path switch
            {
                AnimationPath.Translation => joint with { Translation = new Vector3(value.X, value.Y, value.Z) },
                AnimationPath.Rotation => joint with { Rotation = new Quaternion(value.X, value.Y, value.Z, value.W) },
                _ => joint with { Scale = new Vector3(value.X, value.Y, value.Z) }
            };
        }
        return joint;
    }
}
