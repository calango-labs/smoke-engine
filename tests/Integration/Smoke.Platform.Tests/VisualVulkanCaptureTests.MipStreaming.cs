using Smoke.Graphics.Abstractions;
using Smoke.Inspection.Visual;
using Smoke.Inspection.Vulkan;
using Smoke.Platform.Tests.VisualTesting;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    [Fact]
    public async Task MipStreamingChangesCapturedFrame()
    {
        EnsureVulkanOrSkipOrFail();
        var path = Directory.CreateTempSubdirectory();
        try
        {
            var show = false;
            var quad = ParticleSystem.CreateBillboardQuadMesh();
            var material = quad.Materials.Span[0] with { BaseColorTextureIndex = 0 };
            var mesh = new MeshData("review", quad.Vertices.ToArray(), quad.Indices.ToArray(), quad.Primitives.ToArray(), [material]);
            var batch = MeshBatchHandle.Invalid;
            long promotions = 0;
            var pixels = new byte[RgbaTextureImage.GetMipChainByteSize(256, 256, 9, TexturePixelFormat.Rgba8)];
            Array.Fill(pixels, (byte)255);
            var image = new RgbaTextureImage(256, 256, pixels) { MipCount = 9 };
            var camera = VisualBeaconFlightScene.GameplayCamera;
            VisualCaptureStage<VisualBeaconFlightScene>[] stages =
            [
                new("before", "game", camera, Path.Combine(path.FullName, "a.png")),
                new("during", "game", camera, Path.Combine(path.FullName, "b.png"), _ => show = true),
                new("after", "game", camera, Path.Combine(path.FullName, "c.png"), _ => show = false)
            ];
            var result = await VisualVulkanCaptureSession.CaptureAsync(
                VisualBeaconFlightScene.ApproachAsync, static g => g.World, stages,
                warmupFrames: 10, drawAdditional: (_, renderer) => {
                    var vk = (Smoke.Graphics.Vulkan.VulkanViewportRenderer)renderer;
                    promotions = vk.TextureMipStreamingStats.PromotionCount;
                    if (show && batch == MeshBatchHandle.Invalid)
                    {
                        vk.HostImageCopyEnabled = false;
                        vk.MipStreaming = TextureMipStreamingSettings.Default with { HysteresisFrames = 0 };
                        batch = renderer.AddMeshBatch(mesh, [new(new(0, 4, -4), System.Numerics.Quaternion.Identity, new(2f))], new[] { image }, new[] { new MeshTexture(0, default) });
                    }
                    if (!show && batch != MeshBatchHandle.Invalid)
                    {
                        renderer.RemoveMeshBatch(batch);
                        batch = MeshBatchHandle.Invalid;
                    }
                },
                vulkanValidation: Environment.GetEnvironmentVariable("SMOKE_VULKAN_VALIDATION") == "1", cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(promotions > 0);
            var before = result.Captures[0].Image!.Pixels;
            var during = result.Captures[1].Image!.Pixels;
            var after = result.Captures[2].Image!.Pixels;
            Assert.False(before.Span.SequenceEqual(during.Span));
            Assert.True(before.Span.SequenceEqual(after.Span));
        }
        finally { path.Delete(true); }
    }
}
