namespace Smoke.Diagnostics;

/// <summary>Snapshot of driver-estimated usage and budget for one GPU memory heap.</summary>
public readonly record struct MemoryHeapSample(int HeapIndex, bool DeviceLocal, ulong SizeBytes, ulong BudgetBytes, ulong UsageBytes);

/// <summary>Aggregated peak usage observed for one GPU memory heap across sampled frames.</summary>
public readonly record struct MemoryHeapPeak(int HeapIndex, bool DeviceLocal, ulong SizeBytes, ulong PeakUsageBytes, ulong PeakBudgetBytes);

/// <summary>Tracks peak GPU memory heap usage and driver-reported budget across frames.</summary>
public sealed class MemoryBudgetTracker
{
    private readonly MemoryHeapPeak[] _peaks;
    private int _heapCount;

    public MemoryBudgetTracker(int maxHeaps = 16)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxHeaps);
        _peaks = new MemoryHeapPeak[maxHeaps];
    }

    public int SampleCount { get; private set; }
    public bool Supported => SampleCount > 0;
    public ReadOnlySpan<MemoryHeapPeak> Peaks => _peaks.AsSpan(0, _heapCount);

    public void Record(ReadOnlySpan<MemoryHeapSample> samples)
    {
        if (samples.IsEmpty)
            return;
        SampleCount++;
        var count = Math.Min(samples.Length, _peaks.Length);
        if (count > _heapCount)
            _heapCount = count;
        for (var i = 0; i < count; i++)
        {
            var sample = samples[i];
            var previous = _peaks[i];
            _peaks[i] = new MemoryHeapPeak(
                sample.HeapIndex,
                sample.DeviceLocal,
                sample.SizeBytes,
                Math.Max(previous.PeakUsageBytes, sample.UsageBytes),
                Math.Max(previous.PeakBudgetBytes, sample.BudgetBytes));
        }
    }
}
