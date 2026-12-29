using Smoke.Graphics.Abstractions;
using Smoke.Inspection.Visual;
using Smoke.Inspection.Vulkan;
using Smoke.Platform.Tests.VisualTesting;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    [Fact]
    public async Task DepthOfFieldChangesCapturedFrame()
    {
        EnsureVulkanOrSkipOrFail();
        var path = Directory.CreateTempSubdirectory();
        try
        {
            var show = false;
            var camera = VisualBeaconFlightScene.GameplayCamera;
            VisualCaptureStage<VisualBeaconFlightScene>[] stages =
            [
                new("before", "game", camera, Path.Combine(path.FullName, "a.png")),
                new("during", "game", camera, Path.Combine(path.FullName, "b.png"), _ => show = true),
                new("after", "game", camera, Path.Combine(path.FullName, "c.png"), _ => show = false)
            ];
            var result = await VisualVulkanCaptureSession.CaptureAsync(
                VisualBeaconFlightScene.ApproachAsync, static g => g.World, stages,
                drawAdditional: (_, renderer) => {
                    renderer.PostProcessingEnabled = true;
                    renderer.Atmosphere ??= new ViewportAtmosphere(new(0.2f), new(0.5f), 50f, 100f);
                    renderer.DepthOfField = show ? new DepthOfFieldSettings(true, 1f, 0.1f, 12f) : default;
                },
                vulkanValidation: Environment.GetEnvironmentVariable("SMOKE_VULKAN_VALIDATION") == "1", cancellationToken: TestContext.Current.CancellationToken);
            var before = result.Captures[0].Image!.Pixels;
            var during = result.Captures[1].Image!.Pixels;
            var after = result.Captures[2].Image!.Pixels;
            Assert.False(before.Span.SequenceEqual(during.Span));
            Assert.True(before.Span.SequenceEqual(after.Span));
        }
        finally { path.Delete(true); }
    }
}
