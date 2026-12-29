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

        if (outputIndices.IsEmpty || _events.Length == 0)
            return 0;

        var count = 0;
        if (!wrapped)
        {
            if (currentTime <= previousTime)
                return 0;
            var start = FirstIndexGreaterThan(previousTime);
            var end = FirstIndexGreaterThan(currentTime);
            return CopyIndices(start, end, outputIndices, count);
        }

        if (previousTime < duration)
        {
            var tailStart = FirstIndexGreaterThan(previousTime);
            var tailEnd = FirstIndexGreaterThan(duration);
            count = CopyIndices(tailStart, tailEnd, outputIndices, count);
        }

        if (count < outputIndices.Length && currentTime >= 0f)
        {
            var headEnd = FirstIndexGreaterThan(currentTime);
            count = CopyIndices(0, headEnd, outputIndices, count);
        }

        return count;
    }

    internal int EmitTriggered(
        float previousTime,
        float currentTime,
        float duration,
        double wrapCount,
        PoseInjectionSite site,
        string actionName,
        Span<PoseActionEvent> destination)
    {
        if (destination.IsEmpty || _events.Length == 0)
            return 0;

        if (wrapCount < 1.0)
        {
            if (currentTime <= previousTime)
                return 0;
            var start = FirstIndexGreaterThan(previousTime);
            var end = FirstIndexGreaterThan(MathF.Min(currentTime, duration));
            return CopyEvents(start, end, site, actionName, destination, 0);
        }

        var written = 0;

        if (previousTime < duration)
        {
            var tailStart = FirstIndexGreaterThan(previousTime);
            var tailEnd = FirstIndexGreaterThan(duration);
            written = CopyEvents(tailStart, tailEnd, site, actionName, destination, written);
            if (written >= destination.Length)
                return written;
        }

        var fullCycles = wrapCount - 1.0;
        if (fullCycles >= 1.0)
        {
            var cycleEnd = FirstIndexGreaterThan(duration);
            if (cycleEnd > 0)
            {
                var remaining = destination.Length - written;
                var cyclesToEmit = fullCycles >= remaining ? remaining : (int)fullCycles;
                for (var c = 0; c < cyclesToEmit && written < destination.Length; c++)
                    written = CopyEvents(0, cycleEnd, site, actionName, destination, written);
                if (written >= destination.Length)
                    return written;
            }
        }

        if (currentTime >= 0f)
        {
            var headEnd = FirstIndexGreaterThan(MathF.Min(currentTime, duration));
            written = CopyEvents(0, headEnd, site, actionName, destination, written);
        }

        return written;
    }

    private int FirstIndexGreaterThan(float time)
    {
        var events = _events;
        var low = 0;
        var high = events.Length;
        while (low < high)
        {
            var mid = low + ((high - low) >>> 1);
            if (events[mid].Time <= time)
                low = mid + 1;
            else
                high = mid;
        }
        return low;
    }

    private static int CopyIndices(int start, int end, Span<int> outputIndices, int written)
    {
        var remaining = outputIndices.Length - written;
        var count = end - start;
        if (count <= 0 || remaining <= 0)
            return written;
        if (count > remaining)
            count = remaining;
        for (var i = 0; i < count; i++)
            outputIndices[written++] = start + i;
        return written;
    }

    private int CopyEvents(
        int start,
        int end,
        PoseInjectionSite site,
        string actionName,
        Span<PoseActionEvent> destination,
        int written)
    {
        var remaining = destination.Length - written;
        var count = end - start;
        if (count <= 0 || remaining <= 0)
            return written;
        if (count > remaining)
            count = remaining;
        var events = _events;
        for (var i = 0; i < count; i++)
        {
            var ev = events[start + i];
            destination[written++] = new PoseActionEvent(site, actionName, ev.Name, ev.Time);
        }
        return written;
    }
}
