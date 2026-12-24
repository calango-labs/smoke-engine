namespace Smoke.Diagnostics;

/// <summary>Statistics for a measurement window. Percentiles sort the supplied samples in place.</summary>
public static class FrameSampleStatistics
{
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
}
