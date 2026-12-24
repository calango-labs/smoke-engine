using Xunit;

namespace Smoke.Diagnostics.Tests;

public sealed class BenchmarkRegressionEvaluatorTests
{
    [Fact]
    public void EvaluatorAcceptsWithinBudgetAndFlagsEachRegressionKind()
    {
        var baseline = new BenchmarkSnapshot(
            "RegionalTravel",
            CpuMeanMs: 2.0,
            CpuP95Ms: 2.5,
            GpuMeanMs: 5.0,
            DrawCalls: 120,
            AllocatedBytes: 0,
            RetainedVramBytes: 256UL * 1024 * 1024);

        var budget = new BenchmarkRegressionBudget();

        var improved = baseline with { CpuMeanMs = 1.8, GpuMeanMs = 4.6, DrawCalls = 115 };
        var ok = BenchmarkRegressionEvaluator.Compare(in baseline, in improved, in budget);
        Assert.True(ok.Passed);
        Assert.Equal(BenchmarkFailureKind.None, ok.FirstFailure);
        Assert.Contains("PASS", BenchmarkRegressionEvaluator.FormatSummary(in baseline, in improved, in ok));

        var allocFail = BenchmarkRegressionEvaluator.Compare(in baseline, baseline with { AllocatedBytes = 64 }, in budget);
        Assert.False(allocFail.Passed);
        Assert.Equal(BenchmarkFailureKind.Allocations, allocFail.FirstFailure);

        var cpuFail = BenchmarkRegressionEvaluator.Compare(in baseline, baseline with { CpuMeanMs = 2.5 }, in budget);
        Assert.False(cpuFail.Passed);
        Assert.Equal(BenchmarkFailureKind.CpuMean, cpuFail.FirstFailure);

        var gpuFail = BenchmarkRegressionEvaluator.Compare(in baseline, baseline with { GpuMeanMs = 6.0 }, in budget);
        Assert.False(gpuFail.Passed);
        Assert.Equal(BenchmarkFailureKind.GpuMean, gpuFail.FirstFailure);

        var drawFail = BenchmarkRegressionEvaluator.Compare(in baseline, baseline with { DrawCalls = 125 }, in budget);
        Assert.False(drawFail.Passed);
        Assert.Equal(BenchmarkFailureKind.DrawCalls, drawFail.FirstFailure);

        var vramFail = BenchmarkRegressionEvaluator.Compare(
            in baseline,
            baseline with { RetainedVramBytes = baseline.RetainedVramBytes + 32UL * 1024 * 1024 },
            in budget);
        Assert.False(vramFail.Passed);
        Assert.Equal(BenchmarkFailureKind.RetainedVram, vramFail.FirstFailure);
    }
}
