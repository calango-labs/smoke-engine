using Smoke.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class SmokePerfCliTests
{
    [Fact]
    public async Task PatrolMeasuresActualSubsystemsAndRejectsIncompatibleOrEmptyReports()
    {
        var root = Directory.CreateTempSubdirectory("smoke-perf-");
        try
        {
            string PathFor(string name) => Path.Combine(root.FullName, name);
            Task<int> Measure(string dir, params string[] extra) => Smoke.Perf.Program.Main([
                "measure", "--scenario", "gameplay-patrol", "--entities", "32", "--warmup", "10",
                "--frames", "30", "--runs", "1", "--output", PathFor(dir), ..extra]);
            Task<int> Compare(string candidate, string dir) => Smoke.Perf.Program.Main([
                "compare", "--baseline", PathFor("base/measurement.json"),
                "--candidate", PathFor(candidate), "--output", PathFor(dir)]);

            Assert.Equal(0, await Measure("base"));
            var report = PerformanceReportSerializer.ReadFromFile(PathFor("base/measurement.json"));
            var run = Assert.Single(report.Runs);
            Assert.Equal(33, run.Invariants.ObjectCount);
            Assert.True(run.Invariants.Verified);
            Assert.Contains("gameplay.character", report.Aggregate.RegionMeanMs.Keys);
            Assert.Contains("physics.world_step", report.Aggregate.RegionMeanMs.Keys);
            Assert.Equal(4, run.Regions.Count);
            Assert.All(run.Regions, r => Assert.Equal(30, r.Distribution.Count));
            Assert.NotEmpty(report.Environment.SdkVersion);

            Assert.Equal(0, await Measure("off", "--no-allocs", "--no-regions"));
            var off = PerformanceReportSerializer.ReadFromFile(PathFor("off/measurement.json"));
            Assert.Null(off.Aggregate.ThreadAllocatedBytesMax);
            Assert.Null(off.Aggregate.ThreadAllocatedBytesMedian);
            Assert.Empty(off.Aggregate.RegionMeanMs);
            Assert.Equal(2, await Compare("off/measurement.json", "different"));
            PerformanceReportSerializer.WriteToFile(PathFor("empty.json"), report with { Runs = [] });
            Assert.Equal(3, await Compare("empty.json", "empty"));
            Directory.CreateDirectory(PathFor("occupied"));
            File.WriteAllText(PathFor("occupied/summary.txt"), "keep");
            Assert.Equal(3, await Compare("base/measurement.json", "occupied"));
            Assert.Equal(3, await Measure("occupied"));
            Assert.Equal("keep", File.ReadAllText(PathFor("occupied/summary.txt")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MeasureAndCompareHeadlessScenariosProduceValidJsonAndExpectedExitCodes()
    {
        var root = Path.Combine(Path.GetTempPath(), $"smoke-perf-test-{Guid.NewGuid():N}");
        try
        {
            var baseDir = Path.Combine(root, "base");
            var candDir = Path.Combine(root, "cand");
            var cmpDir = Path.Combine(root, "cmp");

            var baseExit = await Smoke.Perf.Program.Main([
                "measure", "--scenario", "sim-workload", "--seed", "1337",
                "--warmup", "5", "--frames", "25", "--runs", "2",
                "--entities", "128", "--output", baseDir
            ]);
            Assert.Equal(0, baseExit);

            var baseReportPath = Path.Combine(baseDir, "measurement.json");
            Assert.True(File.Exists(baseReportPath));
            var baseReport = PerformanceReportSerializer.ReadFromFile(baseReportPath);
            Assert.Equal("sim-workload", baseReport.ScenarioId);
            Assert.Equal(2, baseReport.Runs.Count);
            Assert.True(baseReport.Aggregate.AllInvariantsVerified);
            Assert.Equal(0, baseReport.Aggregate.ThreadAllocatedBytesMax);
            Assert.Contains("simulation.kinematics", baseReport.Aggregate.RegionMeanMs.Keys);
            Assert.Contains("simulation.spatial_query", baseReport.Aggregate.RegionMeanMs.Keys);
            Assert.Null(baseReport.Aggregate.GpuTotalMeanMs.Value);

            var candExit = await Smoke.Perf.Program.Main([
                "measure", "--scenario", "sim-workload", "--seed", "1337",
                "--warmup", "5", "--frames", "25", "--runs", "2",
                "--entities", "128", "--output", candDir
            ]);
            Assert.Equal(0, candExit);

            // Compare identical baseline against itself -> exit 0
            var cmpExit = await Smoke.Perf.Program.Main([
                "compare", "--baseline", baseReportPath, "--candidate", baseReportPath, "--output", cmpDir
            ]);
            Assert.Equal(0, cmpExit);
            var cmpJson = File.ReadAllText(Path.Combine(cmpDir, "comparison.json"));
            using var doc = JsonDocument.Parse(cmpJson);
            Assert.Equal("Passed", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal(0, doc.RootElement.GetProperty("exitCode").GetInt32());

            // Refusing to overwrite existing comparison -> exit 3
            var overwriteExit = await Smoke.Perf.Program.Main([
                "compare", "--baseline", baseReportPath, "--candidate", baseReportPath, "--output", cmpDir
            ]);
            Assert.Equal(3, overwriteExit);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CompareCliHandlesRegressionInconclusiveTruncatedFileAndWriteFailure()
    {
        var root = Path.Combine(Path.GetTempPath(), $"smoke-perf-cli-err-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var baseDir = Path.Combine(root, "base");
            var exit = await Smoke.Perf.Program.Main([
                "measure", "--scenario", "sim-empty-control", "--seed", "1337",
                "--warmup", "10", "--frames", "30", "--runs", "1", "--output", baseDir
            ]);
            Assert.Equal(0, exit);

            var basePath = Path.Combine(baseDir, "measurement.json");
            var baseReport = PerformanceReportSerializer.ReadFromFile(basePath);

            // Synthetic regression (extra allocations + higher p95) -> exit 1
            var regressed = baseReport with
            {
                Runs = baseReport.Runs.Select(run => run with
                {
                    Memory = run.Memory with { ThreadAllocatedBytes = 1024, ThreadAllocatedBytesPerFrame = 1024d / run.WallFrameTimeMs.Count },
                    WallFrameTimeMs = run.WallFrameTimeMs with
                    {
                        P95 = run.WallFrameTimeMs.P95 + 5, P99 = run.WallFrameTimeMs.P99 + 5, Max = run.WallFrameTimeMs.Max + 5
                    }
                }).ToList()
            };
            var regPath = Path.Combine(root, "regressed.json");
            PerformanceReportSerializer.WriteToFile(regPath, regressed);

            var regCmpExit = await Smoke.Perf.Program.Main([
                "compare", "--baseline", basePath, "--candidate", regPath, "--output", Path.Combine(root, "cmp-reg")
            ]);
            Assert.Equal(1, regCmpExit);

            // Incompatible seed -> exit 2
            var diffSeed = baseReport with { Seed = 9999 };
            var diffSeedPath = Path.Combine(root, "diff-seed.json");
            PerformanceReportSerializer.WriteToFile(diffSeedPath, diffSeed);

            var incCmpExit = await Smoke.Perf.Program.Main([
                "compare", "--baseline", basePath, "--candidate", diffSeedPath, "--output", Path.Combine(root, "cmp-inc")
            ]);
            Assert.Equal(2, incCmpExit);

            // Truncated JSON file -> exit 3
            var truncPath = Path.Combine(root, "truncated.json");
            File.WriteAllText(truncPath, "{\"schemaVersion\": 1, \"scenarioId\":");
            var truncExit = await Smoke.Perf.Program.Main([
                "compare", "--baseline", basePath, "--candidate", truncPath, "--output", Path.Combine(root, "cmp-trunc")
            ]);
            Assert.Equal(3, truncExit);

            // Write failure (output path points to an existing regular file) -> exit 3
            var blockingFile = Path.Combine(root, "not-a-directory");
            File.WriteAllText(blockingFile, "lock");
            var writeFailExit = await Smoke.Perf.Program.Main([
                "compare", "--baseline", basePath, "--candidate", basePath, "--output", blockingFile
            ]);
            Assert.Equal(3, writeFailExit);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MeasureCliRejectsInvalidParametersBeforeRunning()
    {
        var outDir = Path.Combine(Path.GetTempPath(), $"smoke-perf-invalid-{Guid.NewGuid():N}");
        Assert.Equal(3, await Smoke.Perf.Program.Main(["measure", "--scenario", "sim-empty-control", "--frames", "0", "--output", outDir]));
        Assert.Equal(3, await Smoke.Perf.Program.Main(["measure", "--scenario", "sim-empty-control", "--runs", "0", "--output", outDir]));
        Assert.Equal(3, await Smoke.Perf.Program.Main(["measure", "--scenario", "nonexistent", "--output", outDir]));
        Assert.Equal(3, await Smoke.Perf.Program.Main(["measure", "--scenario", "sim-empty-control", "--require-gpu", "--output", outDir]));
        Assert.False(Directory.Exists(outDir));
    }
}
