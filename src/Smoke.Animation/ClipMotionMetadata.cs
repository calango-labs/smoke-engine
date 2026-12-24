using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Animation;

/// <summary>Bipedal foot side for contact curves and phase alignment.</summary>
public enum FootSide : byte
{
    Left = 0,
    Right = 1
}

/// <summary>Active sole region during a grounded foot contact interval.</summary>
public enum FootContactRegion : byte
{
    None = 0,
    Heel = 1,
    Sole = 2,
    Toe = 3
}

/// <summary>
/// Normalized phase interval [0, 1] during which one foot is planted on a support surface.
/// If <see cref="StartPhase"/> is greater than <see cref="EndPhase"/>, the interval wraps across the loop seam.
/// </summary>
public readonly record struct FootContactInterval(
    FootSide Side,
    FootContactRegion Region,
    float StartPhase,
    float EndPhase,
    float Confidence);

/// <summary>
/// Authored or validated offline motion metadata attached to an <see cref="AnimationClip"/>:
/// progression curve, stride length, average velocity, and foot contact intervals.
/// </summary>
public sealed class ClipMotionMetadata
{
    private readonly float[] _progressionTimes;
    private readonly float[] _progressionDistances;
    private readonly FootContactInterval[] _footContacts;

    public ClipMotionMetadata(
        bool isValidated,
        float strideDistanceMeters,
        Vector3 averageVelocity,
        ReadOnlySpan<float> progressionTimes,
        ReadOnlySpan<float> progressionDistances,
        ReadOnlySpan<FootContactInterval> footContacts)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(strideDistanceMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinite(averageVelocity);
        if (progressionTimes.Length != progressionDistances.Length)
            throw new ArgumentException("Progression times and distances must have the same length.", nameof(progressionDistances));

        for (var i = 0; i < progressionTimes.Length; i++)
        {
            ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(progressionTimes[i], nameof(progressionTimes));
            ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(progressionDistances[i], nameof(progressionDistances));
            if (i > 0)
            {
                if (progressionTimes[i] <= progressionTimes[i - 1])
                    throw new ArgumentException("Progression times must be strictly increasing.", nameof(progressionTimes));
                if (progressionDistances[i] < progressionDistances[i - 1])
                    throw new ArgumentException("Progression distances must be monotonic non-decreasing.", nameof(progressionDistances));
            }
        }

        foreach (var contact in footContacts)
        {
            if (!Enum.IsDefined(contact.Side))
                throw new ArgumentOutOfRangeException(nameof(footContacts), "Invalid foot side.");
            if (!Enum.IsDefined(contact.Region) || contact.Region == FootContactRegion.None)
                throw new ArgumentOutOfRangeException(nameof(footContacts), "Foot contact region must be Heel, Sole, or Toe.");
            ArgumentOutOfRangeException.ThrowIfNotInRange(contact.StartPhase, 0f, 1f, nameof(footContacts));
            ArgumentOutOfRangeException.ThrowIfNotInRange(contact.EndPhase, 0f, 1f, nameof(footContacts));
            ArgumentOutOfRangeException.ThrowIfNotNormalized(contact.Confidence, nameof(footContacts));
        }

        IsValidated = isValidated;
        StrideDistanceMeters = strideDistanceMeters;
        AverageVelocity = averageVelocity;
        _progressionTimes = progressionTimes.ToArray();
        _progressionDistances = progressionDistances.ToArray();
        _footContacts = footContacts.ToArray();
    }

    public bool IsValidated { get; }
    public float StrideDistanceMeters { get; }
    public Vector3 AverageVelocity { get; }
    public ReadOnlySpan<float> ProgressionTimes => _progressionTimes;
    public ReadOnlySpan<float> ProgressionDistances => _progressionDistances;
    public ReadOnlySpan<FootContactInterval> FootContacts => _footContacts;

    /// <summary>Samples cumulative horizontal progression distance in meters at <paramref name="time"/>.</summary>
    public bool TrySampleDistance(float time, out float distance)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(time);
        if (_progressionTimes.Length == 0)
        {
            distance = 0f;
            return false;
        }
        if (time <= _progressionTimes[0])
        {
            distance = _progressionDistances[0];
            return true;
        }
        if (time >= _progressionTimes[^1])
        {
            distance = _progressionDistances[^1];
            return true;
        }

        var low = 0;
        var high = _progressionTimes.Length - 1;
        while (high - low > 1)
        {
            var mid = (low + high) >>> 1;
            if (_progressionTimes[mid] <= time)
                low = mid;
            else
                high = mid;
        }
        var span = _progressionTimes[high] - _progressionTimes[low];
        var t = span > 1e-6f ? (time - _progressionTimes[low]) / span : 0f;
        distance = _progressionDistances[low] + (_progressionDistances[high] - _progressionDistances[low]) * t;
        return true;
    }

    /// <summary>Inverts the monotonic progression curve to find the clip time corresponding to <paramref name="distance"/>.</summary>
    public bool TrySampleTimeForDistance(float distance, out float time)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(distance);
        if (_progressionDistances.Length == 0)
        {
            time = 0f;
            return false;
        }
        if (distance <= _progressionDistances[0])
        {
            time = _progressionTimes[0];
            return true;
        }
        if (distance >= _progressionDistances[^1])
        {
            time = _progressionTimes[^1];
            return true;
        }

        // Find the smallest index where distance <= progressionDistances[high] so plateaus map deterministically.
        var low = 0;
        var high = _progressionDistances.Length - 1;
        while (high - low > 1)
        {
            var mid = (low + high) >>> 1;
            if (_progressionDistances[mid] < distance)
                low = mid;
            else
                high = mid;
        }
        var delta = _progressionDistances[high] - _progressionDistances[low];
        var t = delta > 1e-6f ? (distance - _progressionDistances[low]) / delta : 0f;
        time = _progressionTimes[low] + (_progressionTimes[high] - _progressionTimes[low]) * t;
        return true;
    }

    /// <summary>
    /// Evaluates the strongest active contact region and smooth edge-ramped weight for <paramref name="side"/>
    /// at <paramref name="normalizedPhase"/>. Allocation-free.
    /// </summary>
    public FootContactRegion GetContactRegion(FootSide side, float normalizedPhase, out float weight, float edgeFadePhase = 0.04f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(normalizedPhase);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(edgeFadePhase);

        var phase = normalizedPhase % 1f;
        if (phase < 0f)
            phase += 1f;

        var bestRegion = FootContactRegion.None;
        var bestWeight = 0f;

        foreach (var contact in _footContacts)
        {
            if (contact.Side != side || contact.Confidence <= 0f)
                continue;

            float duration;
            float fromStart;
            float fromEnd;
            if (contact.StartPhase <= contact.EndPhase)
            {
                if (phase < contact.StartPhase || phase > contact.EndPhase)
                    continue;
                duration = contact.EndPhase - contact.StartPhase;
                fromStart = phase - contact.StartPhase;
                fromEnd = contact.EndPhase - phase;
            }
            else
            {
                if (phase < contact.StartPhase && phase > contact.EndPhase)
                    continue;
                duration = (1f - contact.StartPhase) + contact.EndPhase;
                fromStart = phase >= contact.StartPhase
                    ? phase - contact.StartPhase
                    : (1f - contact.StartPhase) + phase;
                fromEnd = phase <= contact.EndPhase
                    ? contact.EndPhase - phase
                    : (1f - phase) + contact.EndPhase;
            }

            if (duration <= 1e-6f)
                continue;

            var fade = MathF.Min(edgeFadePhase, duration * 0.5f);
            var edgeWeight = fade > 1e-6f
                ? Math.Clamp(MathF.Min(fromStart, fromEnd) / fade, 0f, 1f)
                : 1f;
            var candidateWeight = edgeWeight * contact.Confidence;
            if (candidateWeight > bestWeight)
            {
                bestWeight = candidateWeight;
                bestRegion = contact.Region;
            }
        }

        weight = bestWeight;
        return bestRegion;
    }

    /// <summary>Returns the start phase of the earliest contact interval for <paramref name="side"/>, if present.</summary>
    public bool TryGetLeadingContactPhase(FootSide side, out float phase)
    {
        var found = false;
        var earliest = float.PositiveInfinity;
        foreach (var contact in _footContacts)
        {
            if (contact.Side == side && contact.StartPhase < earliest)
            {
                earliest = contact.StartPhase;
                found = true;
            }
        }
        phase = found ? earliest : 0f;
        return found;
    }
}
