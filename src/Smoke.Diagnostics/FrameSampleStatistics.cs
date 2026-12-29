namespace Smoke.Diagnostics;

/// <summary>Descriptive statistics for a finite set of numeric samples.</summary>
public readonly record struct SampleDistributionSummary(
    int Count,
    double Mean,
    double Min,
    double P50,
    double P95,
    double P99,
    double Max,
    double StandardDeviation,
    bool PercentilesLowConfidence);

/// <summary>Statistics for a measurement window. Percentiles sort the supplied samples in place.</summary>
public static class FrameSampleStatistics
{
    /// <summary>Minimum sample count before p95/p99 percentiles are considered representative.</summary>
    public const int LowConfidenceSampleThreshold = 20;

    public static (double Mean, double P95) MeanAndP95(Span<double> samples)
    {
        var count = samples.Length;
        if (count == 0)
            return (0.0, 0.0);

        var sum = 0.0;
        for (var i = 0; i < count; i++)
            sum += samples[i];
        samples.Sort();
        var p95Idx = Math.Clamp((int)Math.Ceiling(count * 0.95) - 1, 0, count - 1);
        return (sum / count, samples[p95Idx]);
    }

    /// <summary>
    /// Computes count, mean, min, p50, p95, p99, max and standard deviation in place.
    /// Returns <c>null</c> when <paramref name="samples"/> is empty.
    /// Throws <see cref="ArgumentOutOfRangeException"/> if any sample is non-finite.
    /// </summary>
    public static SampleDistributionSummary? Summarize(Span<double> samples) =>
        TrySummarize(samples, out var summary) ? summary : null;

    /// <summary>
    /// Computes distribution statistics in place using the repository nearest-rank percentile convention.
    /// Returns <c>false</c> when <paramref name="samples"/> is empty.
    /// </summary>
    public static bool TrySummarize(Span<double> samples, out SampleDistributionSummary summary)
    {
        var count = samples.Length;
        if (count == 0)
        {
            summary = default;
            return false;
        }

        double sum = 0.0;
        for (var i = 0; i < count; i++)
        {
            var value = samples[i];
            if (!double.IsFinite(value))
                throw new ArgumentOutOfRangeException(nameof(samples), value, "Samples must be finite numbers.");
            sum += value;
        }

        var mean = sum / count;
        double sumSquaredDiff = 0.0;
        for (var i = 0; i < count; i++)
        {
            var diff = samples[i] - mean;
            sumSquaredDiff += diff * diff;
        }

        var stdDev = count > 1 ? Math.Sqrt(sumSquaredDiff / (count - 1)) : 0.0;
        samples.Sort();

        summary = new SampleDistributionSummary(
            Count: count,
            Mean: mean,
            Min: samples[0],
            P50: Percentile(samples, 0.50),
            P95: Percentile(samples, 0.95),
            P99: Percentile(samples, 0.99),
            Max: samples[count - 1],
            StandardDeviation: stdDev,
            PercentilesLowConfidence: count < LowConfidenceSampleThreshold);
        return true;
    }

    /// <summary>Nearest-rank percentile matching <see cref="FrameTimings"/> and <see cref="MeanAndP95"/>.</summary>
    public static double Percentile(ReadOnlySpan<double> sortedSamples, double percentile)
    {
        if (sortedSamples.IsEmpty)
            throw new ArgumentException("Cannot compute a percentile for an empty sample set.", nameof(sortedSamples));
        if (!double.IsFinite(percentile) || percentile < 0.0 || percentile > 1.0)
            throw new ArgumentOutOfRangeException(nameof(percentile), percentile, "Percentile must be within [0, 1].");

        var index = Math.Clamp((int)Math.Ceiling(sortedSamples.Length * percentile) - 1, 0, sortedSamples.Length - 1);
        return sortedSamples[index];
    }
}
