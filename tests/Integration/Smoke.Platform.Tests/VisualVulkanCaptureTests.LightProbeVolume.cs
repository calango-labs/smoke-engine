using Smoke.Graphics.Abstractions;
using Smoke.Inspection.Visual;
using Smoke.Inspection.Vulkan;
using Smoke.Platform.Tests.VisualTesting;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    [Fact]
    public async Task LightProbeVolumeChangesCapturedFrame()
    {
        EnsureVulkanOrSkipOrFail();
        var path = Directory.CreateTempSubdirectory();
        try
        {
            var show = false;
            var volume = new LightProbeVolume(new(-100f), new(100f), 1, 1, 1,
                [SphericalHarmonicsL2.FromConstant(new(8f, 0f, 0f))]);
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
                    renderer.SetLightProbeVolume(show ? volume : null);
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
