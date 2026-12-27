using Smoke.Extensions;

namespace Smoke.Animation;

/// <summary>
/// Allocation-free gait phase clock synchronized by foot-contact markers (UE5 Sync Group pattern).
/// Maps canonical phase [0, 1) to each clip's local time using validated <see cref="ClipMotionMetadata"/>
/// leading-foot alignment and progression curves when present.
/// </summary>
public struct SyncGroupClock
{
    private float _phase;

    public float Phase => _phase;

    public void Reset(float phase = 0f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(phase);
        _phase = Wrap01(phase);
    }

    /// <summary>Advances canonical gait phase using physical travel distance divided by weighted stride length.</summary>
    public float AdvanceByDistance(float distanceMeters, float weightedStrideMeters)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(distanceMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinite(weightedStrideMeters);
        if (weightedStrideMeters > 1e-4f && distanceMeters > 0f)
            _phase = Wrap01(_phase + distanceMeters / weightedStrideMeters);
        return _phase;
    }

    /// <summary>Advances canonical gait phase using playback rate and clip duration.</summary>
    public float AdvanceByTime(float deltaSeconds, float durationSeconds, float playbackRate = 1f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFinite(durationSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFinite(playbackRate);
        if (durationSeconds > 1e-4f && deltaSeconds > 0f && playbackRate > 0f)
            _phase = Wrap01(_phase + deltaSeconds * playbackRate / durationSeconds);
        return _phase;
    }

    /// <summary>Maps the current canonical phase to a clip's local playback time.</summary>
    public readonly float MapToClipTime(AnimationClip clip, FootSide leaderSide = FootSide.Left)
    {
        ArgumentNullException.ThrowIfNull(clip);
        return MapPhaseToClipTime(clip, _phase, leaderSide);
    }

    public static float MapPhaseToClipTime(AnimationClip clip, float canonicalPhase, FootSide leaderSide = FootSide.Left)
    {
        ArgumentNullException.ThrowIfNull(clip);
        ArgumentOutOfRangeException.ThrowIfNotFinite(canonicalPhase);
        if (clip.Duration <= 1e-4f)
            return 0f;

        var phase = Wrap01(canonicalPhase);
        if (clip.Metadata is { IsValidated: true } metadata)
        {
            if (metadata.TryGetLeadingContactPhase(leaderSide, out var leadPhase))
                phase = Wrap01(phase + leadPhase);
            if (metadata.StrideDistanceMeters > 1e-4f &&
                metadata.TrySampleTimeForDistance(phase * metadata.StrideDistanceMeters, out var mappedTime))
                return Math.Clamp(mappedTime, 0f, clip.Duration);
        }
        return phase * clip.Duration;
    }

    private static float Wrap01(float value)
    {
        var wrapped = value % 1f;
        if (wrapped < 0f)
            wrapped += 1f;
        return wrapped >= 1f ? 0f : wrapped;
    }
}

/// <summary>
/// Allocation-free Distance Matching helpers (UE5 GASP pattern) that map physical start/stop distances
/// to clip local times using offline progression curves in <see cref="ClipMotionMetadata"/>.
/// </summary>
public static class DistanceMatcher
{
    /// <summary>Predicts horizontal stopping distance in meters under constant deceleration (<c>v^2 / (2a)</c>).</summary>
    public static float PredictStoppingDistance(float currentSpeedMetersPerSecond, float decelerationMetersPerSecondSquared)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(currentSpeedMetersPerSecond);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(decelerationMetersPerSecondSquared);
        return (currentSpeedMetersPerSecond * currentSpeedMetersPerSecond) / (2f * decelerationMetersPerSecondSquared);
    }

    /// <summary>
    /// Maps horizontal distance traveled since starting a start/acceleration clip to its matching local time.
    /// </summary>
    public static float SampleStartTime(AnimationClip clip, float distanceTraveledMeters, float fallbackStrideMeters = 1.2f)
    {
        ArgumentNullException.ThrowIfNull(clip);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(distanceTraveledMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(fallbackStrideMeters);
        if (clip.Duration <= 1e-4f)
            return 0f;

        if (clip.Metadata is { IsValidated: true } meta &&
            meta.TrySampleTimeForDistance(distanceTraveledMeters, out var mappedTime))
        {
            return Math.Clamp(mappedTime, 0f, clip.Duration);
        }

        return Math.Clamp(distanceTraveledMeters / fallbackStrideMeters, 0f, 1f) * clip.Duration;
    }

    /// <summary>
    /// Maps remaining physical distance to stop into the matching local time of a stop/deceleration clip,
    /// scrubbing so the clip finishes cleanly when remaining distance hits zero.
    /// </summary>
    public static float SampleStopTime(AnimationClip clip, float remainingDistanceMeters, float fallbackStopDistanceMeters = 1.2f)
    {
        ArgumentNullException.ThrowIfNull(clip);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(remainingDistanceMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(fallbackStopDistanceMeters);
        if (clip.Duration <= 1e-4f)
            return 0f;

        if (clip.Metadata is { IsValidated: true } meta && meta.StrideDistanceMeters > 1e-4f)
        {
            var targetDistance = MathF.Max(0f, meta.StrideDistanceMeters - remainingDistanceMeters);
            if (meta.TrySampleTimeForDistance(targetDistance, out var mappedTime))
                return Math.Clamp(mappedTime, 0f, clip.Duration);
        }

        var progress = 1f - Math.Clamp(remainingDistanceMeters / fallbackStopDistanceMeters, 0f, 1f);
        return progress * clip.Duration;
    }
}
