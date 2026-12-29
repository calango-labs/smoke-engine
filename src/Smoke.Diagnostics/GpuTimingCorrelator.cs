namespace Smoke.Diagnostics;

/// <summary>Outcome of submitting one completed GPU timestamp sample to <see cref="GpuTimingCorrelator"/>.</summary>
public enum GpuSampleOutcome : byte
{
    Accepted = 0,
    Duplicate = 1,
    DiscardedWarmupOrOutOfRange = 2,
    DiscardedInvalid = 3
}

/// <summary>Accounting of requested, valid, duplicate, discarded, and missing GPU timestamp samples.</summary>
public readonly record struct GpuTimingSampleAccounting(
    int RequestedSamples,
    int ValidSamples,
    int DuplicateSamples,
    int DiscardedSamples,
    int MissingSamples);

/// <summary>Aggregated GPU timing summary correlated to presented frames.</summary>
/// <remarks>
/// <see cref="EstimatedPostMs"/> is a computed residual (<c>max(0, total - shadow - scene)</c>),
/// not an independent GPU timestamp of UI, bloom, or lighting passes.
/// </remarks>
public readonly record struct GpuTimingSummary(
    GpuTimingSampleAccounting Accounting,
    SampleDistributionSummary? TotalMs,
    SampleDistributionSummary? ShadowMs,
    SampleDistributionSummary? SceneMs,
    SampleDistributionSummary? EstimatedPostMs,
    string? UnavailableReason = null);

/// <summary>
/// Correlates asynchronous GPU timestamp results with their presented frame indices within an explicit
/// measurement window, preventing stale <c>LastCompletedGpuTiming</c> recycling and separating warmup from measured frames.
/// </summary>
public sealed class GpuTimingCorrelator
{
    private readonly ulong _measureStartPresent;
    private readonly ulong _measureEndPresent;
    private readonly bool[] _seen;
    private readonly double[] _totalMs;
    private readonly double[] _shadowMs;
    private readonly double[] _sceneMs;
    private readonly double[] _estimatedPostMs;
    private ulong _lastObservedPresent;
    private bool _hasObservedAny;

    public GpuTimingCorrelator(ulong measureStartPresent, int measuredFrameCount)
    {
        if (measureStartPresent == 0)
            throw new ArgumentOutOfRangeException(nameof(measureStartPresent), "Presented frame index must be >= 1.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(measuredFrameCount);

        _measureStartPresent = measureStartPresent;
        _measureEndPresent = measureStartPresent + (ulong)measuredFrameCount - 1UL;
        _seen = new bool[measuredFrameCount];
        _totalMs = new double[measuredFrameCount];
        _shadowMs = new double[measuredFrameCount];
        _sceneMs = new double[measuredFrameCount];
        _estimatedPostMs = new double[measuredFrameCount];
    }

    public ulong MeasureStartPresent => _measureStartPresent;
    public ulong MeasureEndPresent => _measureEndPresent;
    public int RequestedSamples { get; private set; }
    public int ValidSamples { get; private set; }
    public int DuplicateSamples { get; private set; }
    public int DiscardedSamples { get; private set; }
    public int MissingSamples => Math.Max(0, RequestedSamples - ValidSamples);

    /// <summary>Marks that a measured frame was successfully presented with GPU timing active.</summary>
    public void RecordMeasuredPresent(ulong presentedFrameIndex)
    {
        if (presentedFrameIndex < _measureStartPresent || presentedFrameIndex > _measureEndPresent)
            return;
        if (RequestedSamples < _seen.Length)
            RequestedSamples++;
    }

    /// <summary>
    /// Observes a completed GPU timing result (e.g. from <c>LastCompletedGpuTiming</c> or <c>CompleteGpuTiming</c>).
    /// Duplicate presents are never recycled as new samples; warmup and post-window presents are discarded and counted.
    /// </summary>
    public GpuSampleOutcome Observe(ulong present, double totalMilliseconds, double shadowMilliseconds, double sceneMilliseconds)
    {
        if (present == 0)
        {
            DiscardedSamples++;
            return GpuSampleOutcome.DiscardedInvalid;
        }

        if (present < _measureStartPresent || present > _measureEndPresent)
        {
            if (_hasObservedAny && present == _lastObservedPresent)
            {
                DuplicateSamples++;
                return GpuSampleOutcome.Duplicate;
            }

            _hasObservedAny = true;
            _lastObservedPresent = present;
            DiscardedSamples++;
            return GpuSampleOutcome.DiscardedWarmupOrOutOfRange;
        }

        var slot = (int)(present - _measureStartPresent);
        if (_seen[slot])
        {
            DuplicateSamples++;
            return GpuSampleOutcome.Duplicate;
        }

        _seen[slot] = true;
        _hasObservedAny = true;
        _lastObservedPresent = present;

        if (!double.IsFinite(totalMilliseconds) || totalMilliseconds < 0.0 ||
            !double.IsFinite(shadowMilliseconds) || shadowMilliseconds < 0.0 ||
            !double.IsFinite(sceneMilliseconds) || sceneMilliseconds < 0.0)
        {
            DiscardedSamples++;
            return GpuSampleOutcome.DiscardedInvalid;
        }

        var index = ValidSamples++;
        _totalMs[index] = totalMilliseconds;
        _shadowMs[index] = shadowMilliseconds;
        _sceneMs[index] = sceneMilliseconds;
        _estimatedPostMs[index] = Math.Max(0.0, totalMilliseconds - shadowMilliseconds - sceneMilliseconds);
        return GpuSampleOutcome.Accepted;
    }

    /// <summary>Summarizes all accepted GPU timestamp samples without mutating internal accounting.</summary>
    public GpuTimingSummary Summarize(string? unavailableReason = null)
    {
        var accounting = new GpuTimingSampleAccounting(
            RequestedSamples: RequestedSamples,
            ValidSamples: ValidSamples,
            DuplicateSamples: DuplicateSamples,
            DiscardedSamples: DiscardedSamples,
            MissingSamples: MissingSamples);

        if (ValidSamples == 0)
        {
            return new GpuTimingSummary(
                Accounting: accounting,
                TotalMs: null,
                ShadowMs: null,
                SceneMs: null,
                EstimatedPostMs: null,
                UnavailableReason: unavailableReason ?? "No valid GPU timestamp samples were collected in the measured window.");
        }

        return new GpuTimingSummary(
            Accounting: accounting,
            TotalMs: SummarizePrefix(_totalMs, ValidSamples),
            ShadowMs: SummarizePrefix(_shadowMs, ValidSamples),
            SceneMs: SummarizePrefix(_sceneMs, ValidSamples),
            EstimatedPostMs: SummarizePrefix(_estimatedPostMs, ValidSamples),
            UnavailableReason: unavailableReason);
    }

    private static SampleDistributionSummary SummarizePrefix(double[] source, int count)
    {
        var copy = new double[count];
        Array.Copy(source, copy, count);
        FrameSampleStatistics.TrySummarize(copy, out var summary);
        return summary;
    }
}
