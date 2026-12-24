using System.Diagnostics;

namespace Smoke.Diagnostics;

/// <summary>Summary statistics for a set of frame durations in milliseconds.</summary>
public readonly record struct FrameTimingSummary(
    double MeanMilliseconds,
    double MinMilliseconds,
    double P95Milliseconds,
    double P99Milliseconds,
    double MaxMilliseconds,
    int SampleCount);

/// <summary>Collects a fixed number of CPU frame durations measured in Stopwatch ticks.</summary>
public sealed class FrameTimings
{
    private readonly long[] _elapsedTicks;

    public FrameTimings(int sampleCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleCount);
        _elapsedTicks = new long[sampleCount];
    }

    public int Count { get; private set; }
    public bool IsComplete => Count == _elapsedTicks.Length;

    public static double ToMilliseconds(long elapsedTicks) => elapsedTicks * (1000.0 / Stopwatch.Frequency);

    public void Record(long elapsedTicks)
    {
        if (IsComplete)
            throw new InvalidOperationException("All frame samples have been recorded.");
        ArgumentOutOfRangeException.ThrowIfNegative(elapsedTicks);
        _elapsedTicks[Count++] = elapsedTicks;
    }

    public (double MeanMilliseconds, double P95Milliseconds) Summarize()
    {
        var summary = SummarizeExtended();
        return (summary.MeanMilliseconds, summary.P95Milliseconds);
    }

    /// <summary>Computes mean, min, p95, p99 and max in milliseconds without mutating the recorded sample order.</summary>
    public FrameTimingSummary SummarizeExtended()
    {
        if (!IsComplete)
            throw new InvalidOperationException("Frame samples are still being recorded.");

        var sorted = new long[Count];
        Array.Copy(_elapsedTicks, sorted, Count);
        double totalTicks = 0;
        foreach (var elapsedTicks in sorted)
            totalTicks += elapsedTicks;

        Array.Sort(sorted);
        var p95Rank = (int)Math.Ceiling(Count * 0.95);
        var p99Rank = (int)Math.Ceiling(Count * 0.99);
        var millisecondsPerTick = 1000.0 / Stopwatch.Frequency;
        return new FrameTimingSummary(
            totalTicks / Count * millisecondsPerTick,
            sorted[0] * millisecondsPerTick,
            sorted[p95Rank - 1] * millisecondsPerTick,
            sorted[p99Rank - 1] * millisecondsPerTick,
            sorted[^1] * millisecondsPerTick,
            Count);
    }
}

/// <summary>Fixed-capacity ring buffer of recent frame durations for live diagnostics and HUDs.</summary>
public sealed class RollingFrameTimings
{
    private readonly long[] _samples;
    private int _next;
    private int _count;

    public RollingFrameTimings(int capacity = 120)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _samples = new long[capacity];
    }

    public int Count => _count;

    public void Record(long elapsedTicks)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(elapsedTicks);
        _samples[_next] = elapsedTicks;
        _next = (_next + 1) % _samples.Length;
        if (_count < _samples.Length)
            _count++;
    }

    public void Reset()
    {
        _next = 0;
        _count = 0;
    }

    public double MeanMilliseconds()
    {
        if (_count == 0)
            return 0;
        double total = 0;
        for (var i = 0; i < _count; i++)
            total += _samples[i];
        return total / _count * (1000.0 / Stopwatch.Frequency);
    }

    public double P95Milliseconds(Span<long> scratch)
    {
        if (_count == 0)
            return 0;
        var sorted = scratch[.._count];
        _samples.AsSpan(0, _count).CopyTo(sorted);
        sorted.Sort();
        return FrameTimings.ToMilliseconds(sorted[(int)Math.Ceiling(_count * 0.95) - 1]);
    }
}
