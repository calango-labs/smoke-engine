namespace Smoke.Perception;

/// <summary>
/// Fixed-capacity, zero-allocation per-frame acoustic event aggregator that coalesces overlapping stimuli
/// within the same spatial cell (keeping the strongest stimulus) before broadcasting over AI receivers.
/// </summary>
public sealed class FrameAcousticAggregator(float cellSizeMeters = 6f, int capacity = 32)
{
    private readonly SensoryStimulusEvent[] _events = new SensoryStimulusEvent[Math.Max(1, capacity)];
    private readonly float _invCellSize = 1f / MathF.Max(0.5f, cellSizeMeters);
    private int _count;

    public int PendingCount => _count;

    public void Enqueue(in SensoryStimulusEvent stimulus)
    {
        if (stimulus.RadiusMeters <= 0f || stimulus.Intensity <= 0f)
            return;

        var cellX = (int)MathF.Floor(stimulus.Origin.X * _invCellSize);
        var cellZ = (int)MathF.Floor(stimulus.Origin.Z * _invCellSize);
        var score = stimulus.RadiusMeters * stimulus.Intensity;

        for (var i = 0; i < _count; i++)
        {
            ref var existing = ref _events[i];
            if (existing.Channel != stimulus.Channel)
                continue;
            var ex = (int)MathF.Floor(existing.Origin.X * _invCellSize);
            var ez = (int)MathF.Floor(existing.Origin.Z * _invCellSize);
            if (ex == cellX && ez == cellZ)
            {
                if (score > existing.RadiusMeters * existing.Intensity)
                    existing = stimulus;
                return;
            }
        }

        if (_count < _events.Length)
        {
            _events[_count++] = stimulus;
            return;
        }

        var minIndex = 0;
        var minScore = _events[0].RadiusMeters * _events[0].Intensity;
        for (var i = 1; i < _events.Length; i++)
        {
            var s = _events[i].RadiusMeters * _events[i].Intensity;
            if (s < minScore)
            {
                minScore = s;
                minIndex = i;
            }
        }
        if (score > minScore)
            _events[minIndex] = stimulus;
    }

    public int Flush<TReceiver>(Span<TReceiver> receivers) where TReceiver : ISensoryReceiver
    {
        var totalNotified = 0;
        for (var i = 0; i < _count; i++)
            totalNotified += SensoryBroadcast.Dispatch(in _events[i], receivers);
        _count = 0;
        return totalNotified;
    }

    public void Clear() => _count = 0;
}
