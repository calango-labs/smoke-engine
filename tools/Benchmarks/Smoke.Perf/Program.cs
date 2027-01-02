using Smoke.Diagnostics;
using System.Globalization;
using System.Text;

namespace Smoke.Perf;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        var command = args[0].ToLowerInvariant();
        return command switch
        {
            "measure" => await RunMeasureCommandAsync(args, 1),
            "compare" => RunCompareCommand(args.AsSpan(1)),
            "list-scenarios" => RunListScenarios(),
            _ => FailUsage($"Unknown command '{args[0]}'.")
        };
    }

    private static int RunListScenarios()
    {
        Console.WriteLine("Headless scenarios (cross-platform, no GPU/window):");
        Console.WriteLine("  sim-empty-control    Empty GameHost control (0 subsystems, 0 steady-state allocations)");
        Console.WriteLine("  gameplay-patrol      GameHost agents, proximity queries, moving character and physics world");
        Console.WriteLine("  sim-workload         Seeded GameHost simulation with 2 opt-in regions (kinematics, spatial_query)");
        Console.WriteLine("  physics-rigid        PhysicsWorld rigid-body stack with vehicles disabled");
        Console.WriteLine("  physics-vehicle-off  PhysicsWorld vehicle with contact tracking disabled");
        Console.WriteLine("  physics-vehicle-on   PhysicsWorld vehicle with contact tracking enabled");
        Console.WriteLine();
        Console.WriteLine("Rendered GPU scenarios (explicit Vulkan/Metal desktop):");
        Console.WriteLine("  render-shadows-scene Instanced 3D box scene with directional shadows and GPU timestamps");
        Console.WriteLine("  render-characters    Animated skinned characters with directional shadows and GPU timestamps");
        Console.WriteLine("  render-characters-lod The same characters with two simpler levels of detail");
        Console.WriteLine("  render-static         A field of --entities static meshes with about 6,000 triangles each");
        Console.WriteLine("  render-static-lod     The same meshes with two simpler levels of detail");
        Console.WriteLine("  render-clouds-off    Clear-sky viewport with volumetric clouds disabled");
        Console.WriteLine("  render-clouds-on     Volumetric clouds (Medium) with GPU timestamps");
        return 0;
    }

    private static async Task<int> RunMeasureCommandAsync(string[] fullArgs, int startIndex)
    {
        var args = fullArgs[startIndex..];
        string? scenario = null;
        int seed = 1337;
        int warmup = 30;
        int frames = 120;
        int runs = 3;
        string? outputDir = null;
        int entities = 200;
        bool entitiesSpecified = false;
        int workers = 1;
        int width = 960;
        int height = 540;
        string preset = "High";
        bool requireGpu = false;
        bool enableRegions = true;
        bool enableAllocs = true;
        bool enableValidation = false;
        int timeoutSeconds = 300;

        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                switch (arg)
                {
                    case "--scenario":
                        scenario = RequireValue(args, ref i, arg);
                        break;
                    case "--seed":
                        seed = ParseInt(RequireValue(args, ref i, arg), arg, int.MinValue, int.MaxValue);
                        break;
                    case "--warmup":
                        warmup = ParseInt(RequireValue(args, ref i, arg), arg, 0, 100_000);
                        break;
                    case "--frames":
                        frames = ParseInt(RequireValue(args, ref i, arg), arg, 1, 1_000_000);
                        break;
                    case "--runs":
                        runs = ParseInt(RequireValue(args, ref i, arg), arg, 1, 50);
                        break;
                    case "--output":
                        outputDir = RequireValue(args, ref i, arg);
                        break;
                    case "--entities":
                        entities = ParseInt(RequireValue(args, ref i, arg), arg, 1, 1_000_000);
                        entitiesSpecified = true;
                        break;
                    case "--workers":
                        workers = ParseInt(RequireValue(args, ref i, arg), arg, 1, 64);
                        break;
                    case "--width":
                        width = ParseInt(RequireValue(args, ref i, arg), arg, 64, 7680);
                        break;
                    case "--height":
                        height = ParseInt(RequireValue(args, ref i, arg), arg, 64, 4320);
                        break;
                    case "--preset":
                        preset = RequireValue(args, ref i, arg);
                        break;
                    case "--require-gpu":
                        requireGpu = true;
                        break;
                    case "--no-regions":
                        enableRegions = false;
                        break;
                    case "--no-allocs":
                        enableAllocs = false;
                        break;
                    case "--validation":
                        enableValidation = true;
                        break;
                    case "--timeout-seconds":
                        timeoutSeconds = ParseInt(RequireValue(args, ref i, arg), arg, 1, 3600);
                        break;
                    default:
                        return FailUsage($"Unknown option '{arg}' for measure.");
                }
            }

            if (string.IsNullOrWhiteSpace(scenario))
                return FailUsage("Missing required --scenario <id>.");
            if (string.IsNullOrWhiteSpace(outputDir))
                return FailUsage("Missing required --output <directory>.");

            var isHeadless = HeadlessScenarios.IsHeadlessScenario(scenario);
            var isRendered = RenderedScenarios.IsRenderedScenario(scenario);
            if (!isHeadless && !isRendered)
                return FailUsage($"Unknown scenario '{scenario}'. Run 'list-scenarios' to inspect valid IDs.");
            if (isHeadless && requireGpu)
                return FailInfra($"Scenario '{scenario}' is headless and cannot satisfy --require-gpu.");

            if (!entitiesSpecified)
            {
                entities = scenario.ToLowerInvariant() switch
                {
                    HeadlessScenarios.SimWorkload => 1500,
                    HeadlessScenarios.PhysicsRigid => 100,
                    RenderedScenarios.RenderShadowsScene => 256,
                    _ => 100
                };
            }

            var resolvedOutDir = Path.GetFullPath(outputDir);
            var reportPath = Path.Combine(resolvedOutDir, "measurement.json");
            if (Directory.Exists(resolvedOutDir) || File.Exists(resolvedOutDir))
                return FailInfra($"Refusing to overwrite existing measurement at '{reportPath}'. Use a fresh --output directory.");

            var measureOptions = new MeasureOptions(
                ScenarioId: scenario.ToLowerInvariant(),
                Seed: seed,
                WarmupFrames: warmup,
                MeasuredFrames: frames,
                Runs: runs,
                OutputDirectory: resolvedOutDir,
                Entities: entities,
                Workers: workers,
                Width: width,
                Height: height,
                QualityPreset: preset,
                RequireGpu: requireGpu || isRendered,
                EnableRegions: enableRegions,
                EnableAllocations: enableAllocs,
                EnableVulkanValidation: enableValidation,
                TimeoutSeconds: timeoutSeconds);

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            ConsoleCancelEventHandler cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                timeoutCts.Cancel();
            };
            Console.CancelKeyPress += cancelHandler;

            PerformanceReport report;
            try
            {
                report = isHeadless
                    ? HeadlessScenarios.Run(measureOptions, timeoutCts.Token)
                    : await RenderedScenarios.RunAsync(measureOptions, timeoutCts.Token);
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
            }

            if (!report.Aggregate.AllInvariantsVerified)
                return FailInfra($"Scenario '{report.ScenarioId}' failed workload invariant verification; refusing to write a valid baseline.");

            timeoutCts.Token.ThrowIfCancellationRequested();
            var summary = FormatMeasurementSummary(report);
            Publish(resolvedOutDir, "measurement.json", path => PerformanceReportSerializer.WriteToFile(path, report), summary);
            Console.WriteLine(summary);
            Console.WriteLine($"Report: {reportPath}");
            return (int)PerformanceDecisionStatus.Passed;
        }
        catch (OperationCanceledException)
        {
            return FailInfra("Measurement cancelled or timed out; no baseline file was written.");
        }
        catch (Exception ex)
        {
            return FailInfra($"Measurement failed: {ex.Message}");
        }
    }

    private static int RunCompareCommand(ReadOnlySpan<string> args)
    {
        string? baselinePath = null;
        string? candidatePath = null;
        string? outputDir = null;

        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                switch (arg)
                {
                    case "--baseline":
                        baselinePath = RequireValue(args, ref i, arg);
                        break;
                    case "--candidate":
                        candidatePath = RequireValue(args, ref i, arg);
                        break;
                    case "--output":
                        outputDir = RequireValue(args, ref i, arg);
                        break;
                    default:
                        return FailUsage($"Unknown option '{arg}' for compare.");
                }
            }

            if (string.IsNullOrWhiteSpace(baselinePath))
                return FailUsage("Missing required --baseline <file>.");
            if (string.IsNullOrWhiteSpace(candidatePath))
                return FailUsage("Missing required --candidate <file>.");
            if (string.IsNullOrWhiteSpace(outputDir))
                return FailUsage("Missing required --output <directory>.");

            var resolvedOutDir = Path.GetFullPath(outputDir);
            var comparisonPath = Path.Combine(resolvedOutDir, "comparison.json");
            if (Directory.Exists(resolvedOutDir) || File.Exists(resolvedOutDir))
                return FailInfra($"Refusing to overwrite existing comparison at '{comparisonPath}'. Use a fresh --output directory.");

            var baseline = PerformanceReportSerializer.ReadFromFile(baselinePath);
            var candidate = PerformanceReportSerializer.ReadFromFile(candidatePath);
            var result = PerformanceComparator.Compare(baseline, candidate);

            Publish(resolvedOutDir, "comparison.json", path => PerformanceComparator.WriteToFile(path, result), result.ShortSummary);
            Console.WriteLine(result.ShortSummary);
            if (result.Violations.Count > 0)
            {
                foreach (var violation in result.Violations)
                    Console.WriteLine($"  - [{violation.Code}] {violation.Region}.{violation.Metric}: {violation.Message}");
            }
            if (result.CompatibilityMismatches.Count > 0)
            {
                foreach (var mismatch in result.CompatibilityMismatches)
                    Console.WriteLine($"  - [{mismatch.Code}] {mismatch.Field}: '{mismatch.BaselineValue}' vs '{mismatch.CandidateValue}' ({mismatch.Reason})");
            }
            if (result.Warnings.Count > 0)
            {
                foreach (var warning in result.Warnings)
                    Console.WriteLine($"  ! {warning}");
            }
            Console.WriteLine($"Comparison: {comparisonPath}");
            return result.ExitCode;
        }
        catch (Exception ex)
        {
            return FailInfra($"Comparison failed: {ex.Message}");
        }
    }

    // Stage both files beside the destination. Directory.Move refuses an existing target,
    // including one created by a second runner after the initial check.
    private static void Publish(string destination, string reportName, Action<string> writeReport, string summary)
    {
        destination = Path.TrimEndingDirectorySeparator(destination);
        var staging = Directory.CreateDirectory(destination + ".tmp-" + Guid.NewGuid().ToString("N"));
        var reportPath = Path.Combine(staging.FullName, reportName);
        var summaryPath = Path.Combine(staging.FullName, "summary.txt");
        try
        {
            writeReport(reportPath);
            using (var file = new FileStream(summaryPath, FileMode.CreateNew, FileAccess.Write))
                file.Write(Encoding.UTF8.GetBytes(summary + Environment.NewLine));
            Directory.Move(staging.FullName, destination);
        }
        catch
        {
            File.Delete(reportPath);
            File.Delete(summaryPath);
            staging.Delete();
            throw;
        }
    }

    private static string FormatMeasurementSummary(PerformanceReport report)
    {
        var agg = report.Aggregate;
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture,
            $"MEASURED | {report.ScenarioId} ({report.Methodology}, runs={agg.RunCount}, frames={report.Config.MeasuredFrames}, warmup={report.Config.WarmupFrames}, seed={report.Seed})");
        sb.Append(CultureInfo.InvariantCulture,
            $" | frame mean={agg.WallFrameMeanMs.Median:F4} ms (spread {agg.WallFrameMeanMs.RelativeSpread:P1}), p50={agg.WallFrameP50Ms.Median:F4} ms, p95={agg.WallFrameP95Ms.Median:F4} ms, p99={agg.WallFrameP99Ms.Median:F4} ms");
        if (agg.GpuTotalMeanMs.Value is { } gpuMean)
        {
            sb.Append(CultureInfo.InvariantCulture,
                $" | GPU mean={gpuMean:F3} ms (shadow={agg.GpuShadowMeanMs.Value:F3}, scene={agg.GpuSceneMeanMs.Value:F3}, estPost={agg.GpuEstimatedPostMeanMs.Value:F3}, valid={agg.GpuSampleAccounting?.ValidSamples ?? 0}/{agg.GpuSampleAccounting?.RequestedSamples ?? 0})");
        }
        if (agg.DrawCalls.Value is { } draws)
            sb.Append(CultureInfo.InvariantCulture, $" | draws={draws:F0}");
        sb.Append(CultureInfo.InvariantCulture,
            $" | allocMax={agg.ThreadAllocatedBytesMax?.ToString(CultureInfo.InvariantCulture) ?? "not-measured"} | ws={agg.ProcessWorkingSetBytesMedian / (1024.0 * 1024.0):F1} MB | gc={agg.GcGen0Total}/{agg.GcGen1Total}/{agg.GcGen2Total}");
        foreach (var region in agg.RegionMeanMs.OrderByDescending(pair => pair.Value.Median))
            sb.Append(CultureInfo.InvariantCulture, $" | {region.Key}={region.Value.Median:F4} ms");
        if (agg.HighNoiseWarning)
            sb.Append(" | HIGH-NOISE-WARNING");
        return sb.ToString();
    }

    private static string RequireValue(ReadOnlySpan<string> args, ref int index, string option)
    {
        if (index + 1 >= args.Length)
            throw new ArgumentException($"Option '{option}' requires a value.");
        return args[++index];
    }

    private static int ParseInt(string raw, string option, int min, int max)
    {
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
            throw new ArgumentOutOfRangeException(option, raw, $"Option '{option}' must be an integer in [{min}, {max}].");
        return value;
    }

    private static int FailUsage(string message)
    {
        Console.Error.WriteLine($"ERROR: {message}");
        PrintUsage();
        return (int)PerformanceDecisionStatus.Error;
    }

    private static int FailInfra(string message)
    {
        Console.Error.WriteLine($"ERROR: {message}");
        return (int)PerformanceDecisionStatus.Error;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Smoke.Perf - Automated performance measurement and regression comparison");
        Console.WriteLine("Commands:");
        Console.WriteLine("  measure --scenario <id> --output <dir> [--seed 1337] [--warmup 30] [--frames 120] [--runs 3]");
        Console.WriteLine("          [--entities <n>] [--workers <n>] [--width 960] [--height 540] [--preset High]");
        Console.WriteLine("          [--require-gpu] [--no-regions] [--no-allocs] [--validation] [--timeout-seconds 300]");
        Console.WriteLine("  compare --baseline <file> --candidate <file> --output <dir>");
        Console.WriteLine("  list-scenarios");
        Console.WriteLine("Exit codes: 0=Passed, 1=Regression, 2=Inconclusive, 3=Error");
    }
}
