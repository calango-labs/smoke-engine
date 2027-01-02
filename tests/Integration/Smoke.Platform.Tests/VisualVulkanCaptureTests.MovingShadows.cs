using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Inspection.Visual;
using Smoke.Mathematics;
using Smoke.Platform.Tests.VisualTesting;
using Smoke.Testing;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    /// <summary>Boxes on a floor, 60 m from where the scene was loaded. They start there, or move there between frames.</summary>
    private sealed class MovingShadowsGame(bool moves) : Game
    {
        private static readonly Vector3 _destination = new(60f, 0f, 0f);
        private readonly List<Entity> _entities = [];
        public GameScene World => Scene;

        protected override void Load()
        {
            // Stays behind, so both scenes cover the same area in the end.
            Scene.Add(Primitives.Box(new(14f, 3f, 14f)), new(0f, -0.5f, 0f));
            _entities.Add(Scene.Add(Primitives.Box(new(12f, 0.2f, 12f)), new(0f, -1f, 0f), new(0.5f, 0.5f, 0.5f)));
            for (int i = 0; i < 6; i++)
                _entities.Add(Scene.Add(Primitives.Box(new(0.6f, 1f + i * 0.1f, 0.6f)), new(i - 2.5f, 0f, 0f), new(0.9f, i / 6f, 0.1f)));
            if (!moves)
                MoveAll();
        }

        protected override void Update(float deltaTime) { }

        public void Change()
        {
            if (moves)
                MoveAll();
        }

        private void MoveAll()
        {
            foreach (var entity in _entities)
            {
                var moved = entity;
                moved.Position += _destination;
            }
        }
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task EntitiesThatLeaveTheLoadedAreaKeepTheirShadows()
    {
        EnsureVulkanOrSkipOrFail();
        var root = Directory.CreateTempSubdirectory("smoke-visual-moving-shadows-").FullName;
        var loaded = await CaptureAsync(moves: false);
        var moved = await CaptureAsync(moves: true);

        var comparison = VisualImageComparer.Compare(moved, loaded, new VisualComparisonOptions { ChannelTolerance = 1, MaxDivergentFraction = 0.001 });
        TestContext.Current.TestOutputHelper?.WriteLine($"{comparison.Metrics}");
        Assert.True(comparison.Passed, $"{comparison.FailureMessage} evidence={root}");
        Directory.Delete(root, true);

        async Task<VisualImageBuffer> CaptureAsync(bool moves)
        {
            var camera = new Camera3D(new(63f, 4f, 8f), new(60f, 0f, 0f), Vector3.UnitY, MathF.PI / 3f, 0.1f, 100f);
            var result = await VisualCaptureHost.CaptureAsync(
                ct => GameTestSession<MovingShadowsGame>.CreateAsync(() => new MovingShadowsGame(moves), cancellationToken: ct),
                static g => g.World,
                [new("after", "front", camera, Path.Combine(root, $"{moves}.png"), static g => g.Change())],
                width: 480,
                height: 270,
                warmupFrames: 4,
                configureRenderer: static (renderer, preset) => VisualDeterministicRenderer.Configure(renderer, preset),
                vulkanValidation: Environment.GetEnvironmentVariable("SMOKE_VULKAN_VALIDATION") == "1",
                cancellationToken: TestContext.Current.CancellationToken);
            var capture = Assert.Single(result.Captures);
            Assert.True(capture.Succeeded, $"{capture.ErrorCode}: {capture.ErrorMessage}");
            return capture.Image!;
        }
    }
}
