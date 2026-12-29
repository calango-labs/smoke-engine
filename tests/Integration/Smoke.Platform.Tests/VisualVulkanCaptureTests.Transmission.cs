using Smoke.Graphics.Abstractions;
using Smoke.Inspection.Visual;
using Smoke.Inspection.Vulkan;
using Smoke.Platform.Tests.VisualTesting;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    [Fact]
    public async Task TransmissionChangesCapturedFrame()
    {
        EnsureVulkanOrSkipOrFail();
        var path = Directory.CreateTempSubdirectory();
        try
        {
            var show = false;
            var quad = ParticleSystem.CreateBillboardQuadMesh();
            var material = quad.Materials.Span[0] with { Transmission = 0.75f, Ior = 1.45f, Thickness = 0.3f };
            var mesh = new MeshData("TransmissivePanel", quad.Vertices.ToArray(), quad.Indices.ToArray(), quad.Primitives.ToArray(), [material]);
            var batch = MeshBatchHandle.Invalid;
            bool? applied = null;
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
                    if (applied == show)
                        return;
                    if (batch != MeshBatchHandle.Invalid)
                        Assert.True(renderer.RemoveMeshBatch(batch));
                    batch = renderer.AddMeshBatch(show ? mesh : quad,
                        [new(new(0, 4, -4), System.Numerics.Quaternion.Identity, new(2f))]);
                    applied = show;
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
