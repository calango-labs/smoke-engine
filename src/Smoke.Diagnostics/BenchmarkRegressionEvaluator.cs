using System.Globalization;

namespace Smoke.Diagnostics;

/// <summary>Captured performance and memory metrics for one repeatable workload run.</summary>
public readonly record struct BenchmarkSnapshot(
    string WorkloadName,
    double CpuMeanMs,
    double CpuP95Ms,
    double GpuMeanMs,
    int DrawCalls,
    long AllocatedBytes,
    ulong RetainedVramBytes);

/// <summary>Allowed regression budgets when comparing a candidate snapshot against a baseline.</summary>
public readonly record struct BenchmarkRegressionBudget(
    double MaxCpuMeanRegressionRatio,
    double MaxCpuP95RegressionRatio,
    double MaxGpuMeanRegressionRatio,
    int MaxExtraDrawCalls,
    long MaxAllocatedBytes,
    ulong MaxExtraVramBytes)
{
    public static BenchmarkRegressionBudget Default => new();

    public BenchmarkRegressionBudget()
        : this(
            MaxCpuMeanRegressionRatio: 0.10,
            MaxCpuP95RegressionRatio: 0.15,
            MaxGpuMeanRegressionRatio: 0.10,
            MaxExtraDrawCalls: 2,
            MaxAllocatedBytes: 0,
            MaxExtraVramBytes: 16UL * 1024 * 1024)
    {
    }
}

public enum BenchmarkFailureKind : byte
{
    None = 0,
    CpuMean = 1,
    CpuP95 = 2,
    GpuMean = 3,
    DrawCalls = 4,
    Allocations = 5,
    RetainedVram = 6
}

/// <summary>Result of evaluating candidate metrics against a baseline and regression budget.</summary>
public readonly record struct BenchmarkComparisonResult(
    bool Passed,
    BenchmarkFailureKind FirstFailure,
    double CpuMeanDeltaRatio,
    double CpuP95DeltaRatio,
    double GpuMeanDeltaRatio,
    int DrawCallDelta,
    long AllocatedBytes,
    long VramDeltaBytes);

/// <summary>
/// AOT-safe baseline-vs-candidate benchmark regression evaluator for CPU, GPU, draw call,
/// managed allocation, and retained VRAM budgets.
/// </summary>
public static class BenchmarkRegressionEvaluator
{
    public static BenchmarkComparisonResult Compare(
        in BenchmarkSnapshot baseline,
        in BenchmarkSnapshot candidate,
        in BenchmarkRegressionBudget budget)
    {
        ValidateSnapshot(in baseline);
        ValidateSnapshot(in candidate);
        ThrowIfNotFiniteNonNegative(budget.MaxCpuMeanRegressionRatio);
        ThrowIfNotFiniteNonNegative(budget.MaxCpuP95RegressionRatio);
        ThrowIfNotFiniteNonNegative(budget.MaxGpuMeanRegressionRatio);
        ArgumentOutOfRangeException.ThrowIfNegative(budget.MaxExtraDrawCalls);
        ArgumentOutOfRangeException.ThrowIfNegative(budget.MaxAllocatedBytes);

        var cpuMeanDelta = ComputeDeltaRatio(baseline.CpuMeanMs, candidate.CpuMeanMs);
        var cpuP95Delta = ComputeDeltaRatio(baseline.CpuP95Ms, candidate.CpuP95Ms);
        var gpuMeanDelta = ComputeDeltaRatio(baseline.GpuMeanMs, candidate.GpuMeanMs);
        var drawDelta = candidate.DrawCalls - baseline.DrawCalls;
        var vramDelta = checked((long)candidate.RetainedVramBytes - (long)baseline.RetainedVramBytes);

        var failure = BenchmarkFailureKind.None;
        if (candidate.AllocatedBytes > budget.MaxAllocatedBytes)
            failure = BenchmarkFailureKind.Allocations;
        else if (cpuMeanDelta > budget.MaxCpuMeanRegressionRatio)
            failure = BenchmarkFailureKind.CpuMean;
        else if (cpuP95Delta > budget.MaxCpuP95RegressionRatio)
            failure = BenchmarkFailureKind.CpuP95;
        else if (gpuMeanDelta > budget.MaxGpuMeanRegressionRatio)
            failure = BenchmarkFailureKind.GpuMean;
        else if (drawDelta > budget.MaxExtraDrawCalls)
            failure = BenchmarkFailureKind.DrawCalls;
        else if (vramDelta > (long)budget.MaxExtraVramBytes)
            failure = BenchmarkFailureKind.RetainedVram;

        return new BenchmarkComparisonResult(
            Passed: failure == BenchmarkFailureKind.None,
            FirstFailure: failure,
            CpuMeanDeltaRatio: cpuMeanDelta,
            CpuP95DeltaRatio: cpuP95Delta,
            GpuMeanDeltaRatio: gpuMeanDelta,
            DrawCallDelta: drawDelta,
            AllocatedBytes: candidate.AllocatedBytes,
            VramDeltaBytes: vramDelta);
    }

    public static string FormatSummary(
        in BenchmarkSnapshot baseline,
        in BenchmarkSnapshot candidate,
        in BenchmarkComparisonResult result)
    {
        var status = result.Passed ? "PASS" : $"FAIL({result.FirstFailure})";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{candidate.WorkloadName}: {status} | CPU mean {baseline.CpuMeanMs:F3}->{candidate.CpuMeanMs:F3} ms ({result.CpuMeanDeltaRatio:+0.0%;-0.0%;0.0%}), " +
            $"p95 {baseline.CpuP95Ms:F3}->{candidate.CpuP95Ms:F3} ms ({result.CpuP95DeltaRatio:+0.0%;-0.0%;0.0%}), " +
            $"GPU {baseline.GpuMeanMs:F3}->{candidate.GpuMeanMs:F3} ms ({result.GpuMeanDeltaRatio:+0.0%;-0.0%;0.0%}), " +
            $"draws {baseline.DrawCalls}->{candidate.DrawCalls} ({result.DrawCallDelta:+0;-0;0}), " +
            $"alloc {result.AllocatedBytes} B, VRAM delta {result.VramDeltaBytes / (1024.0 * 1024.0):+0.00;-0.00;0.00} MB");
    }

    private static double ComputeDeltaRatio(double baseline, double candidate)
    {
        if (baseline <= 1e-9)
            return candidate <= 1e-9 ? 0.0 : 1.0;
        return (candidate - baseline) / baseline;
    }

    private static void ValidateSnapshot(in BenchmarkSnapshot snapshot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshot.WorkloadName);
        ThrowIfNotFiniteNonNegative(snapshot.CpuMeanMs);
        ThrowIfNotFiniteNonNegative(snapshot.CpuP95Ms);
        ThrowIfNotFiniteNonNegative(snapshot.GpuMeanMs);
        ArgumentOutOfRangeException.ThrowIfNegative(snapshot.DrawCalls);
        ArgumentOutOfRangeException.ThrowIfNegative(snapshot.AllocatedBytes);
    }

    private static void ThrowIfNotFiniteNonNegative(
        double value,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string? paramName = null)
    {
        if (!double.IsFinite(value) || value < 0.0)
            throw new ArgumentOutOfRangeException(paramName, value, "Value must be finite and non-negative.");
    }
}
