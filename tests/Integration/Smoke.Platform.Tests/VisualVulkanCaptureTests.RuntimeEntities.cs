using Smoke.Characters;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Inspection.Visual;
using Smoke.Platform.Tests.VisualTesting;
using Smoke.Mathematics;
using Smoke.Testing;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    /// <summary>Reaches the same scene by loading it, or by adding and removing entities between frames.</summary>
    private sealed class RuntimeEntitiesGame(bool duringPlay, bool characters, bool spread) : Game
    {
        private CharacterAnimationSet _set = null!;
        public GameScene World => Scene;

        protected override void Load()
        {
            if (characters)
            {
                var model = SkinnedModelAssetTests.LoadColumn();
                _set = new CharacterAnimationSet(model, AnimatedCharacterTests.CreateLocomotion(model));
            }
            // The scene starts small, so the additions must also extend the area that receives shadows.
            if (duringPlay)
                _extra = characters
                    ? new AnimatedCharacter(Scene, _set, new(0f, -0.9f, 0f), new(1f, 0f, 1f)).Entity
                    : Scene.Add(Primitives.Box(new(1f)), default, new(1f, 0f, 1f));
            else
                AddAll();
        }

        private Entity _extra;

        protected override void Update(float deltaTime) { }

        public void Change()
        {
            if (!duringPlay)
                return;
            Scene.UploadBudget = spread ? TimeSpan.Zero : TimeSpan.MaxValue;
            Scene.Remove(_extra);
            AddAll();
        }

        private void AddAll()
        {
            Scene.Add(Primitives.Box(new(12f, 0.2f, 12f)), new(0f, -1f, 0f), new(0.5f, 0.5f, 0.5f));
            for (int i = 0; i < 12; i++)
            {
                if (characters)
                {
                    var body = new AnimatedCharacter(Scene, _set, new(i % 6 - 2.5f, -0.9f, i / 6 * -2f), new(0.9f, i / 12f, 0.1f));
                    body.Attach(Scene.Add(Primitives.Box(new(0.2f, 0.2f, 0.7f))), _set.Model.GetSocket("Hand_R"), Transform3.Identity);
                    continue;
                }
                var box = Scene.Add(Textured(Primitives.Box(new(0.6f, 1f + i * 0.1f, 0.6f)), i), new(i % 6 - 2.5f, 0f, i / 6 * -2f), new(0.9f, i / 12f, 0.1f));
                Scene.Attach(box, Primitives.Sphere(0.25f), new(0f, 1.2f, 0f), new(0.1f, 0.4f, 0.9f));
                box.Orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, i * 0.3f);
            }
        }
    }

    // An uncompressed image without mips always goes through staging memory, also where the GPU shares memory with the CPU.
    private static MeshVisual Textured(MeshVisual visual, int seed)
    {
        var pixels = new byte[256 * 256 * 4];
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)(i % 4 == 3 ? 255 : 128 + (i / 4 / 32 + i / 4 / 256 / 32 + seed) % 2 * 100);
        var source = visual.Mesh;
        var mesh = new MeshData(source.Name, source.Vertices.ToArray(), source.Indices.ToArray(), source.Primitives.ToArray(),
            [new("Checker", 1f, 1f, 1f, 1f, 0f, 0.9f) { BaseColorTextureIndex = 0 }]);
        return new(mesh, null, new RgbaTextureImage[] { new(256, 256, pixels) }, new MeshTexture[] { new(0, default) });
    }

    [Theory]
    [Trait("Category", "VisualVulkan")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task EntitiesAddedDuringPlayMatchLoadedOnes(bool characters, bool spread)
    {
        EnsureVulkanOrSkipOrFail();
        var root = Directory.CreateTempSubdirectory("smoke-visual-runtime-entities-").FullName;
        var loaded = await CaptureAsync(duringPlay: false);
        var added = await CaptureAsync(duringPlay: true);

        Assert.False(loaded[0].Pixels.Span.SequenceEqual(added[0].Pixels.Span), "The scenes must differ before the change.");
        var comparison = VisualImageComparer.Compare(added[1], loaded[1], new VisualComparisonOptions { ChannelTolerance = 0, MaxDivergentFraction = 0 });
        TestContext.Current.TestOutputHelper?.WriteLine($"{comparison.Metrics}");
        Assert.True(comparison.Passed, $"{comparison.FailureMessage} evidence={root}");
        Directory.Delete(root, true);

        async Task<List<VisualImageBuffer>> CaptureAsync(bool duringPlay)
        {
            var camera = new Camera3D(new(3f, 4f, 8f), Vector3.Zero, Vector3.UnitY, MathF.PI / 3f, 0.1f, 100f);
            var result = await VisualCaptureHost.CaptureAsync(
                ct => GameTestSession<RuntimeEntitiesGame>.CreateAsync(() => new RuntimeEntitiesGame(duringPlay, characters, spread), cancellationToken: ct),
                static g => g.World,
                [
                    new("before", "front", camera, Path.Combine(root, $"{duringPlay}-before.png")),
                    new("after", "front", camera, Path.Combine(root, $"{duringPlay}-after.png"), static g => g.Change())
                ],
                width: 480,
                height: 270,
                warmupFrames: spread ? 20 : 4,
                configureRenderer: static (renderer, preset) => VisualDeterministicRenderer.Configure(renderer, preset),
                vulkanValidation: Environment.GetEnvironmentVariable("SMOKE_VULKAN_VALIDATION") == "1",
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.All(result.Captures, c => Assert.True(c.Succeeded, $"{c.ErrorCode}: {c.ErrorMessage}"));
            return [.. result.Captures.Select(static c => c.Image!)];
        }
    }
}
