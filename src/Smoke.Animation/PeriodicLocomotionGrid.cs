using Smoke.Extensions;

namespace Smoke.Animation;

/// <summary>One active clip corner and normalized weight produced by <see cref="PeriodicLocomotionGrid.Evaluate"/>.</summary>
public readonly record struct LocomotionGridCorner(AnimationClip Clip, float Weight);

/// <summary>
/// Periodic polar locomotion blend space (angle in degrees [-180, 180] x speed in m/s).
/// Duplicates the +/-180 deg backward seam column so wrapping across backward angles never bleeds through Idle.
/// </summary>
public sealed class PeriodicLocomotionGrid
{
    public const int AngleColumnCount = 9;

    private static readonly float[] AngleColumnsDegrees = [-180f, -135f, -90f, -45f, 0f, 45f, 90f, 135f, 180f];
    private static readonly HumanoidMoveDirection[] ColumnDirections =
    [
        HumanoidMoveDirection.Backward,
        HumanoidMoveDirection.BackwardLeft,
        HumanoidMoveDirection.Left,
        HumanoidMoveDirection.ForwardLeft,
        HumanoidMoveDirection.Forward,
        HumanoidMoveDirection.ForwardRight,
        HumanoidMoveDirection.Right,
        HumanoidMoveDirection.BackwardRight,
        HumanoidMoveDirection.Backward
    ];

    private readonly BlendSpace2D _space;
    private readonly AnimationClip?[] _gridClips;

    public PeriodicLocomotionGrid(ReadOnlySpan<float> speeds, ReadOnlySpan<AnimationClip?[]> rowsBySpeed)
    {
        if (speeds.IsEmpty)
            throw new ArgumentException("At least one speed row is required.", nameof(speeds));
        if (speeds.Length != rowsBySpeed.Length)
            throw new ArgumentException("Speed count must match row count.", nameof(rowsBySpeed));

        for (var i = 0; i < speeds.Length; i++)
        {
            ArgumentOutOfRangeException.ThrowIfNotFinitePositive(speeds[i], nameof(speeds));
            if (i > 0 && speeds[i] <= speeds[i - 1])
                throw new ArgumentException("Speeds must be strictly increasing.", nameof(speeds));
        }

        _space = new BlendSpace2D(AngleColumnsDegrees, speeds);
        _gridClips = new AnimationClip?[AngleColumnCount * speeds.Length];

        for (var y = 0; y < speeds.Length; y++)
        {
            var row = rowsBySpeed[y];
            ArgumentNullException.ThrowIfNull(row, nameof(rowsBySpeed));
            if (row.Length < 8)
                throw new ArgumentException("Each speed row must contain the 8 HumanoidMoveDirection entries.", nameof(rowsBySpeed));

            for (var x = 0; x < AngleColumnCount; x++)
                _gridClips[y * AngleColumnCount + x] = row[(int)ColumnDirections[x]];
        }
    }

    public int SpeedCount => _space.YCount;
    public ReadOnlySpan<float> Speeds => _space.YPositions;

    /// <summary>
    /// Evaluates up to 4 active corners for <paramref name="angleDegrees"/> and <paramref name="speed"/> into <paramref name="corners"/>
    /// (length >= 4), coalescing duplicate clip references and normalizing weights to sum to 1. Allocation-free.
    /// </summary>
    public int Evaluate(float angleDegrees, float speed, Span<LocomotionGridCorner> corners)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(angleDegrees);
        ArgumentOutOfRangeException.ThrowIfNotFinite(speed);
        if (corners.Length < 4)
            throw new ArgumentException("At least 4 corner slots are required.", nameof(corners));

        var wrappedAngle = WrapDegrees(angleDegrees);
        Span<float> rawWeights = stackalloc float[_space.Count];
        _space.Evaluate(wrappedAngle, speed, rawWeights);

        var count = 0;
        var totalWeight = 0f;
        for (var i = 0; i < rawWeights.Length; i++)
        {
            var w = rawWeights[i];
            if (w <= 1e-4f)
                continue;
            var clip = _gridClips[i];
            if (clip is not { Duration: > 1e-4f })
                continue;

            totalWeight += w;
            var merged = false;
            for (var c = 0; c < count; c++)
            {
                if (ReferenceEquals(corners[c].Clip, clip))
                {
                    corners[c] = new LocomotionGridCorner(clip, corners[c].Weight + w);
                    merged = true;
                    break;
                }
            }
            if (!merged && count < 4)
                corners[count++] = new LocomotionGridCorner(clip, w);
        }

        if (count == 0 || totalWeight <= 1e-6f)
            return 0;

        var invTotal = 1f / totalWeight;
        for (var c = 0; c < count; c++)
            corners[c] = new LocomotionGridCorner(corners[c].Clip, corners[c].Weight * invTotal);
        return count;
    }

    /// <summary>
    /// Samples and blends <paramref name="corners"/> at <paramref name="gaitPhase"/> using <paramref name="cornerBuffer"/>
    /// (length >= corners.Length * skeleton.JointCount). Allocation-free.
    /// </summary>
    public static void Sample(
        Skeleton skeleton,
        ReadOnlySpan<LocomotionGridCorner> corners,
        float gaitPhase,
        Span<JointTransform> pose,
        Span<JointTransform> cornerBuffer)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        ArgumentOutOfRangeException.ThrowIfNotFinite(gaitPhase);
        if (corners.IsEmpty)
            return;

        var joints = skeleton.JointCount;
        if (pose.Length != joints)
            throw new ArgumentException($"Pose must contain {joints} joints.", nameof(pose));

        var wrappedPhase = gaitPhase % 1f;
        if (wrappedPhase < 0f)
            wrappedPhase += 1f;

        if (corners.Length == 1)
        {
            skeleton.RestPose.CopyTo(pose);
            var clip = corners[0].Clip;
            clip.Sample(MapClipTime(clip, wrappedPhase), pose);
            return;
        }

        if (cornerBuffer.Length < corners.Length * joints)
            throw new ArgumentException($"Corner buffer requires at least {corners.Length * joints} elements.", nameof(cornerBuffer));

        Span<float> weights = stackalloc float[corners.Length];
        for (var i = 0; i < corners.Length; i++)
        {
            var slice = cornerBuffer.Slice(i * joints, joints);
            skeleton.RestPose.CopyTo(slice);
            var clip = corners[i].Clip;
            clip.Sample(MapClipTime(clip, wrappedPhase), slice);
            weights[i] = corners[i].Weight;
        }

        PoseBlend.Blend(cornerBuffer.Slice(0, corners.Length * joints), weights, pose);
    }

    /// <summary>Computes the weighted stride length in meters across <paramref name="corners"/>.</summary>
    public static float ComputeWeightedStride(
        ReadOnlySpan<LocomotionGridCorner> corners,
        IReadOnlyDictionary<AnimationClip, float>? fallbackStrides = null)
    {
        var weightedStride = 0f;
        var weightSum = 0f;
        foreach (var corner in corners)
        {
            var stride = 0f;
            if (corner.Clip.Metadata is { IsValidated: true, StrideDistanceMeters: > 1e-4f } meta)
                stride = meta.StrideDistanceMeters;
            else if (fallbackStrides?.TryGetValue(corner.Clip, out var measured) == true)
                stride = measured;

            if (stride > 1e-4f)
            {
                weightedStride += stride * corner.Weight;
                weightSum += corner.Weight;
            }
        }
        return weightSum > 1e-4f ? weightedStride / weightSum : 0f;
    }

    private static float MapClipTime(AnimationClip clip, float normalizedPhase)
    {
        if (clip.Metadata is { IsValidated: true } metadata)
        {
            var aligned = normalizedPhase;
            if (metadata.TryGetLeadingContactPhase(FootSide.Left, out var leadPhase))
                aligned = (normalizedPhase + leadPhase) % 1f;
            if (metadata.StrideDistanceMeters > 1e-4f &&
                metadata.TrySampleTimeForDistance(aligned * metadata.StrideDistanceMeters, out var mappedTime))
                return Math.Clamp(mappedTime, 0f, clip.Duration);
            return aligned * clip.Duration;
        }
        return normalizedPhase * clip.Duration;
    }

    private static float WrapDegrees(float angleDegrees)
    {
        var wrapped = (angleDegrees + 180f) % 360f;
        if (wrapped < 0f)
            wrapped += 360f;
        return wrapped - 180f;
    }
}
