using Smoke.Diagnostics;
using System.Globalization;
using Xunit;

namespace Smoke.Diagnostics.Tests;

public sealed class PerformanceDiagnosticsTests
{
    [Fact]
    public void FrameSampleStatisticsHandlesEmptySingleRepeatedAndKnownVectors()
    {
        // Empty returns null (never 0)
        Assert.Null(FrameSampleStatistics.Summarize(Span<double>.Empty));

        // Single sample
        double[] single = [4.25];
        var singleSummary = FrameSampleStatistics.Summarize(single);
        Assert.NotNull(singleSummary);
        Assert.Equal(1, singleSummary.Value.Count);
        Assert.Equal(4.25, singleSummary.Value.Mean, 6);
        Assert.Equal(4.25, singleSummary.Value.Min, 6);
        Assert.Equal(4.25, singleSummary.Value.P50, 6);
        Assert.Equal(4.25, singleSummary.Value.P95, 6);
        Assert.Equal(4.25, singleSummary.Value.P99, 6);
        Assert.Equal(4.25, singleSummary.Value.Max, 6);
        Assert.Equal(0.0, singleSummary.Value.StandardDeviation, 6);
        Assert.True(singleSummary.Value.PercentilesLowConfidence);

        // Repeated values
        double[] repeated = [2.0, 2.0, 2.0, 2.0, 2.0];
        var repSummary = FrameSampleStatistics.Summarize(repeated);
        Assert.NotNull(repSummary);
        Assert.Equal(2.0, repSummary.Value.P50, 6);
        Assert.Equal(2.0, repSummary.Value.P95, 6);
        Assert.Equal(0.0, repSummary.Value.StandardDeviation, 6);
        Assert.True(repSummary.Value.PercentilesLowConfidence);

        // Known 20-element vector (1..20) matches nearest-rank convention and clears low-confidence flag
        var twenty = Enumerable.Range(1, 20).Select(static i => (double)i).Reverse().ToArray();
        var twentySummary = FrameSampleStatistics.Summarize(twenty);
        Assert.NotNull(twentySummary);
        Assert.Equal(20, twentySummary.Value.Count);
        Assert.Equal(10.5, twentySummary.Value.Mean, 6);
        Assert.Equal(1.0, twentySummary.Value.Min, 6);
        Assert.Equal(10.0, twentySummary.Value.P50, 6);
        Assert.Equal(19.0, twentySummary.Value.P95, 6);
        Assert.Equal(20.0, twentySummary.Value.P99, 6);
        Assert.Equal(20.0, twentySummary.Value.Max, 6);
        Assert.False(twentySummary.Value.PercentilesLowConfidence);

        // Non-finite rejected
        Assert.Throws<ArgumentOutOfRangeException>(() => FrameSampleStatistics.Summarize([1.0, double.NaN]));
        Assert.Throws<ArgumentOutOfRangeException>(() => FrameSampleStatistics.Summarize([1.0, double.PositiveInfinity]));
    }

    [Fact]
    public void GpuTimingCorrelatorHandlesWarmupDuplicatesDelayedAndMissingSamples()
    {
        // Warmup frames were 1..5; measured window is presents 6..10 (5 frames)
        var correlator = new GpuTimingCorrelator(measureStartPresent: 6, measuredFrameCount: 5);

        for (ulong present = 6; present <= 10; present++)
            correlator.RecordMeasuredPresent(present);

        // Warmup frames completing during start of measurement are discarded
        Assert.Equal(GpuSampleOutcome.DiscardedWarmupOrOutOfRange, correlator.Observe(4, 2.0, 0.5, 1.0));
        Assert.Equal(GpuSampleOutcome.DiscardedWarmupOrOutOfRange, correlator.Observe(5, 2.1, 0.5, 1.1));
        // Stale warmup present polled again is counted as duplicate, not recycled
        Assert.Equal(GpuSampleOutcome.Duplicate, correlator.Observe(5, 2.1, 0.5, 1.1));

        // Delayed valid measured frames arrive out-of-lockstep with CPU present
        Assert.Equal(GpuSampleOutcome.Accepted, correlator.Observe(6, 5.0, 1.2, 2.8));
        // Duplicate poll of LastCompletedGpuTiming must NOT be recycled
        Assert.Equal(GpuSampleOutcome.Duplicate, correlator.Observe(6, 5.0, 1.2, 2.8));
        Assert.Equal(GpuSampleOutcome.Accepted, correlator.Observe(7, 6.0, 1.5, 3.0));
        // Present 8 is missing (e.g. swapchain recreate / unpresented)
        Assert.Equal(GpuSampleOutcome.Accepted, correlator.Observe(9, 4.0, 1.0, 2.5));
        // Invalid negative timestamp for present 10 is discarded
        Assert.Equal(GpuSampleOutcome.DiscardedInvalid, correlator.Observe(10, -1.0, 0.2, 0.5));
        // Post-window drain frame 11 is out of range
        Assert.Equal(GpuSampleOutcome.DiscardedWarmupOrOutOfRange, correlator.Observe(11, 3.0, 0.5, 1.5));

        var summary = correlator.Summarize();
        Assert.Equal(5, summary.Accounting.RequestedSamples);
        Assert.Equal(3, summary.Accounting.ValidSamples);
        Assert.Equal(2, summary.Accounting.DuplicateSamples);
        Assert.Equal(4, summary.Accounting.DiscardedSamples);
        Assert.Equal(2, summary.Accounting.MissingSamples);

        Assert.NotNull(summary.TotalMs);
        Assert.Equal(3, summary.TotalMs.Value.Count);
        Assert.Equal(5.0, summary.TotalMs.Value.Mean, 6);
        Assert.NotNull(summary.EstimatedPostMs);
        // Post residuals: (5 - 1.2 - 2.8) = 1.0, (6 - 1.5 - 3.0) = 1.5, (4 - 1.0 - 2.5) = 0.5 -> mean 1.0
        Assert.Equal(1.0, summary.EstimatedPostMs.Value.Mean, 6);
    }

    [Fact]
    public void RegionRecorderDistinguishesTwoRegionsWithoutAllocating()
    {
        var recorder = new PerformanceRegionRecorder(["region.fast", "region.slow"], maxSamplesPerRegion: 10, measureThreadAllocations: true);
        var warm = recorder.BeginRegion(0);
        recorder.EndRegion(in warm);
        recorder.Reset();
        var beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10; i++)
        {
            var fast = recorder.BeginRegion(0);
            recorder.EndRegion(in fast);

            var slow = recorder.BeginRegion(1);
            recorder.EndRegion(in slow);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - beforeAlloc;
        Assert.Equal(0, allocated);

        var summaries = recorder.SummarizeAll();
        Assert.Equal(2, summaries.Count);
        Assert.Equal("region.fast", summaries[0].Name);
        Assert.Equal("region.slow", summaries[1].Name);
        Assert.Equal(10, summaries[0].Distribution.Count);
        Assert.Equal(10, summaries[1].Distribution.Count);
    }

    [Fact]
    public void RegionRecorderKeepsIndependentDistributions()
    {
        var recorder = new PerformanceRegionRecorder(["fast", "slow"], 2);
        recorder.RecordMilliseconds(1, 8);
        recorder.RecordMilliseconds(0, 1);
        recorder.RecordMilliseconds(1, 4);
        recorder.RecordMilliseconds(0, 3);
        var summaries = recorder.SummarizeAll();
        Assert.Equal(2, summaries[0].Distribution.Mean);
        Assert.Equal(6, summaries[1].Distribution.Mean);
    }

    [Fact]
    public void ComparatorCoversIdenticalGainP95OnlyAllocBoundaryZeroBaselineUnitDriverAndMissingMetrics()
    {
        var baseline = CreateSyntheticReport(
            commit: "aaa111",
            cpuMeanMs: 2.0,
            cpuP95Ms: 2.5,
            allocBytes: 0,
            gpuMeanMs: 5.0,
            gpuP95Ms: 6.0,
            gpuShadowMs: 1.5,
            gpuSceneMs: 2.5,
            drawCalls: 100,
            vramBytes: 64UL * 1024 * 1024);

        // 1. Identical pair (different commit allowed) -> Passed
        var same = CreateSyntheticReport(
            commit: "bbb222",
            cpuMeanMs: 2.0,
            cpuP95Ms: 2.5,
            allocBytes: 0,
            gpuMeanMs: 5.0,
            gpuP95Ms: 6.0,
            gpuShadowMs: 1.5,
            gpuSceneMs: 2.5,
            drawCalls: 100,
            vramBytes: 64UL * 1024 * 1024);
        var sameRes = PerformanceComparator.Compare(baseline, same);
        Assert.Equal(PerformanceDecisionStatus.Passed, sameRes.Status);
        Assert.Equal(0, sameRes.ExitCode);
        Assert.NotNull(sameRes.BenchmarkEvaluatorSummary);

        // 2. Improvement -> Passed
        var gain = CreateSyntheticReport("bbb222", 1.7, 2.1, 0, 4.4, 5.2, 1.3, 2.2, 96, 60UL * 1024 * 1024);
        var gainRes = PerformanceComparator.Compare(baseline, gain);
        Assert.Equal(PerformanceDecisionStatus.Passed, gainRes.Status);

        // 3. Regression ONLY in p95 while mean passes -> Regression
        var p95Only = CreateSyntheticReport("bbb222", 2.0, 3.1, 0, 5.0, 6.0, 1.5, 2.5, 100, 64UL * 1024 * 1024);
        var p95Res = PerformanceComparator.Compare(baseline, p95Only);
        Assert.Equal(PerformanceDecisionStatus.Regression, p95Res.Status);
        Assert.Equal(1, p95Res.ExitCode);
        Assert.Contains(p95Res.Violations, static v => v.Code == "PERF_CPU_P95_REGRESSION");

        // 4. Extra allocation -> Regression
        var allocReg = CreateSyntheticReport("bbb222", 2.0, 2.5, 128, 5.0, 6.0, 1.5, 2.5, 100, 64UL * 1024 * 1024);
        var allocRes = PerformanceComparator.Compare(baseline, allocReg);
        Assert.Equal(PerformanceDecisionStatus.Regression, allocRes.Status);
        Assert.Contains(allocRes.Violations, static v => v.Code == "PERF_ALLOC_REGRESSION");

        // 5. Exact threshold boundary (10% on mean = 2.2, 15% on p95 = 2.875) -> Passed
        var exactBoundary = CreateSyntheticReport("bbb222", 2.2, 2.875, 0, 5.5, 6.9, 1.725, 2.875, 102, 80UL * 1024 * 1024);
        var boundaryRes = PerformanceComparator.Compare(baseline, exactBoundary);
        Assert.Equal(PerformanceDecisionStatus.Passed, boundaryRes.Status);

        // 6. Zero baseline -> uses absolute delta, RelativeDelta is null (no Infinity)
        var zeroBase = CreateSyntheticReport("aaa111", 0.0, 0.0, 0, gpuMeanMs: null);
        var zeroCandOk = CreateSyntheticReport("bbb222", 0.03, 0.03, 0, gpuMeanMs: null);
        var zeroCandFail = CreateSyntheticReport("bbb222", 0.12, 0.12, 0, gpuMeanMs: null);
        var zeroOkRes = PerformanceComparator.Compare(zeroBase, zeroCandOk);
        Assert.Equal(PerformanceDecisionStatus.Passed, zeroOkRes.Status);
        Assert.Null(zeroOkRes.Metrics.First(static m => m.Metric == "wall_frame.mean").RelativeDelta);
        var zeroFailRes = PerformanceComparator.Compare(zeroBase, zeroCandFail);
        Assert.Equal(PerformanceDecisionStatus.Regression, zeroFailRes.Status);
        Assert.Null(zeroFailRes.Violations.First(static v => v.Code == "PERF_CPU_MEAN_REGRESSION").RelativeDelta);

        // 7. Unit mismatch -> Inconclusive
        var badUnit = same with
        {
            Aggregate = same.Aggregate with
            {
                WallFrameMeanMs = same.Aggregate.WallFrameMeanMs with { Unit = "us" }
            }
        };
        var unitRes = PerformanceComparator.Compare(baseline, badUnit);
        Assert.Equal(PerformanceDecisionStatus.Inconclusive, unitRes.Status);
        Assert.Equal(2, unitRes.ExitCode);
        Assert.Contains(unitRes.CompatibilityMismatches, static v => v.Code == "PERF_UNIT_MISMATCH");

        // 8. Divergent GPU driver -> Inconclusive
        var badDriver = same with
        {
            Environment = same.Environment with { GraphicsDriverVersion = "1.4.999" }
        };
        var driverRes = PerformanceComparator.Compare(baseline, badDriver);
        Assert.Equal(PerformanceDecisionStatus.Inconclusive, driverRes.Status);
        Assert.Contains(driverRes.CompatibilityMismatches, static m => m.Code == "PERF_INCOMPATIBLE_GPU_DRIVER");

        // 9. Optional missing metric does NOT mask mandatory failure
        var optMissingAndP95Fail = p95Only with
        {
            Runs = [p95Only.Runs[0] with { GpuTiming = p95Only.Runs[0].GpuTiming!.Value with { ShadowMs = null } }]
        };
        var optMaskRes = PerformanceComparator.Compare(baseline, optMissingAndP95Fail);
        Assert.Equal(PerformanceDecisionStatus.Regression, optMaskRes.Status);
        Assert.Contains(optMaskRes.Violations, static v => v.Code == "PERF_CPU_P95_REGRESSION");

        // 10. Required GPU metric missing -> fails
        var reqMissing = same with
        {
            Runs = [same.Runs[0] with { GpuTiming = null }]
        };
        var reqMissingRes = PerformanceComparator.Compare(baseline, reqMissing);
        Assert.Equal(PerformanceDecisionStatus.Regression, reqMissingRes.Status);
        Assert.Contains(reqMissingRes.Violations, static v => v.Code == "PERF_REQUIRED_METRIC_MISSING");
    }

    [Fact]
    public void ExternalConsumerCanFeedTypedSamplesAndDetectControlledRegionRegression()
    {
        // Demonstrates an external game/tool consumer feeding typed samples using ONLY Smoke.Diagnostics
        // (zero references to Smoke.Testing) and pinpointing a controlled regression in one region.
        var baseReport = CreateExternalConsumerReport(commit: "base-rev", navigationMs: 1);
        var regressedReport = CreateExternalConsumerReport(commit: "cand-rev", navigationMs: 2);

        var comparison = PerformanceComparator.Compare(baseReport, regressedReport);
        Assert.Equal(PerformanceDecisionStatus.Regression, comparison.Status);
        Assert.Contains(comparison.Violations, static v =>
            v.Code == "PERF_REGION_REGRESSION" && v.Region == "game.ai_navigation");
    }

    [Fact]
    public void ReportRoundTripPreservesMissingMemoryMetrics()
    {
        var report = CreateSyntheticReport("baseline", 1, 2, 0, null);
        var run = report.Runs.Single();
        var memory = run.Memory with
        {
            ThreadAllocatedBytes = null,
            ThreadAllocatedBytesPerFrame = null,
            AllocationScope = "not-measured",
            ManagedHeapBytes = null,
            ProcessWorkingSetBytes = null
        };
        var updated = run with { Memory = memory };
        var unmeasured = report with
        {
            Config = report.Config with { FrameAllocationsMeasured = false },
            Runs = [updated],
            Aggregate = PerformanceReportSerializer.AggregateRuns([updated], report.Budgets)
        };
        var restored = PerformanceReportSerializer.Deserialize(PerformanceReportSerializer.Serialize(unmeasured));
        Assert.Equal(memory, Assert.Single(restored.Runs).Memory);
        Assert.Null(restored.Aggregate.ManagedHeapBytesMedian);
        Assert.Null(restored.Aggregate.ProcessWorkingSetBytesMedian);
        Assert.Null(restored.Aggregate.ThreadAllocatedBytesMax);
        Assert.Equal(PerformanceDecisionStatus.Passed, PerformanceComparator.Compare(unmeasured, restored).Status);
    }

    [Fact]
    public void RejectsIncompleteWorkAndRebuildsStaleAggregates()
    {
        var report = CreateSyntheticReport("base", 1, 2, 0, null);
        var run = report.Runs.Single();
        void Reject(PerformanceRunMeasurement invalid) =>
            Assert.Throws<InvalidDataException>(() => PerformanceComparator.Compare(report, report with { Runs = [invalid] }));

        Reject(run with { SimulationSteps = 59 });
        Reject(run with { SimulationSteps = 0, Invariants = run.Invariants with { ExpectedSteps = 0, ActualSteps = 0 } });
        Reject(run with { Memory = run.Memory with { ThreadAllocatedBytesPerFrame = 1 } });
        Reject(run with { WallFrameTimeMs = run.WallFrameTimeMs with { Mean = 100 } });
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PerformanceComparator.Compare(report, report, report.Budgets with { MaxRegionMeanRegressionRatio = double.NaN }));
        Reject(run with { WallFrameTimeMs = run.WallFrameTimeMs with { Count = 10 } });
        Reject(run with { WallFrameTimeMs = run.WallFrameTimeMs with { Mean = double.NaN } });
        Reject(run with { Invariants = run.Invariants with { Verified = false } });
        Reject(run with { Memory = run.Memory with { ThreadAllocatedBytes = null } });
        var stale = report with { Runs = [run with { Memory = run.Memory with
            { ThreadAllocatedBytes = 60, ThreadAllocatedBytesPerFrame = 1 } }] };
        Assert.Equal(PerformanceDecisionStatus.Regression, PerformanceComparator.Compare(report, stale).Status);
        var unknown = report with { Environment = report.Environment with { CpuDescription = "unknown" } };
        Assert.Equal(PerformanceDecisionStatus.Inconclusive, PerformanceComparator.Compare(unknown, unknown).Status);
        var differentSdk = report with { Environment = report.Environment with { SdkVersion = "other" } };
        Assert.Equal(PerformanceDecisionStatus.Inconclusive, PerformanceComparator.Compare(report, differentSdk).Status);
    }

    [Fact]
    public void MissingOrDuplicateReportFieldsCannotSilentlyDefault()
    {
        var json = PerformanceReportSerializer.Serialize(CreateSyntheticReport("base", 1, 2, 0, null));
        Assert.Throws<System.Text.Json.JsonException>(() =>
            PerformanceReportSerializer.Deserialize(json.Replace("\"budgets\"", "\"omitted\"")));
        Assert.Throws<System.Text.Json.JsonException>(() =>
            PerformanceReportSerializer.Deserialize(json.Insert(1, "\"seed\": 42,")));
    }

    [Fact]
    public void BudgetRequiresGpuCoverageAcrossAllRepetitions()
    {
        var report = CreateSyntheticReport("base", 1, 2, 0, 5, 6, 1, 2, 100);
        var first = report.Runs.Single();
        var second = first with { RunIndex = 2 };
        var baseline = report with
        {
            Config = report.Config with { Runs = 2, GpuRequired = false },
            Runs = [first, second],
            Aggregate = PerformanceReportSerializer.AggregateRuns([first, second], report.Budgets)
        };
        var candidate = baseline with { Runs = [first, second with { GpuTiming = null }] };
        var comparison = PerformanceComparator.Compare(baseline, candidate);
        Assert.Equal(PerformanceDecisionStatus.Regression, comparison.Status);
        Assert.Contains(comparison.Violations, v => v.Code == "PERF_REQUIRED_METRIC_MISSING");
        Assert.Equal(PerformanceDecisionStatus.Passed, PerformanceComparator.Compare(baseline, candidate,
            report.Budgets with { RequireGpuMetrics = false }).Status);
    }

    [Fact]
    public void EvenRunCountUsesBothMiddleValuesForCpuBudget()
    {
        var report = CreateSyntheticReport("base", 1, 2, 0, null);
        var slower = CreateSyntheticReport("candidate", 3, 4, 0, null);
        var aggregate = PerformanceReportSerializer.AggregateRuns([report.Runs[0], slower.Runs[0]], report.Budgets);
        Assert.Equal(2, aggregate.WallFrameMeanMs.Median);
    }

    [Fact]
    public void MissingRegionIsNotAnOptimization()
    {
        var baseline = CreateExternalConsumerReport("base", 1);
        var candidate = CreateExternalConsumerReport("candidate", 1);
        candidate.Runs[0].Regions.RemoveAt(1);
        var result = PerformanceComparator.Compare(baseline, candidate);
        Assert.Equal(PerformanceDecisionStatus.Inconclusive, result.Status);
        Assert.Contains(result.CompatibilityMismatches, m => m.Code == "PERF_INCOMPATIBLE_REGIONS");
    }

    private static PerformanceReport CreateExternalConsumerReport(string commit, double navigationMs)
    {
        var recorder = new PerformanceRegionRecorder(["game.input_step", "game.ai_navigation"], maxSamplesPerRegion: 30);
        var frameSamples = new double[30];
        for (var i = 0; i < frameSamples.Length; i++)
        {
            recorder.RecordMilliseconds(0, .25);
            recorder.RecordMilliseconds(1, navigationMs);
            frameSamples[i] = .25 + navigationMs;
        }

        FrameSampleStatistics.TrySummarize(frameSamples, out var frameDist);
        var run = new PerformanceRunMeasurement(
            RunIndex: 1,
            Startup: new StartupPhaseMetrics("first-host-in-process", false, 0.1, 0.0, 0.0, "not-applicable", null),
            WallFrameTimeMs: frameDist,
            Regions: recorder.SummarizeAll(),
            SimulationSteps: 30,
            DiscardedTimeMs: 0.0,
            Memory: new MemoryMeasurementSummary(0, 0, "current-thread-synchronous", 0, 0, 0, 1024 * 1024, 32 * 1024 * 1024, 32 * 1024 * 1024),
            GpuTiming: null,
            RenderCounters: null,
            GpuMemory: null,
            Invariants: new WorkloadInvariantSummary(true, 30, 30, 1, "30 updates"));

        var budgets = new PerformanceBudgetPolicy(MaxAllocatedBytes: 0, ZeroBaselineAbsoluteToleranceMs: 0.005);
        var aggregate = PerformanceReportSerializer.AggregateRuns([run], budgets);
        return new PerformanceReport(
            SchemaVersion: PerformanceReport.CurrentSchemaVersion,
            ScenarioId: "external-game-ai-loop",
            Seed: 1337,
            Methodology: "external-typed-consumer",
            TimestampUtc: DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ScenarioParameters: new Dictionary<string, string>(StringComparer.Ordinal) { ["frames"] = "30" },
            Environment: new PerformanceEnvironmentMetadata(
                GitCommit: commit,
                BuildConfiguration: "Release",
                RuntimeDescription: ".NET 11",
                SdkVersion: "11.0",
                OsDescription: "TestOS",
                ProcessArchitecture: "X64",
                CpuDescription: "TestCPU",
                LogicalCpuCount: 8,
                GraphicsBackend: "not-applicable",
                GraphicsDevice: "not-applicable",
                GraphicsDriverVersion: "not-applicable",
                Resolution: "not-applicable",
                QualityPreset: "not-applicable",
                VSyncEnabled: null,
                RenderScale: null,
                FixedFrequencyHz: 60.0,
                WorkerCount: 1,
                VulkanValidationEnabled: null,
                ActiveInstrumentation: ["opt-in-region-timer"]),
            Config: new PerformanceMeasurementConfig(0, 30, 1, 1.0 / 60.0, false, false, true, true),
            Runs: [run],
            Aggregate: aggregate,
            Budgets: budgets);
    }

    private static PerformanceReport CreateSyntheticReport(
        string commit,
        double cpuMeanMs,
        double cpuP95Ms,
        long allocBytes,
        double? gpuMeanMs,
        double? gpuP95Ms = null,
        double? gpuShadowMs = null,
        double? gpuSceneMs = null,
        int? drawCalls = null,
        ulong? vramBytes = null)
    {
        var hasGpu = gpuMeanMs.HasValue;
        var dist = new SampleDistributionSummary(60, cpuMeanMs, cpuMeanMs * 0.9, cpuMeanMs, cpuP95Ms, cpuP95Ms * 1.05, cpuP95Ms * 1.1, 0.05, false);
        var gpuDist = gpuMeanMs.HasValue
            ? new SampleDistributionSummary(60, gpuMeanMs.Value, gpuMeanMs.Value * 0.9, gpuMeanMs.Value, gpuP95Ms ?? gpuMeanMs.Value * 1.1, gpuP95Ms ?? gpuMeanMs.Value * 1.15, gpuP95Ms ?? gpuMeanMs.Value * 1.2, 0.1, false)
            : (SampleDistributionSummary?)null;
        var shadowDist = gpuShadowMs.HasValue
            ? new SampleDistributionSummary(60, gpuShadowMs.Value, gpuShadowMs.Value, gpuShadowMs.Value, gpuShadowMs.Value, gpuShadowMs.Value, gpuShadowMs.Value, 0.0, false)
            : (SampleDistributionSummary?)null;
        var sceneDist = gpuSceneMs.HasValue
            ? new SampleDistributionSummary(60, gpuSceneMs.Value, gpuSceneMs.Value, gpuSceneMs.Value, gpuSceneMs.Value, gpuSceneMs.Value, gpuSceneMs.Value, 0.0, false)
            : (SampleDistributionSummary?)null;
        var postVal = gpuMeanMs.HasValue && gpuShadowMs.HasValue && gpuSceneMs.HasValue
            ? Math.Max(0.0, gpuMeanMs.Value - gpuShadowMs.Value - gpuSceneMs.Value)
            : (double?)null;
        var postDist = postVal.HasValue
            ? new SampleDistributionSummary(60, postVal.Value, postVal.Value, postVal.Value, postVal.Value, postVal.Value, postVal.Value, 0.0, false)
            : (SampleDistributionSummary?)null;

        var run = new PerformanceRunMeasurement(
            RunIndex: 1,
            Startup: new StartupPhaseMetrics("first-host-in-process", false, 5.0, 2.0, 10.0, hasGpu ? "warm" : "not-applicable", hasGpu ? 12.0 : null),
            WallFrameTimeMs: dist,
            Regions: [],
            SimulationSteps: 60,
            DiscardedTimeMs: 0.0,
            Memory: new MemoryMeasurementSummary(allocBytes, allocBytes / 60.0, "current-thread-synchronous", 0, 0, 0, 4 * 1024 * 1024, 64 * 1024 * 1024, 64 * 1024 * 1024),
            GpuTiming: hasGpu ? new GpuTimingSummary(new GpuTimingSampleAccounting(60, 60, 0, 0, 0), gpuDist, shadowDist, sceneDist, postDist) : null,
            RenderCounters: drawCalls.HasValue ? new RenderCounterSummary(drawCalls.Value, drawCalls.Value, 100, 10000, 60) : null,
            GpuMemory: vramBytes.HasValue ? new GpuMemorySummary(vramBytes.Value, vramBytes.Value, 1024 * 1024, vramBytes.Value, null) : null,
            Invariants: new WorkloadInvariantSummary(true, 60, 60, 100, "ok"));

        var budgets = new PerformanceBudgetPolicy(RequireGpuMetrics: hasGpu, MaxAllocatedBytes: 0);
        var aggregate = PerformanceReportSerializer.AggregateRuns([run], budgets);

        return new PerformanceReport(
            SchemaVersion: PerformanceReport.CurrentSchemaVersion,
            ScenarioId: hasGpu ? "render-shadows-scene" : "sim-workload",
            Seed: 1337,
            Methodology: hasGpu ? "vulkan-rendered" : "headless-simulation",
            TimestampUtc: "2026-12-29T00:00:00.0000000+00:00",
            ScenarioParameters: new Dictionary<string, string>(StringComparer.Ordinal) { ["frames"] = "60" },
            Environment: new PerformanceEnvironmentMetadata(
                GitCommit: commit,
                BuildConfiguration: "Release",
                RuntimeDescription: ".NET 11.0",
                SdkVersion: "11.0.100",
                OsDescription: "Windows 11",
                ProcessArchitecture: "X64",
                CpuDescription: "TestCPU",
                LogicalCpuCount: 16,
                GraphicsBackend: hasGpu ? "Vulkan" : "not-applicable",
                GraphicsDevice: hasGpu ? "TestGPU" : "not-applicable",
                GraphicsDriverVersion: hasGpu ? "1.3.280" : "not-applicable",
                Resolution: hasGpu ? "960x540" : "not-applicable",
                QualityPreset: hasGpu ? "High" : "not-applicable",
                VSyncEnabled: hasGpu ? false : null,
                RenderScale: hasGpu ? 1.0f : null,
                FixedFrequencyHz: 60.0,
                WorkerCount: 1,
                VulkanValidationEnabled: hasGpu ? false : null,
                ActiveInstrumentation: hasGpu ? ["vulkan-gpu-timestamps"] : ["monotonic-stopwatch"]),
            Config: new PerformanceMeasurementConfig(30, 60, 1, 1.0 / 60.0, hasGpu, hasGpu, true, true),
            Runs: [run],
            Aggregate: aggregate,
            Budgets: budgets);
    }
}
