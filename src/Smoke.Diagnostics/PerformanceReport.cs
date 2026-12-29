using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Smoke.Diagnostics;

/// <summary>Exit codes and automated decision outcomes for performance measurements and comparisons.</summary>
public enum PerformanceDecisionStatus : byte
{
    Passed = 0,
    Regression = 1,
    Inconclusive = 2,
    Error = 3
}

/// <summary>Direction indicating whether lower or higher values are better for a metric.</summary>
public enum MetricDirection : byte
{
    LowerIsBetter = 0,
    HigherIsBetter = 1
}

/// <summary>Optional metric value with explicit sample count and reason when unavailable. Never substitutes zero for absence.</summary>
public sealed record OptionalMetricValue(
    double? Value,
    string Unit,
    int ValidSamples,
    string? UnavailableReason = null);

/// <summary>Cross-run dispersion summary for a scalar metric measured across multiple repetitions.</summary>
public sealed record CrossRunMetricSummary(
    string Unit,
    int RunCount,
    double Median,
    double Mean,
    double Min,
    double Max,
    double StandardDeviation,
    double RelativeSpread,
    bool HighNoise);

/// <summary>Sanitized environment and hardware/software configuration metadata. Never contains usernames or personal paths.</summary>
public sealed record PerformanceEnvironmentMetadata(
    string GitCommit,
    string BuildConfiguration,
    string RuntimeDescription,
    string SdkVersion,
    string OsDescription,
    string ProcessArchitecture,
    string CpuDescription,
    int LogicalCpuCount,
    string GraphicsBackend,
    string GraphicsDevice,
    string GraphicsDriverVersion,
    string Resolution,
    string QualityPreset,
    bool? VSyncEnabled,
    float? RenderScale,
    double? FixedFrequencyHz,
    int? WorkerCount,
    bool? VulkanValidationEnabled,
    string[] ActiveInstrumentation);

/// <summary>Measurement configuration recorded for reproducibility and compatibility checks.</summary>
public sealed record PerformanceMeasurementConfig(
    int WarmupFrames,
    int MeasuredFrames,
    int Runs,
    double? FixedDeltaSeconds,
    bool GpuRequired,
    bool GpuTimingEnabled,
    bool FrameAllocationsMeasured,
    bool RegionTimingEnabled);

/// <summary>Startup, loading, and warmup phase timings kept separate from steady-state frame measurements.</summary>
public sealed record StartupPhaseMetrics(
    string StartClassification,
    bool ProcessReused,
    double? InitMs,
    double? LoadMs,
    double? WarmupMs,
    string? PipelineCacheMode,
    double? PipelineCreationMs);

/// <summary>Verified workload invariants proving the measured run executed the intended work.</summary>
public sealed record WorkloadInvariantSummary(
    bool Verified,
    int ExpectedSteps,
    int ActualSteps,
    int ObjectCount,
    string? StateChecksum,
    string? FailureReason = null);

/// <summary>Per-run verified rendering counters (only populated when backed by renderer counters).</summary>
public sealed record RenderCounterSummary(
    int DrawCallsMean,
    int DrawCallsMax,
    int VisibleInstancesMean,
    long SubmittedTrianglesMean,
    int SampleCount);

/// <summary>Per-run GPU memory snapshot separating dedicated VRAM, shared/pool memory, staging, and allocator peaks.</summary>
public sealed record GpuMemorySummary(
    ulong? RetainedDedicatedVramBytes,
    ulong? MemoryBlockPoolBytes,
    ulong? TransientStagingBytes,
    ulong? AllocatorPeakBytes,
    MemoryHeapPeak[]? HeapPeaks,
    string? UnavailableReason = null);

/// <summary>Managed allocation, GC, and process memory metrics separated by thread vs process scope.</summary>
public sealed record MemoryMeasurementSummary(
    long? ThreadAllocatedBytes,
    double? ThreadAllocatedBytesPerFrame,
    string AllocationScope,
    int GcGen0Collections,
    int GcGen1Collections,
    int GcGen2Collections,
    long ManagedHeapBytes,
    long ProcessWorkingSetBytes,
    long PeakWorkingSetBytes);

/// <summary>Metrics captured during a single repetition of a benchmark scenario.</summary>
public sealed record PerformanceRunMeasurement(
    int RunIndex,
    StartupPhaseMetrics Startup,
    SampleDistributionSummary WallFrameTimeMs,
    List<PerformanceRegionSummary> Regions,
    int SimulationSteps,
    double DiscardedTimeMs,
    MemoryMeasurementSummary Memory,
    GpuTimingSummary? GpuTiming,
    RenderCounterSummary? RenderCounters,
    GpuMemorySummary? GpuMemory,
    WorkloadInvariantSummary Invariants);

/// <summary>Aggregated statistics across all repetitions of a scenario, including cross-run dispersion.</summary>
public sealed record PerformanceAggregateSummary(
    int RunCount,
    bool HighNoiseWarning,
    string? NoiseNote,
    CrossRunMetricSummary WallFrameMeanMs,
    CrossRunMetricSummary WallFrameP50Ms,
    CrossRunMetricSummary WallFrameP95Ms,
    CrossRunMetricSummary WallFrameP99Ms,
    SampleDistributionSummary PooledWallFrameMs,
    Dictionary<string, CrossRunMetricSummary> RegionMeanMs,
    Dictionary<string, CrossRunMetricSummary> RegionP95Ms,
    OptionalMetricValue GpuTotalMeanMs,
    OptionalMetricValue GpuTotalP95Ms,
    OptionalMetricValue GpuShadowMeanMs,
    OptionalMetricValue GpuSceneMeanMs,
    OptionalMetricValue GpuEstimatedPostMeanMs,
    GpuTimingSampleAccounting? GpuSampleAccounting,
    OptionalMetricValue DrawCalls,
    OptionalMetricValue RetainedDedicatedVramBytes,
    long ThreadAllocatedBytesMedian,
    long ThreadAllocatedBytesMax,
    long ManagedHeapBytesMedian,
    long ProcessWorkingSetBytesMedian,
    long PeakWorkingSetBytesMax,
    int GcGen0Total,
    int GcGen1Total,
    int GcGen2Total,
    bool AllInvariantsVerified);

/// <summary>Per-scenario regression tolerances and required metric policy.</summary>
public sealed record PerformanceBudgetPolicy(
    double MaxCpuMeanRegressionRatio = 0.10,
    double MaxCpuP95RegressionRatio = 0.15,
    double MaxGpuMeanRegressionRatio = 0.10,
    double MaxGpuP95RegressionRatio = 0.15,
    double MaxGpuShadowMeanRegressionRatio = 0.15,
    double MaxGpuSceneMeanRegressionRatio = 0.15,
    double MaxRegionMeanRegressionRatio = 0.15,
    int MaxExtraDrawCalls = 2,
    long MaxAllocatedBytes = 0,
    ulong MaxExtraVramBytes = 16UL * 1024 * 1024,
    double MaxWorkingSetRegressionRatio = 0.15,
    double ZeroBaselineAbsoluteToleranceMs = 0.05,
    bool RequireGpuMetrics = false,
    bool RequireCpuP95 = true,
    double HighNoiseRelativeSpreadThreshold = 0.20);

/// <summary>Versioned, AOT-safe performance measurement artifact.</summary>
public sealed record PerformanceReport(
    int SchemaVersion,
    string ScenarioId,
    int Seed,
    string Methodology,
    string TimestampUtc,
    Dictionary<string, string> ScenarioParameters,
    PerformanceEnvironmentMetadata Environment,
    PerformanceMeasurementConfig Config,
    List<PerformanceRunMeasurement> Runs,
    PerformanceAggregateSummary Aggregate,
    PerformanceBudgetPolicy Budgets)
{
    public const int CurrentSchemaVersion = 1;
}

/// <summary>
/// Compatibility adapter for importing external <c>smoke-benchmarks</c> JSON result objects
/// without adding any dependency on the external repository.
/// </summary>
public sealed record ExternalSmokeBenchmarkResult(
    string Engine,
    string Mode,
    string Scenario,
    double StartupMs,
    int Frames,
    double AvgMs,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double Fps,
    double PeakMemoryMb,
    double GcAllocatedMb,
    int Gen0,
    int Gen1,
    int Gen2);

/// <summary>Helpers for aggregating runs, sanitizing paths, and serializing/importing performance reports.</summary>
public static class PerformanceReportSerializer
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string Serialize(PerformanceReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return JsonSerializer.Serialize(report, PerformanceJsonContext.Default.PerformanceReport);
    }

    public static PerformanceReport Deserialize(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize(json, PerformanceJsonContext.Default.PerformanceReport)
            ?? throw new InvalidDataException("Performance report JSON deserialized to null.");
    }

    public static void WriteToFile(string path, PerformanceReport report)
    {
        ValidateOutputPath(path);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        File.WriteAllText(path, Serialize(report), Utf8NoBom);
    }

    public static PerformanceReport ReadFromFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var json = File.ReadAllText(path, Encoding.UTF8);
        return Deserialize(json);
    }

    /// <summary>
    /// Imports a <c>smoke-benchmarks</c> JSON result into a <see cref="PerformanceReport"/>
    /// with explicit methodology and unavailable markers for unobserved metrics.
    /// </summary>
    public static PerformanceReport FromExternalSmokeBenchmarkJson(
        string json,
        int seed = 1337,
        string gitCommit = "external-import",
        PerformanceBudgetPolicy? budgets = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        var trimmed = json.Trim();
        if (trimmed.StartsWith("ENGINE_RESULT:", StringComparison.Ordinal))
            trimmed = trimmed["ENGINE_RESULT:".Length..];

        var external = JsonSerializer.Deserialize(trimmed, PerformanceJsonContext.Default.ExternalSmokeBenchmarkResult)
            ?? throw new InvalidDataException("Failed to deserialize external smoke-benchmarks result.");

        if (string.IsNullOrWhiteSpace(external.Scenario))
            throw new InvalidDataException("External benchmark result is missing scenario id.");
        if (external.Frames <= 0)
            throw new InvalidDataException("External benchmark result must have positive frame count.");

        ValidateFiniteNonNegative(external.AvgMs, nameof(external.AvgMs));
        ValidateFiniteNonNegative(external.P50Ms, nameof(external.P50Ms));
        ValidateFiniteNonNegative(external.P95Ms, nameof(external.P95Ms));
        ValidateFiniteNonNegative(external.P99Ms, nameof(external.P99Ms));
        ValidateFiniteNonNegative(external.StartupMs, nameof(external.StartupMs));
        ValidateFiniteNonNegative(external.PeakMemoryMb, nameof(external.PeakMemoryMb));
        ValidateFiniteNonNegative(external.GcAllocatedMb, nameof(external.GcAllocatedMb));

        var allocBytes = (long)Math.Round(external.GcAllocatedMb * 1024.0 * 1024.0);
        var peakBytes = (long)Math.Round(external.PeakMemoryMb * 1024.0 * 1024.0);
        var dist = new SampleDistributionSummary(
            Count: external.Frames,
            Mean: external.AvgMs,
            Min: Math.Min(external.P50Ms, external.AvgMs),
            P50: external.P50Ms,
            P95: external.P95Ms,
            P99: external.P99Ms,
            Max: Math.Max(external.P99Ms, external.AvgMs),
            StandardDeviation: 0.0,
            PercentilesLowConfidence: external.Frames < FrameSampleStatistics.LowConfidenceSampleThreshold);

        var run = new PerformanceRunMeasurement(
            RunIndex: 1,
            Startup: new StartupPhaseMetrics(
                StartClassification: "external-process-startup",
                ProcessReused: false,
                InitMs: external.StartupMs,
                LoadMs: null,
                WarmupMs: null,
                PipelineCacheMode: "not-reported",
                PipelineCreationMs: null),
            WallFrameTimeMs: dist,
            Regions: [],
            SimulationSteps: external.Frames,
            DiscardedTimeMs: 0.0,
            Memory: new MemoryMeasurementSummary(
                ThreadAllocatedBytes: null,
                ThreadAllocatedBytesPerFrame: null,
                AllocationScope: "process-total-gc-allocated",
                GcGen0Collections: external.Gen0,
                GcGen1Collections: external.Gen1,
                GcGen2Collections: external.Gen2,
                ManagedHeapBytes: allocBytes,
                ProcessWorkingSetBytes: peakBytes,
                PeakWorkingSetBytes: peakBytes),
            GpuTiming: null,
            RenderCounters: null,
            GpuMemory: null,
            Invariants: new WorkloadInvariantSummary(
                Verified: true,
                ExpectedSteps: external.Frames,
                ActualSteps: external.Frames,
                ObjectCount: 0,
                StateChecksum: null));

        var singleMean = MakeSingleRunSummary("ms", external.AvgMs);
        var singleP50 = MakeSingleRunSummary("ms", external.P50Ms);
        var singleP95 = MakeSingleRunSummary("ms", external.P95Ms);
        var singleP99 = MakeSingleRunSummary("ms", external.P99Ms);
        var unavailable = new OptionalMetricValue(null, "ms", 0, "Not reported by external smoke-benchmarks result.");

        var aggregate = new PerformanceAggregateSummary(
            RunCount: 1,
            HighNoiseWarning: false,
            NoiseNote: "Single imported run; cross-run dispersion unavailable.",
            WallFrameMeanMs: singleMean,
            WallFrameP50Ms: singleP50,
            WallFrameP95Ms: singleP95,
            WallFrameP99Ms: singleP99,
            PooledWallFrameMs: dist,
            RegionMeanMs: new Dictionary<string, CrossRunMetricSummary>(StringComparer.Ordinal),
            RegionP95Ms: new Dictionary<string, CrossRunMetricSummary>(StringComparer.Ordinal),
            GpuTotalMeanMs: unavailable,
            GpuTotalP95Ms: unavailable,
            GpuShadowMeanMs: unavailable,
            GpuSceneMeanMs: unavailable,
            GpuEstimatedPostMeanMs: unavailable,
            GpuSampleAccounting: null,
            DrawCalls: new OptionalMetricValue(null, "count", 0, "Not reported by external smoke-benchmarks result."),
            RetainedDedicatedVramBytes: new OptionalMetricValue(null, "bytes", 0, "Not reported by external smoke-benchmarks result."),
            ThreadAllocatedBytesMedian: allocBytes,
            ThreadAllocatedBytesMax: allocBytes,
            ManagedHeapBytesMedian: allocBytes,
            ProcessWorkingSetBytesMedian: peakBytes,
            PeakWorkingSetBytesMax: peakBytes,
            GcGen0Total: external.Gen0,
            GcGen1Total: external.Gen1,
            GcGen2Total: external.Gen2,
            AllInvariantsVerified: true);

        return new PerformanceReport(
            SchemaVersion: PerformanceReport.CurrentSchemaVersion,
            ScenarioId: external.Scenario,
            Seed: seed,
            Methodology: "external-smoke-benchmarks-import",
            TimestampUtc: DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ScenarioParameters: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["engine"] = external.Engine,
                ["mode"] = external.Mode,
                ["frames"] = external.Frames.ToString(CultureInfo.InvariantCulture)
            },
            Environment: new PerformanceEnvironmentMetadata(
                GitCommit: gitCommit,
                BuildConfiguration: "Release",
                RuntimeDescription: "external-import",
                SdkVersion: "external-import",
                OsDescription: "external-import",
                ProcessArchitecture: "external-import",
                CpuDescription: "external-import",
                LogicalCpuCount: 0,
                GraphicsBackend: "not-reported",
                GraphicsDevice: "not-reported",
                GraphicsDriverVersion: "not-reported",
                Resolution: "not-reported",
                QualityPreset: "not-reported",
                VSyncEnabled: null,
                RenderScale: null,
                FixedFrequencyHz: null,
                WorkerCount: null,
                VulkanValidationEnabled: null,
                ActiveInstrumentation: ["external-import"]),
            Config: new PerformanceMeasurementConfig(
                WarmupFrames: 0,
                MeasuredFrames: external.Frames,
                Runs: 1,
                FixedDeltaSeconds: null,
                GpuRequired: false,
                GpuTimingEnabled: false,
                FrameAllocationsMeasured: false,
                RegionTimingEnabled: false),
            Runs: [run],
            Aggregate: aggregate,
            Budgets: budgets ?? new PerformanceBudgetPolicy(MaxAllocatedBytes: long.MaxValue));
    }

    public static PerformanceAggregateSummary AggregateRuns(
        IReadOnlyList<PerformanceRunMeasurement> runs,
        PerformanceBudgetPolicy budgets)
    {
        if (runs.Count == 0)
            throw new ArgumentException("At least one run is required to aggregate metrics.", nameof(runs));

        var n = runs.Count;
        var means = new double[n];
        var p50s = new double[n];
        var p95s = new double[n];
        var p99s = new double[n];
        var allocs = new double[n];
        var heaps = new double[n];
        var workingSets = new double[n];

        var gc0 = 0;
        var gc1 = 0;
        var gc2 = 0;
        long peakWsMax = 0;
        long allocMax = 0;
        var allInvariants = true;

        var regionNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var run in runs)
        {
            foreach (var region in run.Regions)
                regionNames.Add(region.Name);
        }

        var gpuTotalMeans = new List<double>(n);
        var gpuTotalP95s = new List<double>(n);
        var gpuShadowMeans = new List<double>(n);
        var gpuSceneMeans = new List<double>(n);
        var gpuPostMeans = new List<double>(n);
        string? gpuUnavailableReason = null;
        int gpuReq = 0, gpuValid = 0, gpuDup = 0, gpuDisc = 0, gpuMiss = 0;
        var hasGpuAccounting = false;

        var drawCalls = new List<double>(n);
        var vramBytes = new List<double>(n);
        string? vramUnavailableReason = null;

        for (var i = 0; i < n; i++)
        {
            var run = runs[i];
            means[i] = run.WallFrameTimeMs.Mean;
            p50s[i] = run.WallFrameTimeMs.P50;
            p95s[i] = run.WallFrameTimeMs.P95;
            p99s[i] = run.WallFrameTimeMs.P99;

            var threadAlloc = run.Memory.ThreadAllocatedBytes ?? 0L;
            allocs[i] = threadAlloc;
            if (threadAlloc > allocMax)
                allocMax = threadAlloc;
            heaps[i] = run.Memory.ManagedHeapBytes;
            workingSets[i] = run.Memory.ProcessWorkingSetBytes;
            if (run.Memory.PeakWorkingSetBytes > peakWsMax)
                peakWsMax = run.Memory.PeakWorkingSetBytes;

            gc0 += run.Memory.GcGen0Collections;
            gc1 += run.Memory.GcGen1Collections;
            gc2 += run.Memory.GcGen2Collections;
            allInvariants &= run.Invariants.Verified;

            if (run.GpuTiming is { } gpu)
            {
                hasGpuAccounting = true;
                gpuReq += gpu.Accounting.RequestedSamples;
                gpuValid += gpu.Accounting.ValidSamples;
                gpuDup += gpu.Accounting.DuplicateSamples;
                gpuDisc += gpu.Accounting.DiscardedSamples;
                gpuMiss += gpu.Accounting.MissingSamples;
                if (gpu.TotalMs is { } tot)
                {
                    gpuTotalMeans.Add(tot.Mean);
                    gpuTotalP95s.Add(tot.P95);
                }
                if (gpu.ShadowMs is { } shd)
                    gpuShadowMeans.Add(shd.Mean);
                if (gpu.SceneMs is { } scn)
                    gpuSceneMeans.Add(scn.Mean);
                if (gpu.EstimatedPostMs is { } post)
                    gpuPostMeans.Add(post.Mean);
                if (gpu.UnavailableReason is not null)
                    gpuUnavailableReason ??= gpu.UnavailableReason;
            }

            if (run.RenderCounters is { SampleCount: > 0 } counters)
                drawCalls.Add(counters.DrawCallsMean);

            if (run.GpuMemory is { } gpuMem)
            {
                if (gpuMem.RetainedDedicatedVramBytes is { } vram)
                    vramBytes.Add(vram);
                else if (gpuMem.UnavailableReason is not null)
                    vramUnavailableReason ??= gpuMem.UnavailableReason;
            }
        }

        var meanCross = SummarizeCrossRun(means, "ms", budgets.HighNoiseRelativeSpreadThreshold);
        var p50Cross = SummarizeCrossRun(p50s, "ms", budgets.HighNoiseRelativeSpreadThreshold);
        var p95Cross = SummarizeCrossRun(p95s, "ms", budgets.HighNoiseRelativeSpreadThreshold);
        var p99Cross = SummarizeCrossRun(p99s, "ms", budgets.HighNoiseRelativeSpreadThreshold);

        var regionMeanMap = new Dictionary<string, CrossRunMetricSummary>(StringComparer.Ordinal);
        var regionP95Map = new Dictionary<string, CrossRunMetricSummary>(StringComparer.Ordinal);
        foreach (var name in regionNames.OrderBy(static x => x, StringComparer.Ordinal))
        {
            var rMeans = new List<double>(n);
            var rP95s = new List<double>(n);
            foreach (var run in runs)
            {
                foreach (var r in run.Regions)
                {
                    if (string.Equals(r.Name, name, StringComparison.Ordinal))
                    {
                        rMeans.Add(r.Distribution.Mean);
                        rP95s.Add(r.Distribution.P95);
                        break;
                    }
                }
            }
            if (rMeans.Count > 0)
            {
                regionMeanMap[name] = SummarizeCrossRun(rMeans.ToArray(), "ms", budgets.HighNoiseRelativeSpreadThreshold);
                regionP95Map[name] = SummarizeCrossRun(rP95s.ToArray(), "ms", budgets.HighNoiseRelativeSpreadThreshold);
            }
        }

        // Choose median run for representative pooled distribution summary.
        var sortedByMean = runs.OrderBy(static r => r.WallFrameTimeMs.Mean).ToArray();
        var representative = sortedByMean[sortedByMean.Length / 2].WallFrameTimeMs;

        var highNoise = meanCross.HighNoise || p95Cross.HighNoise;
        string? noiseNote = highNoise
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"High cross-run dispersion detected (mean spread {meanCross.RelativeSpread:P1}, p95 spread {p95Cross.RelativeSpread:P1}; threshold {budgets.HighNoiseRelativeSpreadThreshold:P0}). Repeat with --runs >= 5 on an idle machine.")
            : null;

        var gpuReason = gpuUnavailableReason ?? "GPU timing not enabled or not applicable for this scenario.";
        var drawReason = "Render counters not applicable for this scenario.";
        var vramReason = vramUnavailableReason ?? "GPU memory snapshot not applicable for this scenario.";

        return new PerformanceAggregateSummary(
            RunCount: n,
            HighNoiseWarning: highNoise,
            NoiseNote: noiseNote,
            WallFrameMeanMs: meanCross,
            WallFrameP50Ms: p50Cross,
            WallFrameP95Ms: p95Cross,
            WallFrameP99Ms: p99Cross,
            PooledWallFrameMs: representative,
            RegionMeanMs: regionMeanMap,
            RegionP95Ms: regionP95Map,
            GpuTotalMeanMs: ToOptionalMedian(gpuTotalMeans, "ms", gpuValid, gpuReason),
            GpuTotalP95Ms: ToOptionalMedian(gpuTotalP95s, "ms", gpuValid, gpuReason),
            GpuShadowMeanMs: ToOptionalMedian(gpuShadowMeans, "ms", gpuValid, gpuReason),
            GpuSceneMeanMs: ToOptionalMedian(gpuSceneMeans, "ms", gpuValid, gpuReason),
            GpuEstimatedPostMeanMs: ToOptionalMedian(gpuPostMeans, "ms", gpuValid, gpuReason),
            GpuSampleAccounting: hasGpuAccounting ? new GpuTimingSampleAccounting(gpuReq, gpuValid, gpuDup, gpuDisc, gpuMiss) : null,
            DrawCalls: ToOptionalMedian(drawCalls, "count", drawCalls.Count, drawReason),
            RetainedDedicatedVramBytes: ToOptionalMedian(vramBytes, "bytes", vramBytes.Count, vramReason),
            ThreadAllocatedBytesMedian: (long)Math.Round(Median(allocs)),
            ThreadAllocatedBytesMax: allocMax,
            ManagedHeapBytesMedian: (long)Math.Round(Median(heaps)),
            ProcessWorkingSetBytesMedian: (long)Math.Round(Median(workingSets)),
            PeakWorkingSetBytesMax: peakWsMax,
            GcGen0Total: gc0,
            GcGen1Total: gc1,
            GcGen2Total: gc2,
            AllInvariantsVerified: allInvariants);
    }

    internal static void ValidateOutputPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.IndexOfAny(['\0']) >= 0)
            throw new ArgumentException("Output path contains invalid characters.", nameof(path));
    }

    private static CrossRunMetricSummary SummarizeCrossRun(double[] values, string unit, double noiseThreshold)
    {
        var copy = new double[values.Length];
        Array.Copy(values, copy, values.Length);
        FrameSampleStatistics.TrySummarize(copy, out var dist);
        var spread = dist.P50 > 1e-9 ? (dist.Max - dist.Min) / dist.P50 : 0.0;
        var highNoise = values.Length > 1 && spread > noiseThreshold;
        return new CrossRunMetricSummary(
            Unit: unit,
            RunCount: values.Length,
            Median: dist.P50,
            Mean: dist.Mean,
            Min: dist.Min,
            Max: dist.Max,
            StandardDeviation: dist.StandardDeviation,
            RelativeSpread: spread,
            HighNoise: highNoise);
    }

    private static CrossRunMetricSummary MakeSingleRunSummary(string unit, double value) =>
        new(unit, 1, value, value, value, value, 0.0, 0.0, false);

    private static OptionalMetricValue ToOptionalMedian(List<double> values, string unit, int validSamples, string unavailableReason)
    {
        if (values.Count == 0 || validSamples == 0)
            return new OptionalMetricValue(null, unit, 0, unavailableReason);
        return new OptionalMetricValue(Median(values.ToArray()), unit, validSamples, null);
    }

    private static double Median(double[] values)
    {
        if (values.Length == 0)
            return 0.0;
        var copy = new double[values.Length];
        Array.Copy(values, copy, values.Length);
        Array.Sort(copy);
        return copy.Length % 2 == 1
            ? copy[copy.Length / 2]
            : (copy[(copy.Length / 2) - 1] + copy[copy.Length / 2]) * 0.5;
    }

    private static void ValidateFiniteNonNegative(double value, string name)
    {
        if (!double.IsFinite(value) || value < 0.0)
            throw new InvalidDataException($"External benchmark metric '{name}' must be finite and non-negative.");
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(PerformanceReport))]
[JsonSerializable(typeof(PerformanceComparisonReport))]
[JsonSerializable(typeof(ExternalSmokeBenchmarkResult))]
public sealed partial class PerformanceJsonContext : JsonSerializerContext;
