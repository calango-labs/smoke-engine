using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Smoke.Diagnostics;

/// <summary>Compatibility mismatch that prevents a valid baseline-vs-candidate delta comparison.</summary>
public sealed record CompatibilityMismatch(
    string Code,
    string Field,
    string BaselineValue,
    string CandidateValue,
    string Reason);

/// <summary>Evaluated delta for one metric between baseline and candidate.</summary>
public sealed record PerformanceMetricDelta(
    string Code,
    string Region,
    string Metric,
    string Unit,
    MetricDirection Direction,
    double? BaselineValue,
    double? CandidateValue,
    double? AbsoluteDelta,
    double? RelativeDelta,
    string ThresholdApplied,
    int BaselineSamples,
    int CandidateSamples,
    string Status,
    string? Note = null);

/// <summary>Structured violation explaining why a comparison failed or became inconclusive.</summary>
public sealed record PerformanceViolation(
    string Code,
    string Region,
    string Metric,
    string Unit,
    double? BaselineValue,
    double? CandidateValue,
    double? AbsoluteDelta,
    double? RelativeDelta,
    string ThresholdApplied,
    int BaselineSamples,
    int CandidateSamples,
    string Message);

/// <summary>Versioned comparison report produced by <see cref="PerformanceComparator"/>.</summary>
public sealed record PerformanceComparisonReport(
    int SchemaVersion,
    PerformanceDecisionStatus Status,
    int ExitCode,
    string ScenarioId,
    string BaselineCommit,
    string CandidateCommit,
    string TimestampUtc,
    List<CompatibilityMismatch> CompatibilityMismatches,
    List<PerformanceMetricDelta> Metrics,
    List<PerformanceViolation> Violations,
    List<string> Warnings,
    string? BenchmarkEvaluatorSummary,
    string ShortSummary);

/// <summary>
/// Automated, AOT-safe baseline-vs-candidate performance comparator.
/// Reuses <see cref="BenchmarkRegressionEvaluator"/> for equivalent observed metrics without substituting zero for unobserved values.
/// </summary>
public static class PerformanceComparator
{
    private const double BoundaryEpsilon = 1e-12;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static PerformanceComparisonReport Compare(
        PerformanceReport baseline,
        PerformanceReport candidate,
        PerformanceBudgetPolicy? budgetOverride = null)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);

        var budgets = budgetOverride ?? baseline.Budgets ?? throw new InvalidDataException("Missing baseline budgets.");
        ValidateBudget(budgets);

        if (baseline.Runs.Count == 0 || candidate.Runs.Count == 0)
            throw new InvalidDataException("A performance comparison requires measured runs.");
        var mismatches = CheckCompatibility(baseline, candidate);
        var warnings = new List<string>();
        var metrics = new List<PerformanceMetricDelta>();
        var violations = new List<PerformanceViolation>();

        if (mismatches.Count > 0)
        {
            var first = mismatches[0];
            var summary = string.Create(
                CultureInfo.InvariantCulture,
                $"INCONCLUSIVE ({baseline.ScenarioId}): {mismatches.Count} compatibility mismatch(es); first={first.Code} ({first.Field}: '{first.BaselineValue}' vs '{first.CandidateValue}').");
            return new PerformanceComparisonReport(
                SchemaVersion: PerformanceReport.CurrentSchemaVersion,
                Status: PerformanceDecisionStatus.Inconclusive,
                ExitCode: (int)PerformanceDecisionStatus.Inconclusive,
                ScenarioId: candidate.ScenarioId,
                BaselineCommit: baseline.Environment.GitCommit,
                CandidateCommit: candidate.Environment.GitCommit,
                TimestampUtc: DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                CompatibilityMismatches: mismatches,
                Metrics: metrics,
                Violations: violations,
                Warnings: warnings,
                BenchmarkEvaluatorSummary: null,
                ShortSummary: summary);
        }

        baseline = PerformanceReportSerializer.Recompute(baseline with { Budgets = budgets });
        candidate = PerformanceReportSerializer.Recompute(candidate with { Budgets = budgets });

        if (baseline.Aggregate.HighNoiseWarning)
            warnings.Add($"Baseline high noise: {baseline.Aggregate.NoiseNote}");
        if (candidate.Aggregate.HighNoiseWarning)
            warnings.Add($"Candidate high noise: {candidate.Aggregate.NoiseNote}");
        if (baseline.Aggregate.PooledWallFrameMs.PercentilesLowConfidence || candidate.Aggregate.PooledWallFrameMs.PercentilesLowConfidence)
            warnings.Add($"Low percentile confidence (sample count < {FrameSampleStatistics.LowConfidenceSampleThreshold}).");
        if (baseline.Environment.VulkanValidationEnabled == true || candidate.Environment.VulkanValidationEnabled == true)
            warnings.Add("Vulkan validation layers were enabled; treat this run as correctness-only, not a performance gate.");

        var baseSamples = baseline.Runs.Sum(r => r.WallFrameTimeMs.Count);
        var candSamples = candidate.Runs.Sum(r => r.WallFrameTimeMs.Count);

        // 1. Apply existing BenchmarkRegressionEvaluator strictly for observed equivalent core metrics.
        string? coreEvaluatorSummary = null;
        if (CanApplyCoreEvaluator(baseline, candidate) &&
            baseline.Aggregate.ThreadAllocatedBytesMax is long baseBytes &&
            candidate.Aggregate.ThreadAllocatedBytesMax is long candidateBytes)
        {
            var baseSnapshot = new BenchmarkSnapshot(
                WorkloadName: baseline.ScenarioId,
                CpuMeanMs: baseline.Aggregate.WallFrameMeanMs.Median,
                CpuP95Ms: baseline.Aggregate.WallFrameP95Ms.Median,
                GpuMeanMs: baseline.Aggregate.GpuTotalMeanMs.Value!.Value,
                DrawCalls: (int)Math.Round(baseline.Aggregate.DrawCalls.Value!.Value),
                AllocatedBytes: baseBytes,
                RetainedVramBytes: (ulong)Math.Round(baseline.Aggregate.RetainedDedicatedVramBytes.Value!.Value));
            var candSnapshot = new BenchmarkSnapshot(
                WorkloadName: candidate.ScenarioId,
                CpuMeanMs: candidate.Aggregate.WallFrameMeanMs.Median,
                CpuP95Ms: candidate.Aggregate.WallFrameP95Ms.Median,
                GpuMeanMs: candidate.Aggregate.GpuTotalMeanMs.Value!.Value,
                DrawCalls: (int)Math.Round(candidate.Aggregate.DrawCalls.Value!.Value),
                AllocatedBytes: candidateBytes,
                RetainedVramBytes: (ulong)Math.Round(candidate.Aggregate.RetainedDedicatedVramBytes.Value!.Value));
            var coreBudget = new BenchmarkRegressionBudget(
                MaxCpuMeanRegressionRatio: budgets.MaxCpuMeanRegressionRatio,
                MaxCpuP95RegressionRatio: budgets.MaxCpuP95RegressionRatio,
                MaxGpuMeanRegressionRatio: budgets.MaxGpuMeanRegressionRatio,
                MaxExtraDrawCalls: budgets.MaxExtraDrawCalls,
                MaxAllocatedBytes: budgets.MaxAllocatedBytes,
                MaxExtraVramBytes: budgets.MaxExtraVramBytes);
            var coreResult = BenchmarkRegressionEvaluator.Compare(in baseSnapshot, in candSnapshot, in coreBudget);
            coreEvaluatorSummary = BenchmarkRegressionEvaluator.FormatSummary(in baseSnapshot, in candSnapshot, in coreResult);
        }

        // 2. Managed thread allocations (candidate absolute budget, matching BenchmarkRegressionEvaluator).
        if (baseline.Aggregate.ThreadAllocatedBytesMax is long baseAlloc &&
            candidate.Aggregate.ThreadAllocatedBytesMax is long candAlloc)
            EvaluateAllocationBudget(baseAlloc, candAlloc, budgets.MaxAllocatedBytes,
                baseline.Aggregate.RunCount, candidate.Aggregate.RunCount, metrics, violations);
        else
            warnings.Add("Thread allocations were not measured. Allocation budget not evaluated.");

        // 3. CPU / wall frame time (mean and mandatory p95).
        EvaluateTimeMetric(
            code: "PERF_CPU_MEAN_REGRESSION",
            region: "frame",
            metric: "wall_frame.mean",
            unit: baseline.Aggregate.WallFrameMeanMs.Unit,
            candidateUnit: candidate.Aggregate.WallFrameMeanMs.Unit,
            baselineValue: baseline.Aggregate.WallFrameMeanMs.Median,
            candidateValue: candidate.Aggregate.WallFrameMeanMs.Median,
            maxRegressionRatio: budgets.MaxCpuMeanRegressionRatio,
            zeroBaselineTolerance: budgets.ZeroBaselineAbsoluteToleranceMs,
            baselineSamples: baseSamples,
            candidateSamples: candSamples,
            required: true,
            metrics,
            violations);

        EvaluateTimeMetric(
            code: "PERF_CPU_P95_REGRESSION",
            region: "frame",
            metric: "wall_frame.p95",
            unit: baseline.Aggregate.WallFrameP95Ms.Unit,
            candidateUnit: candidate.Aggregate.WallFrameP95Ms.Unit,
            baselineValue: baseline.Aggregate.WallFrameP95Ms.Median,
            candidateValue: candidate.Aggregate.WallFrameP95Ms.Median,
            maxRegressionRatio: budgets.MaxCpuP95RegressionRatio,
            zeroBaselineTolerance: budgets.ZeroBaselineAbsoluteToleranceMs,
            baselineSamples: baseSamples,
            candidateSamples: candSamples,
            required: budgets.RequireCpuP95,
            metrics,
            violations);

        // 4. Opt-in CPU regions (only regions observed in both reports).
        var allRegions = new SortedSet<string>(baseline.Aggregate.RegionMeanMs.Keys, StringComparer.Ordinal);
        allRegions.UnionWith(candidate.Aggregate.RegionMeanMs.Keys);
        foreach (var region in allRegions)
        {
            var hasBase = baseline.Aggregate.RegionMeanMs.TryGetValue(region, out var baseRegion);
            var hasCand = candidate.Aggregate.RegionMeanMs.TryGetValue(region, out var candRegion);
            if (!hasBase || !hasCand)
            {
                metrics.Add(new PerformanceMetricDelta(
                    Code: "PERF_REGION_MISSING",
                    Region: region,
                    Metric: "region.mean",
                    Unit: baseRegion?.Unit ?? candRegion?.Unit ?? "ms",
                    Direction: MetricDirection.LowerIsBetter,
                    BaselineValue: baseRegion?.Median,
                    CandidateValue: candRegion?.Median,
                    AbsoluteDelta: null,
                    RelativeDelta: null,
                    ThresholdApplied: $"+{budgets.MaxRegionMeanRegressionRatio:P0}",
                    BaselineSamples: baseRegion?.RunCount ?? 0,
                    CandidateSamples: candRegion?.RunCount ?? 0,
                    Status: "skipped",
                    Note: "Region observed in only one of the two reports."));
                continue;
            }

            EvaluateTimeMetric(
                code: "PERF_REGION_REGRESSION",
                region: region,
                metric: "region.mean",
                unit: baseRegion!.Unit,
                candidateUnit: candRegion!.Unit,
                baselineValue: baseRegion.Median,
                candidateValue: candRegion.Median,
                maxRegressionRatio: budgets.MaxRegionMeanRegressionRatio,
                zeroBaselineTolerance: budgets.ZeroBaselineAbsoluteToleranceMs,
                baselineSamples: baseRegion.RunCount,
                candidateSamples: candRegion.RunCount,
                required: false,
                metrics,
                violations);
        }

        // 5. GPU metrics (optional for headless, required when RequireGpuMetrics is true).
        var requireGpu = budgets.RequireGpuMetrics || baseline.Config.GpuRequired || candidate.Config.GpuRequired;
        EvaluateOptionalTimeMetric(
            "PERF_GPU_MEAN_REGRESSION", "gpu", "gpu.total.mean",
            baseline.Aggregate.GpuTotalMeanMs, candidate.Aggregate.GpuTotalMeanMs,
            budgets.MaxGpuMeanRegressionRatio, budgets.ZeroBaselineAbsoluteToleranceMs, requireGpu, metrics, violations);
        EvaluateOptionalTimeMetric(
            "PERF_GPU_P95_REGRESSION", "gpu", "gpu.total.p95",
            baseline.Aggregate.GpuTotalP95Ms, candidate.Aggregate.GpuTotalP95Ms,
            budgets.MaxGpuP95RegressionRatio, budgets.ZeroBaselineAbsoluteToleranceMs, requireGpu, metrics, violations);
        EvaluateOptionalTimeMetric(
            "PERF_GPU_SHADOW_REGRESSION", "gpu.shadow", "gpu.shadow.mean",
            baseline.Aggregate.GpuShadowMeanMs, candidate.Aggregate.GpuShadowMeanMs,
            budgets.MaxGpuShadowMeanRegressionRatio, budgets.ZeroBaselineAbsoluteToleranceMs, false, metrics, violations);
        EvaluateOptionalTimeMetric(
            "PERF_GPU_SCENE_REGRESSION", "gpu.scene", "gpu.scene.mean",
            baseline.Aggregate.GpuSceneMeanMs, candidate.Aggregate.GpuSceneMeanMs,
            budgets.MaxGpuSceneMeanRegressionRatio, budgets.ZeroBaselineAbsoluteToleranceMs, false, metrics, violations);
        EvaluateOptionalTimeMetric(
            "PERF_GPU_ESTIMATED_POST_REGRESSION", "gpu.estimated_post", "gpu.estimated_post.mean",
            baseline.Aggregate.GpuEstimatedPostMeanMs, candidate.Aggregate.GpuEstimatedPostMeanMs,
            budgets.MaxGpuMeanRegressionRatio, budgets.ZeroBaselineAbsoluteToleranceMs, false, metrics, violations,
            noteOverride: "Estimated residual (total - shadow - scene), not an independent pass timestamp.");

        // 6. Draw calls and retained VRAM (optional unless observed).
        EvaluateOptionalAbsoluteIncrease(
            "PERF_DRAW_CALLS_REGRESSION", "render", "draw_calls",
            baseline.Aggregate.DrawCalls, candidate.Aggregate.DrawCalls,
            budgets.MaxExtraDrawCalls, requireGpu, metrics, violations);
        EvaluateOptionalAbsoluteIncrease(
            "PERF_VRAM_REGRESSION", "memory.gpu", "retained_dedicated_vram",
            baseline.Aggregate.RetainedDedicatedVramBytes, candidate.Aggregate.RetainedDedicatedVramBytes,
            budgets.MaxExtraVramBytes, false, metrics, violations);

        // 7. Process working set memory (ratio budget).
        if (baseline.Aggregate.ProcessWorkingSetBytesMedian is long baseWs &&
            candidate.Aggregate.ProcessWorkingSetBytesMedian is long candWs)
            EvaluateTimeMetric(
                code: "PERF_MEMORY_WORKING_SET_REGRESSION",
                region: "memory.process",
                metric: "working_set.median",
                unit: "bytes",
                candidateUnit: "bytes",
                baselineValue: baseWs,
                candidateValue: candWs,
                maxRegressionRatio: budgets.MaxWorkingSetRegressionRatio,
                zeroBaselineTolerance: 16.0 * 1024 * 1024,
                baselineSamples: baseline.Aggregate.RunCount,
                candidateSamples: candidate.Aggregate.RunCount,
                required: false,
                metrics,
                violations);

        var hasUnitMismatch = violations.Any(static v => v.Code == "PERF_UNIT_MISMATCH");
        var status = hasUnitMismatch
            ? PerformanceDecisionStatus.Inconclusive
            : violations.Count > 0
                ? PerformanceDecisionStatus.Regression
                : PerformanceDecisionStatus.Passed;

        var shortSummary = FormatShortSummary(status, baseline, candidate, violations, warnings);
        return new PerformanceComparisonReport(
            SchemaVersion: PerformanceReport.CurrentSchemaVersion,
            Status: status,
            ExitCode: (int)status,
            ScenarioId: candidate.ScenarioId,
            BaselineCommit: baseline.Environment.GitCommit,
            CandidateCommit: candidate.Environment.GitCommit,
            TimestampUtc: DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            CompatibilityMismatches: mismatches,
            Metrics: metrics,
            Violations: violations,
            Warnings: warnings,
            BenchmarkEvaluatorSummary: coreEvaluatorSummary,
            ShortSummary: shortSummary);
    }

    public static string Serialize(PerformanceComparisonReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return JsonSerializer.Serialize(report, PerformanceJsonContext.Default.PerformanceComparisonReport);
    }

    public static void WriteToFile(string path, PerformanceComparisonReport report)
    {
        PerformanceReportSerializer.ValidateOutputPath(path);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        file.Write(Utf8NoBom.GetBytes(Serialize(report)));
    }

    private static List<CompatibilityMismatch> CheckCompatibility(PerformanceReport baseline, PerformanceReport candidate)
    {
        var list = new List<CompatibilityMismatch>();

        if (baseline.SchemaVersion != PerformanceReport.CurrentSchemaVersion ||
            candidate.SchemaVersion != PerformanceReport.CurrentSchemaVersion)
        {
            list.Add(new CompatibilityMismatch(
                "PERF_INCOMPATIBLE_SCHEMA", "schemaVersion",
                baseline.SchemaVersion.ToString(CultureInfo.InvariantCulture),
                candidate.SchemaVersion.ToString(CultureInfo.InvariantCulture),
                "Unsupported or mismatched performance report schema version."));
        }

        CheckField(list, "PERF_INCOMPATIBLE_SCENARIO", "scenarioId", baseline.ScenarioId, candidate.ScenarioId, "Different benchmark scenarios.");
        CheckField(list, "PERF_INCOMPATIBLE_SEED", "seed",
            baseline.Seed.ToString(CultureInfo.InvariantCulture),
            candidate.Seed.ToString(CultureInfo.InvariantCulture), "Different deterministic seeds.");
        CheckField(list, "PERF_INCOMPATIBLE_METHODOLOGY", "methodology", baseline.Methodology, candidate.Methodology, "Different measurement methodologies.");

        CheckField(list, "PERF_INCOMPATIBLE_SDK", "environment.sdkVersion", baseline.Environment.SdkVersion,
            candidate.Environment.SdkVersion, "Different build SDKs.");
        if (baseline.Config != candidate.Config)
            list.Add(new("PERF_INCOMPATIBLE_CONFIG", "config", baseline.Config.ToString(), candidate.Config.ToString(),
                "Match the measurement window, repetitions, timing and allocation settings."));
        CheckField(list, "PERF_INCOMPATIBLE_CPU_COUNT", "environment.logicalCpuCount",
            baseline.Environment.LogicalCpuCount.ToString(CultureInfo.InvariantCulture),
            candidate.Environment.LogicalCpuCount.ToString(CultureInfo.InvariantCulture), "Different logical processor counts.");
        static string Instrumentation(PerformanceReport report) =>
            string.Join(",", report.Environment.ActiveInstrumentation.Order(StringComparer.Ordinal));
        CheckField(list, "PERF_INCOMPATIBLE_INSTRUMENTATION", "activeInstrumentation",
            Instrumentation(baseline), Instrumentation(candidate), "Use identical instrumentation.");
        static string Regions(PerformanceReport report) =>
            string.Join(",", report.Runs.SelectMany(r => r.Regions).Select(r => r.Name).Distinct().Order(StringComparer.Ordinal));
        CheckField(list, "PERF_INCOMPATIBLE_REGIONS", "regions", Regions(baseline), Regions(candidate),
            "Measured CPU regions changed.");
        if (baseline.Runs.Count > 0 && candidate.Runs.Count > 0)
        {
            var a = baseline.Runs[0];
            var b = candidate.Runs[0];
            if (baseline.ScenarioId is "sim-workload" or "gameplay-patrol" && baseline.Methodology == "headless-simulation")
                CheckField(list, "PERF_INCOMPATIBLE_STATE", "invariants.stateChecksum",
                    a.Invariants.StateChecksum ?? "", b.Invariants.StateChecksum ?? "", "Simulation results differ.");
            CheckField(list, "PERF_INCOMPATIBLE_SCOPE", "allocationScope", a.Memory.AllocationScope,
                b.Memory.AllocationScope, "Allocation scopes differ.");
            CheckField(list, "PERF_INCOMPATIBLE_OBJECTS", "objectCount",
                a.Invariants.ObjectCount.ToString(CultureInfo.InvariantCulture),
                b.Invariants.ObjectCount.ToString(CultureInfo.InvariantCulture), "Different workload sizes.");
        }
        if (baseline.Aggregate.WallFrameMeanMs.Unit != "ms" || candidate.Aggregate.WallFrameMeanMs.Unit != "ms" ||
            baseline.Aggregate.WallFrameP95Ms.Unit != "ms" || candidate.Aggregate.WallFrameP95Ms.Unit != "ms")
            list.Add(new("PERF_UNIT_MISMATCH", "wallFrameTime", baseline.Aggregate.WallFrameMeanMs.Unit,
                candidate.Aggregate.WallFrameMeanMs.Unit, "Frame measurements must use milliseconds."));

        // Check scenario parameters
        var allParamKeys = new SortedSet<string>(baseline.ScenarioParameters.Keys, StringComparer.Ordinal);
        allParamKeys.UnionWith(candidate.ScenarioParameters.Keys);
        foreach (var key in allParamKeys)
        {
            baseline.ScenarioParameters.TryGetValue(key, out var bv);
            candidate.ScenarioParameters.TryGetValue(key, out var cv);
            if (!string.Equals(bv, cv, StringComparison.Ordinal))
            {
                list.Add(new CompatibilityMismatch(
                    "PERF_INCOMPATIBLE_PARAMETER", $"scenarioParameters.{key}",
                    bv ?? "<missing>", cv ?? "<missing>",
                    $"Scenario parameter '{key}' differs between baseline and candidate."));
            }
        }

        // Environment compatibility (git commit is expected to differ and is NOT checked)
        CheckField(list, "PERF_INCOMPATIBLE_BUILD", "environment.buildConfiguration", baseline.Environment.BuildConfiguration, candidate.Environment.BuildConfiguration, "Different build configurations.");
        CheckField(list, "PERF_INCOMPATIBLE_RUNTIME", "environment.runtimeDescription", baseline.Environment.RuntimeDescription, candidate.Environment.RuntimeDescription, "Different .NET runtimes.");
        CheckField(list, "PERF_INCOMPATIBLE_OS", "environment.osDescription", baseline.Environment.OsDescription, candidate.Environment.OsDescription, "Different operating systems.");
        CheckField(list, "PERF_INCOMPATIBLE_ARCH", "environment.processArchitecture", baseline.Environment.ProcessArchitecture, candidate.Environment.ProcessArchitecture, "Different CPU architectures.");
        static bool Unknown(string value) => IsNotApplicable(value) || value.Equals("unknown", StringComparison.OrdinalIgnoreCase);
        if (Unknown(baseline.Environment.CpuDescription) || baseline.Environment.CpuDescription.EndsWith(" logical cores)", StringComparison.Ordinal))
            list.Add(new("PERF_UNKNOWN_CPU", "environment.cpuDescription", baseline.Environment.CpuDescription,
                candidate.Environment.CpuDescription, "CPU model unavailable."));
        CheckField(list, "PERF_INCOMPATIBLE_CPU", "environment.cpuDescription", baseline.Environment.CpuDescription, candidate.Environment.CpuDescription, "Different CPU hardware.");

        if (baseline.Environment.FixedFrequencyHz != candidate.Environment.FixedFrequencyHz)
        {
            list.Add(new CompatibilityMismatch(
                "PERF_INCOMPATIBLE_FIXED_HZ", "environment.fixedFrequencyHz",
                baseline.Environment.FixedFrequencyHz?.ToString(CultureInfo.InvariantCulture) ?? "null",
                candidate.Environment.FixedFrequencyHz?.ToString(CultureInfo.InvariantCulture) ?? "null",
                "Different fixed simulation frequencies."));
        }

        if (baseline.Environment.WorkerCount != candidate.Environment.WorkerCount)
        {
            list.Add(new CompatibilityMismatch(
                "PERF_INCOMPATIBLE_WORKERS", "environment.workerCount",
                baseline.Environment.WorkerCount?.ToString(CultureInfo.InvariantCulture) ?? "null",
                candidate.Environment.WorkerCount?.ToString(CultureInfo.InvariantCulture) ?? "null",
                "Different worker thread counts."));
        }

        // Graphics environment checks apply only when either side is a rendered/GPU run.
        var isGpuComparison = baseline.Config.GpuRequired || candidate.Config.GpuRequired ||
            baseline.Config.GpuTimingEnabled || candidate.Config.GpuTimingEnabled ||
            !IsNotApplicable(baseline.Environment.GraphicsBackend) || !IsNotApplicable(candidate.Environment.GraphicsBackend);
        if (isGpuComparison)
        {
            if (Unknown(baseline.Environment.GraphicsDevice) || Unknown(baseline.Environment.GraphicsDriverVersion))
                list.Add(new("PERF_UNKNOWN_GPU", "environment.graphicsDevice", baseline.Environment.GraphicsDevice,
                    candidate.Environment.GraphicsDevice, "GPU model or driver unavailable."));
            CheckField(list, "PERF_INCOMPATIBLE_BACKEND", "environment.graphicsBackend", baseline.Environment.GraphicsBackend, candidate.Environment.GraphicsBackend, "Different graphics backends.");
            CheckField(list, "PERF_INCOMPATIBLE_GPU_DEVICE", "environment.graphicsDevice", baseline.Environment.GraphicsDevice, candidate.Environment.GraphicsDevice, "Different GPU devices.");
            CheckField(list, "PERF_INCOMPATIBLE_GPU_DRIVER", "environment.graphicsDriverVersion", baseline.Environment.GraphicsDriverVersion, candidate.Environment.GraphicsDriverVersion, "Different GPU driver/API versions.");
            CheckField(list, "PERF_INCOMPATIBLE_RESOLUTION", "environment.resolution", baseline.Environment.Resolution, candidate.Environment.Resolution, "Different render resolutions.");
            CheckField(list, "PERF_INCOMPATIBLE_PRESET", "environment.qualityPreset", baseline.Environment.QualityPreset, candidate.Environment.QualityPreset, "Different graphics quality presets.");
            if (baseline.Environment.VSyncEnabled != candidate.Environment.VSyncEnabled)
            {
                list.Add(new CompatibilityMismatch(
                    "PERF_INCOMPATIBLE_VSYNC", "environment.vSyncEnabled",
                    baseline.Environment.VSyncEnabled?.ToString() ?? "null",
                    candidate.Environment.VSyncEnabled?.ToString() ?? "null",
                    "VSync setting differs."));
            }
            if (baseline.Environment.RenderScale != candidate.Environment.RenderScale)
            {
                list.Add(new CompatibilityMismatch(
                    "PERF_INCOMPATIBLE_RENDER_SCALE", "environment.renderScale",
                    baseline.Environment.RenderScale?.ToString(CultureInfo.InvariantCulture) ?? "null",
                    candidate.Environment.RenderScale?.ToString(CultureInfo.InvariantCulture) ?? "null",
                    "Render scale differs."));
            }
            if (baseline.Environment.VulkanValidationEnabled != candidate.Environment.VulkanValidationEnabled)
            {
                list.Add(new CompatibilityMismatch(
                    "PERF_INCOMPATIBLE_VALIDATION", "environment.vulkanValidationEnabled",
                    baseline.Environment.VulkanValidationEnabled?.ToString() ?? "null",
                    candidate.Environment.VulkanValidationEnabled?.ToString() ?? "null",
                    "Vulkan validation layer state differs; validation runs are not comparable with normal runs."));
            }
        }

        return list;
    }

    private static bool IsNotApplicable(string? value) =>
        string.IsNullOrWhiteSpace(value) ||
        string.Equals(value, "not-applicable", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "not-reported", StringComparison.OrdinalIgnoreCase);

    private static void CheckField(List<CompatibilityMismatch> list, string code, string field, string a, string b, string reason)
    {
        if (!string.Equals(a, b, StringComparison.Ordinal))
            list.Add(new CompatibilityMismatch(code, field, a, b, reason));
    }

    private static bool CanApplyCoreEvaluator(PerformanceReport baseline, PerformanceReport candidate) =>
        baseline.Aggregate.GpuTotalMeanMs.Value.HasValue &&
        candidate.Aggregate.GpuTotalMeanMs.Value.HasValue &&
        baseline.Aggregate.DrawCalls.Value.HasValue &&
        candidate.Aggregate.DrawCalls.Value.HasValue &&
        baseline.Aggregate.RetainedDedicatedVramBytes.Value.HasValue &&
        candidate.Aggregate.RetainedDedicatedVramBytes.Value.HasValue;

    private static void EvaluateAllocationBudget(
        long baseAlloc,
        long candAlloc,
        long maxAllocatedBytes,
        int baseSamples,
        int candSamples,
        List<PerformanceMetricDelta> metrics,
        List<PerformanceViolation> violations)
    {
        var absDelta = (double)(candAlloc - baseAlloc);
        double? relDelta = baseAlloc > 0 ? absDelta / baseAlloc : null;
        var failed = candAlloc > maxAllocatedBytes;
        var threshold = string.Create(CultureInfo.InvariantCulture, $"<= {maxAllocatedBytes} bytes");

        metrics.Add(new PerformanceMetricDelta(
            Code: "PERF_ALLOC_REGRESSION",
            Region: "memory.managed",
            Metric: "allocations.thread_bytes_max",
            Unit: "bytes",
            Direction: MetricDirection.LowerIsBetter,
            BaselineValue: baseAlloc,
            CandidateValue: candAlloc,
            AbsoluteDelta: absDelta,
            RelativeDelta: relDelta,
            ThresholdApplied: threshold,
            BaselineSamples: baseSamples,
            CandidateSamples: candSamples,
            Status: failed ? "regression" : "passed"));

        if (failed)
        {
            violations.Add(new PerformanceViolation(
                Code: "PERF_ALLOC_REGRESSION",
                Region: "memory.managed",
                Metric: "allocations.thread_bytes_max",
                Unit: "bytes",
                BaselineValue: baseAlloc,
                CandidateValue: candAlloc,
                AbsoluteDelta: absDelta,
                RelativeDelta: relDelta,
                ThresholdApplied: threshold,
                BaselineSamples: baseSamples,
                CandidateSamples: candSamples,
                Message: string.Create(CultureInfo.InvariantCulture, $"Measured thread allocations ({candAlloc} bytes) exceeded budget ({maxAllocatedBytes} bytes).")));
        }
    }

    private static void EvaluateTimeMetric(
        string code,
        string region,
        string metric,
        string unit,
        string candidateUnit,
        double baselineValue,
        double candidateValue,
        double maxRegressionRatio,
        double zeroBaselineTolerance,
        int baselineSamples,
        int candidateSamples,
        bool required,
        List<PerformanceMetricDelta> metrics,
        List<PerformanceViolation> violations,
        string? noteOverride = null)
    {
        if (!string.Equals(unit, candidateUnit, StringComparison.Ordinal))
        {
            violations.Add(new PerformanceViolation(
                Code: "PERF_UNIT_MISMATCH",
                Region: region,
                Metric: metric,
                Unit: $"{unit} vs {candidateUnit}",
                BaselineValue: baselineValue,
                CandidateValue: candidateValue,
                AbsoluteDelta: null,
                RelativeDelta: null,
                ThresholdApplied: "matching units",
                BaselineSamples: baselineSamples,
                CandidateSamples: candidateSamples,
                Message: $"Unit mismatch for {region}.{metric}: '{unit}' vs '{candidateUnit}'."));
            return;
        }

        if (!double.IsFinite(baselineValue) || baselineValue < 0.0 ||
            !double.IsFinite(candidateValue) || candidateValue < 0.0)
        {
            throw new ArgumentOutOfRangeException(metric, "Metric values must be finite and non-negative.");
        }

        var absDelta = candidateValue - baselineValue;
        double? relDelta;
        bool regressed;
        string threshold;

        if (baselineValue <= 1e-9)
        {
            // Zero baseline: use absolute delta, never infinite percentage.
            relDelta = null;
            regressed = absDelta > zeroBaselineTolerance + BoundaryEpsilon;
            threshold = string.Create(CultureInfo.InvariantCulture, $"+{zeroBaselineTolerance:F4} {unit} (zero-baseline abs)");
        }
        else
        {
            relDelta = absDelta / baselineValue;
            regressed = relDelta.Value > maxRegressionRatio + BoundaryEpsilon;
            threshold = string.Create(CultureInfo.InvariantCulture, $"+{maxRegressionRatio:P1}");
        }

        var status = regressed ? "regression" : absDelta < 0.0 ? "improved" : "passed";
        metrics.Add(new PerformanceMetricDelta(
            Code: code,
            Region: region,
            Metric: metric,
            Unit: unit,
            Direction: MetricDirection.LowerIsBetter,
            BaselineValue: baselineValue,
            CandidateValue: candidateValue,
            AbsoluteDelta: absDelta,
            RelativeDelta: relDelta,
            ThresholdApplied: threshold,
            BaselineSamples: baselineSamples,
            CandidateSamples: candidateSamples,
            Status: status,
            Note: noteOverride));

        if (regressed)
        {
            var relText = relDelta.HasValue
                ? string.Create(CultureInfo.InvariantCulture, $" ({relDelta.Value:+0.0%;-0.0%;0.0%})")
                : " (baseline=0, absolute check)";
            violations.Add(new PerformanceViolation(
                Code: code,
                Region: region,
                Metric: metric,
                Unit: unit,
                BaselineValue: baselineValue,
                CandidateValue: candidateValue,
                AbsoluteDelta: absDelta,
                RelativeDelta: relDelta,
                ThresholdApplied: threshold,
                BaselineSamples: baselineSamples,
                CandidateSamples: candidateSamples,
                Message: string.Create(
                    CultureInfo.InvariantCulture,
                    $"{region}.{metric} regressed from {baselineValue:F4} to {candidateValue:F4} {unit} ({absDelta:+0.0000;-0.0000;0.0000} {unit}{relText}, limit {threshold}).")));
        }
        else if (required && candidateSamples == 0)
        {
            violations.Add(new PerformanceViolation(
                Code: "PERF_REQUIRED_METRIC_MISSING",
                Region: region,
                Metric: metric,
                Unit: unit,
                BaselineValue: baselineValue,
                CandidateValue: null,
                AbsoluteDelta: null,
                RelativeDelta: null,
                ThresholdApplied: "required metric must have samples",
                BaselineSamples: baselineSamples,
                CandidateSamples: 0,
                Message: $"Required metric {region}.{metric} has zero candidate samples."));
        }
    }

    private static void EvaluateOptionalTimeMetric(
        string code,
        string region,
        string metric,
        OptionalMetricValue baseline,
        OptionalMetricValue candidate,
        double maxRegressionRatio,
        double zeroBaselineTolerance,
        bool required,
        List<PerformanceMetricDelta> metrics,
        List<PerformanceViolation> violations,
        string? noteOverride = null)
    {
        if (!baseline.Value.HasValue || !candidate.Value.HasValue)
        {
            var reason = candidate.UnavailableReason ?? baseline.UnavailableReason ?? "Metric unavailable.";
            metrics.Add(new PerformanceMetricDelta(
                Code: required ? "PERF_REQUIRED_METRIC_MISSING" : code,
                Region: region,
                Metric: metric,
                Unit: candidate.Unit,
                Direction: MetricDirection.LowerIsBetter,
                BaselineValue: baseline.Value,
                CandidateValue: candidate.Value,
                AbsoluteDelta: null,
                RelativeDelta: null,
                ThresholdApplied: string.Create(CultureInfo.InvariantCulture, $"+{maxRegressionRatio:P1}"),
                BaselineSamples: baseline.ValidSamples,
                CandidateSamples: candidate.ValidSamples,
                Status: required ? "missing-required" : "skipped",
                Note: reason));

            if (required)
            {
                violations.Add(new PerformanceViolation(
                    Code: "PERF_REQUIRED_METRIC_MISSING",
                    Region: region,
                    Metric: metric,
                    Unit: candidate.Unit,
                    BaselineValue: baseline.Value,
                    CandidateValue: candidate.Value,
                    AbsoluteDelta: null,
                    RelativeDelta: null,
                    ThresholdApplied: "required metric must be observed",
                    BaselineSamples: baseline.ValidSamples,
                    CandidateSamples: candidate.ValidSamples,
                    Message: $"Required metric {region}.{metric} is missing ({reason})."));
            }
            return;
        }

        EvaluateTimeMetric(
            code, region, metric, baseline.Unit, candidate.Unit,
            baseline.Value.Value, candidate.Value.Value,
            maxRegressionRatio, zeroBaselineTolerance,
            baseline.ValidSamples, candidate.ValidSamples,
            required, metrics, violations, noteOverride);
    }

    private static void EvaluateOptionalAbsoluteIncrease(
        string code,
        string region,
        string metric,
        OptionalMetricValue baseline,
        OptionalMetricValue candidate,
        double maxIncrease,
        bool required,
        List<PerformanceMetricDelta> metrics,
        List<PerformanceViolation> violations)
    {
        if (!baseline.Value.HasValue || !candidate.Value.HasValue)
        {
            var reason = candidate.UnavailableReason ?? baseline.UnavailableReason ?? "Metric unavailable.";
            metrics.Add(new PerformanceMetricDelta(
                Code: required ? "PERF_REQUIRED_METRIC_MISSING" : code,
                Region: region,
                Metric: metric,
                Unit: candidate.Unit,
                Direction: MetricDirection.LowerIsBetter,
                BaselineValue: baseline.Value,
                CandidateValue: candidate.Value,
                AbsoluteDelta: null,
                RelativeDelta: null,
                ThresholdApplied: string.Create(CultureInfo.InvariantCulture, $"+{maxIncrease:F0} {candidate.Unit}"),
                BaselineSamples: baseline.ValidSamples,
                CandidateSamples: candidate.ValidSamples,
                Status: required ? "missing-required" : "skipped",
                Note: reason));

            if (required)
            {
                violations.Add(new PerformanceViolation(
                    Code: "PERF_REQUIRED_METRIC_MISSING",
                    Region: region,
                    Metric: metric,
                    Unit: candidate.Unit,
                    BaselineValue: baseline.Value,
                    CandidateValue: candidate.Value,
                    AbsoluteDelta: null,
                    RelativeDelta: null,
                    ThresholdApplied: "required metric must be observed",
                    BaselineSamples: baseline.ValidSamples,
                    CandidateSamples: candidate.ValidSamples,
                    Message: $"Required metric {region}.{metric} is missing ({reason})."));
            }
            return;
        }

        if (!string.Equals(baseline.Unit, candidate.Unit, StringComparison.Ordinal))
        {
            violations.Add(new PerformanceViolation(
                Code: "PERF_UNIT_MISMATCH",
                Region: region,
                Metric: metric,
                Unit: $"{baseline.Unit} vs {candidate.Unit}",
                BaselineValue: baseline.Value,
                CandidateValue: candidate.Value,
                AbsoluteDelta: null,
                RelativeDelta: null,
                ThresholdApplied: "matching units",
                BaselineSamples: baseline.ValidSamples,
                CandidateSamples: candidate.ValidSamples,
                Message: $"Unit mismatch for {region}.{metric}: '{baseline.Unit}' vs '{candidate.Unit}'."));
            return;
        }

        var absDelta = candidate.Value.Value - baseline.Value.Value;
        double? relDelta = baseline.Value.Value > 1e-9 ? absDelta / baseline.Value.Value : null;
        var regressed = absDelta > maxIncrease;
        var threshold = string.Create(CultureInfo.InvariantCulture, $"+{maxIncrease:F0} {candidate.Unit}");

        metrics.Add(new PerformanceMetricDelta(
            Code: code,
            Region: region,
            Metric: metric,
            Unit: candidate.Unit,
            Direction: MetricDirection.LowerIsBetter,
            BaselineValue: baseline.Value,
            CandidateValue: candidate.Value,
            AbsoluteDelta: absDelta,
            RelativeDelta: relDelta,
            ThresholdApplied: threshold,
            BaselineSamples: baseline.ValidSamples,
            CandidateSamples: candidate.ValidSamples,
            Status: regressed ? "regression" : absDelta < 0.0 ? "improved" : "passed"));

        if (regressed)
        {
            violations.Add(new PerformanceViolation(
                Code: code,
                Region: region,
                Metric: metric,
                Unit: candidate.Unit,
                BaselineValue: baseline.Value,
                CandidateValue: candidate.Value,
                AbsoluteDelta: absDelta,
                RelativeDelta: relDelta,
                ThresholdApplied: threshold,
                BaselineSamples: baseline.ValidSamples,
                CandidateSamples: candidate.ValidSamples,
                Message: string.Create(
                    CultureInfo.InvariantCulture,
                    $"{region}.{metric} increased from {baseline.Value.Value:F0} to {candidate.Value.Value:F0} {candidate.Unit} ({absDelta:+0;-0;0}, limit {threshold}).")));
        }
    }

    private static string FormatShortSummary(
        PerformanceDecisionStatus status,
        PerformanceReport baseline,
        PerformanceReport candidate,
        List<PerformanceViolation> violations,
        List<string> warnings)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"{status.ToString().ToUpperInvariant()} | {candidate.ScenarioId} ({baseline.Environment.GitCommit} -> {candidate.Environment.GitCommit})");
        sb.Append(CultureInfo.InvariantCulture, $" | frame mean {baseline.Aggregate.WallFrameMeanMs.Median:F3}->{candidate.Aggregate.WallFrameMeanMs.Median:F3} ms, p95 {baseline.Aggregate.WallFrameP95Ms.Median:F3}->{candidate.Aggregate.WallFrameP95Ms.Median:F3} ms");
        if (baseline.Aggregate.GpuTotalMeanMs.Value is { } bg && candidate.Aggregate.GpuTotalMeanMs.Value is { } cg)
            sb.Append(CultureInfo.InvariantCulture, $" | GPU mean {bg:F3}->{cg:F3} ms");
        sb.Append(candidate.Aggregate.ThreadAllocatedBytesMax is long bytes
            ? FormattableString.Invariant($" | alloc max {bytes} B") : " | allocations not measured");
        if (violations.Count > 0)
            sb.Append(CultureInfo.InvariantCulture, $" | first violation: {violations[0].Code} [{violations[0].Region}.{violations[0].Metric}] {violations[0].Message}");
        if (warnings.Count > 0)
            sb.Append(CultureInfo.InvariantCulture, $" | warnings={warnings.Count}");
        return sb.ToString();
    }

    private static void ValidateBudget(PerformanceBudgetPolicy budget)
    {
        static void ValidateRatio(double value, string name)
        {
            if (!double.IsFinite(value) || value < 0)
                throw new ArgumentOutOfRangeException(name, "Budget must be finite and non-negative.");
        }

        ValidateRatio(budget.MaxCpuMeanRegressionRatio, nameof(budget.MaxCpuMeanRegressionRatio));
        ValidateRatio(budget.MaxCpuP95RegressionRatio, nameof(budget.MaxCpuP95RegressionRatio));
        ValidateRatio(budget.MaxGpuMeanRegressionRatio, nameof(budget.MaxGpuMeanRegressionRatio));
        ValidateRatio(budget.MaxGpuP95RegressionRatio, nameof(budget.MaxGpuP95RegressionRatio));
        ValidateRatio(budget.MaxGpuShadowMeanRegressionRatio, nameof(budget.MaxGpuShadowMeanRegressionRatio));
        ValidateRatio(budget.MaxGpuSceneMeanRegressionRatio, nameof(budget.MaxGpuSceneMeanRegressionRatio));
        ValidateRatio(budget.MaxRegionMeanRegressionRatio, nameof(budget.MaxRegionMeanRegressionRatio));
        ValidateRatio(budget.MaxWorkingSetRegressionRatio, nameof(budget.MaxWorkingSetRegressionRatio));
        ValidateRatio(budget.HighNoiseRelativeSpreadThreshold, nameof(budget.HighNoiseRelativeSpreadThreshold));
        ValidateRatio(budget.ZeroBaselineAbsoluteToleranceMs, nameof(budget.ZeroBaselineAbsoluteToleranceMs));
        ArgumentOutOfRangeException.ThrowIfNegative(budget.MaxExtraDrawCalls);
        ArgumentOutOfRangeException.ThrowIfNegative(budget.MaxAllocatedBytes);
    }
}
