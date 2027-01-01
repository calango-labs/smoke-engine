using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Inspection.Vulkan;
using Smoke.Platform.Tests.VisualTesting;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task TogglingGpuFeaturesEveryFrameKeepsTheirResourcesValid()
    {
        EnsureVulkanOrSkipOrFail();
        var path = Directory.CreateTempSubdirectory();
        try
        {
            List<string> messages = [];
            var frame = 0;
            var toggling = false;
            var camera = VisualBeaconFlightScene.GameplayCamera;
            var cover = new byte[32 * 32];
            Array.Fill(cover, byte.MaxValue);
            var grass = new GrassFieldDescription(new GrassFieldStyle(), new ushort[32 * 32], 32, 32, Vector2.One, 0f, 1f, cover, 32, 1f);
            LocalLight[] spot =
                [LocalLight.Spot(new(0f, 8f, -6f), -Vector3.UnitY, new(1f, 0.5f, 0.2f), 60f, 30f, 0.4f, 0.8f, castsShadow: true)];
            VisualCaptureStage<VisualBeaconFlightScene>[] stages =
            [
                new("before", "game", camera, Path.Combine(path.FullName, "a.png")),
                new("toggling", "game", camera, Path.Combine(path.FullName, "b.png"), _ => toggling = true),
                new("after", "game", camera, Path.Combine(path.FullName, "c.png"), _ => toggling = false)
            ];
            var result = await VisualVulkanCaptureSession.CaptureAsync(
                VisualBeaconFlightScene.ApproachAsync, static g => g.World, stages, warmupFrames: 24,
                drawAdditional: (_, renderer) =>
                {
                    var on = toggling && frame++ % 2 == 0;
                    renderer.SetGrassField(on ? grass : null);
                    renderer.SetGpuParticleSystem(on ? GpuParticleSystemDescription.AmbientEmbers : null);
                    renderer.StepGpuParticles(1f / 60f);
                    renderer.SetLocalLights(toggling ? spot : []);
                    renderer.ShadowMapSize = on ? 1024 : 2048;
                },
                vulkanValidation: true,
                validationMessageHandler: message => { lock (messages) messages.Add(message); },
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.DoesNotContain(messages, static message => message.Contains("VUID", StringComparison.Ordinal));
            Assert.All(result.Captures, static capture => Assert.True(capture.Succeeded, capture.ErrorMessage));
            Assert.False(result.Captures[0].Image!.Pixels.Span.SequenceEqual(result.Captures[1].Image!.Pixels.Span));
            Assert.True(result.Captures[0].Image!.Pixels.Span.SequenceEqual(result.Captures[2].Image!.Pixels.Span));
        }
        finally { path.Delete(true); }
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task FirstUseOfPostProcessingTargetsKeepsFramesInFlightValid()
    {
        EnsureVulkanOrSkipOrFail();
        var path = Directory.CreateTempSubdirectory();
        try
        {
            List<string> messages = [];
            var frame = -1;
            var enabled = false;
            var allocatedBefore = true;
            var allocatedAfter = false;
            var camera = VisualBeaconFlightScene.GameplayCamera;
            VisualCaptureStage<VisualBeaconFlightScene>[] stages =
            [
                new("before", "game", camera, Path.Combine(path.FullName, "a.png")),
                new("enabled", "game", camera, Path.Combine(path.FullName, "b.png"), _ => enabled = true),
                new("after", "game", camera, Path.Combine(path.FullName, "c.png"), _ => enabled = false)
            ];
            var result = await VisualVulkanCaptureSession.CaptureAsync(
                VisualBeaconFlightScene.ApproachAsync, static g => g.World, stages, warmupFrames: 24,
                drawAdditional: (_, renderer) =>
                {
                    var vulkan = (VulkanViewportRenderer)renderer;
                    if (enabled && frame++ < 0)
                        allocatedBefore = vulkan.HasDepthOfFieldAllocation || vulkan.HasFsrUpscaleAllocation;
                    // Each effect replaces its targets in a different frame, while the previous frames are still in flight.
                    bool From(int first) => enabled && frame >= first;
                    renderer.MsaaSampleCount = 1;
                    renderer.RenderScale = 0.75f;
                    renderer.UpscalerMode = ViewportUpscalerMode.Fsr1;
                    vulkan.ContactShadowMeters = 0f;
                    renderer.AmbientOcclusionEnabled = From(0);
                    renderer.BackdropBlur = 0f;
                    renderer.BloomEnabled = From(3);
                    renderer.TemporalAntiAliasingEnabled = From(6);
                    renderer.MotionBlur = From(9) ? MotionBlurSettings.Default : MotionBlurSettings.Disabled;
                    renderer.DepthOfField = From(12) ? new DepthOfFieldSettings(true, FocusDistance: 2f) : DepthOfFieldSettings.Disabled;
                    renderer.UpscalerSharpness = From(15) ? 0.5f : 0f;
                    allocatedAfter = vulkan.HasDepthOfFieldAllocation && vulkan.HasFsrUpscaleAllocation;
                },
                vulkanValidation: true,
                validationMessageHandler: message => { lock (messages) messages.Add(message); },
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.DoesNotContain(messages, static message => message.Contains("VUID", StringComparison.Ordinal));
            Assert.All(result.Captures, static capture => Assert.True(capture.Succeeded, capture.ErrorMessage));
            Assert.False(allocatedBefore);
            Assert.True(allocatedAfter);
            Assert.False(result.Captures[0].Image!.Pixels.Span.SequenceEqual(result.Captures[1].Image!.Pixels.Span));
            Assert.True(result.Captures[0].Image!.Pixels.Span.SequenceEqual(result.Captures[2].Image!.Pixels.Span));
        }
        finally { path.Delete(true); }
    }
}
