using Smoke.Extensions;

namespace Smoke.Animation;

/// <summary>A named event placed at a clip-local time (e.g., footstep, melee hit frame, reload trigger).</summary>
public readonly record struct AnimationEvent
{
    public AnimationEvent(float time, string name)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(time);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Time = time;
        Name = name;
    }

    public float Time { get; }
    public string Name { get; }
}

/// <summary>Immutable sorted timeline of animation events with allocation-free interval queries.</summary>
public sealed class AnimationEventTrack
{
    private readonly AnimationEvent[] _events;

    public AnimationEventTrack(ReadOnlySpan<AnimationEvent> events)
    {
        _events = events.ToArray();
        Array.Sort(_events, static (a, b) => a.Time.CompareTo(b.Time));
    }

    public ReadOnlySpan<AnimationEvent> Events => _events;

    /// <summary>
    /// Writes indices of events triggered while advancing from <paramref name="previousTime"/> (exclusive)
    /// to <paramref name="currentTime"/> (inclusive). When <paramref name="wrapped"/> is true, also collects
    /// events in <c>(previousTime, duration]</c> and <c>[0, currentTime]</c>.
    /// </summary>
    public int CollectTriggered(float previousTime, float currentTime, float duration, bool wrapped, Span<int> outputIndices)
    {
        if (!float.IsFinite(previousTime) || !float.IsFinite(currentTime) || !float.IsFinite(duration) || duration <= 0f)
            throw new ArgumentOutOfRangeException(nameof(duration), "Times and duration must be finite and duration positive.");

        var count = 0;
        if (!wrapped)
        {
            if (currentTime <= previousTime)
                return 0;
            for (var i = 0; i < _events.Length && count < outputIndices.Length; i++)
            {
                var t = _events[i].Time;
                if (t > previousTime && t <= currentTime)
                    outputIndices[count++] = i;
            }
            return count;
        }

        for (var i = 0; i < _events.Length && count < outputIndices.Length; i++)
        {
            var t = _events[i].Time;
            if (t > previousTime && t <= duration)
                outputIndices[count++] = i;
        }
        for (var i = 0; i < _events.Length && count < outputIndices.Length; i++)
        {
            var t = _events[i].Time;
            if (t >= 0f && t <= currentTime)
                outputIndices[count++] = i;
        }
        return count;
    }
}
