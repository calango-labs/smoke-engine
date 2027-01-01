using Smoke.Diagnostics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task AnimatedCharactersDrawWithoutAllocating()
    {
        EnsureVulkanOrSkipOrFail();
        var root = Directory.CreateTempSubdirectory("smoke-perf-");
        try
        {
            var output = Path.Combine(root.FullName, "run");
            Assert.Equal(0, await Smoke.Perf.Program.Main([
                "measure", "--scenario", "render-characters", "--entities", "6", "--warmup", "20",
                "--frames", "60", "--runs", "1", "--width", "320", "--height", "180", "--output", output]));
            var report = PerformanceReportSerializer.ReadFromFile(Path.Combine(output, "measurement.json"));
            var run = Assert.Single(report.Runs);
            Assert.Equal(7, run.Invariants.ObjectCount);
            Assert.Equal(7, run.RenderCounters!.VisibleInstancesMean);
            Assert.Equal(0, run.Memory.ThreadAllocatedBytes);
            Assert.True(Assert.Single(run.Regions, static r => r.Name == "game.animate").Distribution.Mean > 0);
            Assert.True(Assert.Single(run.Regions, static r => r.Name == "render.skin_pack").Distribution.Mean > 0);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
