using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Inspection.Visual;
using Smoke.Platform.Tests.VisualTesting;
using Smoke.Testing;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    /// <summary>A street seen against the sun, which grazes the wall on the left and lights the spheres from behind.</summary>
    private sealed class BackLitGame : Game
    {
        public GameScene World => Scene;

        protected override void Load()
        {
            Scene.Add(Primitives.Box(new(60f, 0.2f, 60f)), new(0f, -0.1f, 0f), new(0.5f, 0.5f, 0.5f));
            // Plaster below, a smoother paint above it. The foliage mask of the shader used to start between the two.
            Scene.Add(Surface(Primitives.Box(new(0.3f, 2f, 12f)), 0.95f), new(-2.5f, 1f, -2f));
            Scene.Add(Surface(Primitives.Box(new(0.3f, 2f, 12f)), 0.66f), new(-2.5f, 3f, -2f));
            Scene.Add(Surface(new MeshVisual(PrimitiveMeshBuilder.CreateSphere(48, 32)), 0.95f), new(-0.6f, 1.2f, 0f));
            Scene.Add(Surface(new MeshVisual(PrimitiveMeshBuilder.CreateSphere(48, 32)), 0.66f), new(0.8f, 1.2f, 0f));
            Scene.Add(Surface(new MeshVisual(PrimitiveMeshBuilder.CreateSphere(48, 32)), 0.95f, foliage: true), new(2.2f, 1.2f, 0f));
        }

        protected override void Update(float deltaTime) { }

        private static MeshVisual Surface(MeshVisual visual, float roughness, bool foliage = false) => new(new MeshData(visual.Mesh.Name,
            visual.Mesh.Vertices.ToArray(), visual.Mesh.Indices.ToArray(), visual.Mesh.Primitives.ToArray(),
            [new MeshMaterial("Surface", 0.6f, 0.5f, 0.4f, 1f, 0f, roughness) { FoliageCard = foliage }]), visual.Scale);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "VisualVulkan")]
    public async Task OnlyFoliageGlowsAgainstTheSun(bool shadows)
    {
        EnsureVulkanOrSkipOrFail();
        var root = SkinnedOutputDirectory($"back-light-shadows-{shadows}");
        await using var session = await GameTestSession<BackLitGame>.CreateAsync(() => new BackLitGame(),
            cancellationToken: TestContext.Current.CancellationToken);
        session.StepFrames(1, 1d / 60d, cancellationToken: TestContext.Current.CancellationToken);
        var result = await VisualVulkanCaptureSession.CaptureExistingSessionAsync(session, static game => game.World,
            [new VisualCaptureStage<BackLitGame>("street", "front", Look(new(0f, 1.7f, 6f), new(0f, 1.5f, 0f), 60f), Path.Combine(root, "street.png"))],
            width: 960, height: 540, warmupFrames: 4,
            configureRenderer: (renderer, preset) =>
            {
                var info = VisualDeterministicRenderer.Configure(renderer, preset);
                renderer.ShadowsEnabled = shadows;
                renderer.Light = new DirectionalLight(new(0.12f, 0.25f, -1f), Vector3.One);
                return info;
            },
            cancellationToken: TestContext.Current.CancellationToken);
        var capture = Assert.Single(result.Captures);
        Assert.True(capture.Succeeded, $"{capture.ErrorCode}: {capture.ErrorMessage}");
        var image = capture.Image!;

        float plaster = Brightness(new(-2.35f, 1.7f, 0f)), paint = Brightness(new(-2.35f, 2.3f, 0f));
        Assert.True(plaster < paint * 1.1f, $"The plaster glows: {plaster} against {paint}. evidence={root}");
        if (!shadows)
        {
            float cloth = Brightness(new(-0.6f, 1.2f, 0.5f)), smooth = Brightness(new(0.8f, 1.2f, 0.5f)), leaves = Brightness(new(2.2f, 1.2f, 0.5f));
            Assert.True(cloth < smooth * 1.1f, $"The cloth glows: {cloth} against {smooth}. evidence={root}");
            Assert.True(leaves > cloth * 1.2f, $"The leaves do not glow: {leaves} against {cloth}. evidence={root}");
        }
        DeleteTemporaryOutput(root);

        float Brightness(Vector3 point)
        {
            var clip = Vector4.Transform(point, Matrix4x4.CreateLookAt(new(0f, 1.7f, 6f), new(0f, 1.5f, 0f), Vector3.UnitY) *
                Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, (float)image.Width / image.Height, 0.1f, 100f));
            int left = (int)((clip.X / clip.W * 0.5f + 0.5f) * image.Width), top = (int)((0.5f - clip.Y / clip.W * 0.5f) * image.Height);
            var sum = 0;
            for (var y = top - 3; y <= top + 3; y++)
            {
                for (var x = left - 3; x <= left + 3; x++)
                    sum += image.Pixels.Span[(y * image.Width + x) * 4];
            }
            return sum / 49f;
        }
    }
}
