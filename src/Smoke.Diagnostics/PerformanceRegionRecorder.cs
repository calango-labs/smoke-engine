using System.Diagnostics;

namespace Smoke.Diagnostics;

/// <summary>Lightweight token returned by <see cref="PerformanceRegionRecorder.BeginRegion"/>.</summary>
public readonly record struct PerformanceRegionToken(int RegionIndex, long StartTicks, long StartAllocatedBytes);

/// <summary>Summarized elapsed wall-clock timings and optional thread allocations for one opt-in region.</summary>
public readonly record struct PerformanceRegionSummary(
    string Name,
    string Scope,
    string Unit,
    SampleDistributionSummary Distribution,
    long? ThreadAllocatedBytesTotal,
    double? ThreadAllocatedBytesMean);

/// <summary>
/// Opt-in, pre-allocated region timer for measuring elapsed wall-clock intervals (via <see cref="Stopwatch"/>)
/// and optional synchronous current-thread managed allocations without allocating during the measured window.
/// </summary>
/// <remarks>
/// Regions measure elapsed wall time, not CPU utilization. Do not sum inclusive or concurrent regions.
/// </remarks>
public sealed class PerformanceRegionRecorder
{
    private readonly string[] _names;
    private readonly string[] _scopes;
    private readonly double[][] _samplesMs;
    private readonly int[] _counts;
    private readonly long[] _allocatedBytes;
    private readonly bool _measureThreadAllocations;

    public PerformanceRegionRecorder(
        ReadOnlySpan<string> regionNames,
        int maxSamplesPerRegion,
        bool measureThreadAllocations = false,
        string defaultScope = "elapsed-wall-time")
    {
        if (regionNames.IsEmpty)
            throw new ArgumentException("At least one region name must be configured before measurement.", nameof(regionNames));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSamplesPerRegion);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultScope);

        _names = new string[regionNames.Length];
        _scopes = new string[regionNames.Length];
        _samplesMs = new double[regionNames.Length][];
        _counts = new int[regionNames.Length];
        _allocatedBytes = new long[regionNames.Length];
        _measureThreadAllocations = measureThreadAllocations;

        for (var i = 0; i < regionNames.Length; i++)
        {
            var name = regionNames[i];
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            for (var j = 0; j < i; j++)
            {
                if (string.Equals(_names[j], name, StringComparison.Ordinal))
                    throw new ArgumentException($"Duplicate region label '{name}'.", nameof(regionNames));
            }

            _names[i] = name;
            _scopes[i] = defaultScope;
            _samplesMs[i] = new double[maxSamplesPerRegion];
        }
    }

    public int RegionCount => _names.Length;
    public bool MeasureThreadAllocations => _measureThreadAllocations;

    public string GetRegionName(int regionIndex) => _names[regionIndex];
    public int GetSampleCount(int regionIndex) => _counts[regionIndex];

    public void Reset()
    {
        Array.Clear(_counts);
        Array.Clear(_allocatedBytes);
    }

    public PerformanceRegionToken BeginRegion(int regionIndex)
    {
        if ((uint)regionIndex >= (uint)_names.Length)
            throw new ArgumentOutOfRangeException(nameof(regionIndex));

        var alloc = _measureThreadAllocations ? GC.GetAllocatedBytesForCurrentThread() : 0L;
        return new PerformanceRegionToken(regionIndex, Stopwatch.GetTimestamp(), alloc);
    }

    public void EndRegion(in PerformanceRegionToken token)
    {
        var endTicks = Stopwatch.GetTimestamp();
        var endAlloc = _measureThreadAllocations ? GC.GetAllocatedBytesForCurrentThread() : 0L;
        var index = token.RegionIndex;
        var count = _counts[index];
        var buffer = _samplesMs[index];
        if (count >= buffer.Length)
            throw new InvalidOperationException($"Region '{_names[index]}' exceeded its configured sample capacity ({buffer.Length}).");

        var elapsedMs = Stopwatch.GetElapsedTime(token.StartTicks, endTicks).TotalMilliseconds;
        buffer[count] = elapsedMs >= 0.0 ? elapsedMs : 0.0;
        _counts[index] = count + 1;
        if (_measureThreadAllocations)
        {
            var delta = endAlloc - token.StartAllocatedBytes;
            if (delta > 0)
                _allocatedBytes[index] += delta;
        }
    }

    /// <summary>Records an already-measured elapsed interval in milliseconds (e.g. from renderer frame stats).</summary>
    public void RecordMilliseconds(int regionIndex, double elapsedMilliseconds, long threadAllocatedBytes = 0)
    {
        if ((uint)regionIndex >= (uint)_names.Length)
            throw new ArgumentOutOfRangeException(nameof(regionIndex));
        if (!double.IsFinite(elapsedMilliseconds) || elapsedMilliseconds < 0.0)
            throw new ArgumentOutOfRangeException(nameof(elapsedMilliseconds), elapsedMilliseconds, "Elapsed milliseconds must be finite and non-negative.");

        var count = _counts[regionIndex];
        var buffer = _samplesMs[regionIndex];
        if (count >= buffer.Length)
            throw new InvalidOperationException($"Region '{_names[regionIndex]}' exceeded its configured sample capacity ({buffer.Length}).");

        buffer[count] = elapsedMilliseconds;
        _counts[regionIndex] = count + 1;
        if (_measureThreadAllocations && threadAllocatedBytes > 0)
            _allocatedBytes[regionIndex] += threadAllocatedBytes;
    }

    public bool TrySummarizeRegion(int regionIndex, out PerformanceRegionSummary summary)
    {
        if ((uint)regionIndex >= (uint)_names.Length)
            throw new ArgumentOutOfRangeException(nameof(regionIndex));

        var count = _counts[regionIndex];
        if (count == 0)
        {
            summary = default;
            return false;
        }

        var scratch = new double[count];
        Array.Copy(_samplesMs[regionIndex], scratch, count);
        FrameSampleStatistics.TrySummarize(scratch, out var distribution);

        long? allocTotal = _measureThreadAllocations ? _allocatedBytes[regionIndex] : null;
        double? allocMean = _measureThreadAllocations ? (double)_allocatedBytes[regionIndex] / count : null;

        summary = new PerformanceRegionSummary(
            Name: _names[regionIndex],
            Scope: _scopes[regionIndex],
            Unit: "ms",
            Distribution: distribution,
            ThreadAllocatedBytesTotal: allocTotal,
            ThreadAllocatedBytesMean: allocMean);
        return true;
    }

    public List<PerformanceRegionSummary> SummarizeAll()
    {
        var results = new List<PerformanceRegionSummary>(_names.Length);
        for (var i = 0; i < _names.Length; i++)
        {
            if (TrySummarizeRegion(i, out var summary))
                results.Add(summary);
        }
        return results;
    }
}
