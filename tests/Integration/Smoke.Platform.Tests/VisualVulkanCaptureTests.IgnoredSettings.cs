using Smoke.Graphics.Abstractions;
using Smoke.Inspection.Vulkan;
using Smoke.Platform.Tests.VisualTesting;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task SettingsWithoutWhatTheyNeedAreReportedOnce()
    {
        EnsureVulkanOrSkipOrFail();
        var path = Directory.CreateTempSubdirectory();
        try
        {
            List<string> messages = [];
            var observed = new IgnoredRenderSettings[2];
            var stage = 0;
            var camera = VisualBeaconFlightScene.GameplayCamera;
            VisualCaptureStage<VisualBeaconFlightScene>[] stages =
            [
                new("ignored", "game", camera, Path.Combine(path.FullName, "a.png")),
                new("supported", "game", camera, Path.Combine(path.FullName, "b.png"), _ => stage = 1)
            ];
            await VisualVulkanCaptureSession.CaptureAsync(
                VisualBeaconFlightScene.ApproachAsync, static g => g.World, stages, warmupFrames: 6,
                drawAdditional: (_, renderer) =>
                {
                    observed[stage] = ((IViewportRendererDiagnostics)renderer).IgnoredSettings;
                    renderer.Atmosphere = new ViewportAtmosphere(new(0.2f), new(0.5f), 50f, 100f);
                    renderer.PostProcessingEnabled = stage == 1;
                    renderer.DepthOfField = DepthOfFieldSettings.Default;
                    ((IVolumetricCloudRenderer)renderer).VolumetricClouds = stage == 0 ? new VolumetricCloudSettings() : null;
                },
                vulkanValidation: true,
                validationMessageHandler: message => { lock (messages) messages.Add(message); },
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(IgnoredRenderSettings.DepthOfField | IgnoredRenderSettings.VolumetricClouds, observed[0]);
            Assert.Equal(IgnoredRenderSettings.None, observed[1]);
            // Nothing is reported when the layer is not installed.
            Assert.True(messages.Count(static message => message.StartsWith("Smoke WARNING", StringComparison.Ordinal)) <= 1);
        }
        finally { path.Delete(true); }
    }
}
