using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Inspection.Visual;
using Smoke.Inspection.Vulkan;
using Smoke.Physics;
using Smoke.Platform.Tests.VisualTesting;
using Smoke.Simulation;
using Smoke.Testing;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    /// <summary>A cape over a body and a flag in the wind, both moved by the game.</summary>
    private sealed class ClothGame : Game
    {
        private static readonly ClothCapsule Body = new(new(-1.2f, 0.7f, 0f), new(-1.2f, 1.5f, 0f), 0.28f);

        public GameScene World => Scene;
        public ClothEntity Cape { get; private set; } = null!;
        public ClothEntity Flag { get; private set; } = null!;

        protected override void Load()
        {
            Scene.Add(Primitives.Box(new(20f, 0.2f, 20f)), new(0f, -0.1f, 0f), new(0.55f, 0.55f, 0.52f));
            Scene.Add(Primitives.Box(new(0.3f, 1.5f, 0.3f)), new(-1.2f, 0.75f, 0f), new(0.3f, 0.3f, 0.35f));
            Scene.Add(Primitives.Box(new(0.05f, 3f, 0.05f)), new(0.4f, 1.5f, 0f), new(0.4f, 0.35f, 0.3f));
            var cape = new ClothSimulation(12, 16, new(-1.6f, 1.75f, 0.35f), new(0.8f, 0f, 0f), new(0f, -1.3f, 0f));
            for (var column = 0; column < cape.Columns; column++)
                cape.Pin(column, 0, cape.Positions[column]);
            Cape = new ClothEntity(Scene, cape, new MeshMaterial("Cape", 0.6f, 0.05f, 0.06f, 1f, 0f, 0.85f));
            var flag = new ClothSimulation(16, 10, new(0.43f, 2.95f, 0f), new(1.5f, 0f, 0f), new(0f, -0.9f, 0f));
            for (var row = 0; row < flag.Rows; row++)
                flag.Pin(0, row, flag.Positions[row * flag.Columns]);
            Flag = new ClothEntity(Scene, flag, new MeshMaterial("Flag", 0.1f, 0.3f, 0.65f, 1f, 0f, 0.8f));
        }

        protected override void Update(float deltaTime)
        {
            Cape.Simulation.Step(deltaTime, new(0f, 0f, -3f), [Body]);
            Cape.Commit();
            Flag.Simulation.Step(deltaTime, new(9f, 0f, 2.5f));
            Flag.Commit();
        }
    }

    [Fact]
    public async Task ClothVerticesFollowTheSimulation()
    {
        await using var session = await GameTestSession<ClothGame>.CreateAsync(static () => new ClothGame(),
            cancellationToken: TestContext.Current.CancellationToken);
        session.StepFrames(90, 1d / 60d, cancellationToken: TestContext.Current.CancellationToken);
        var game = session.Game;
        foreach (var cloth in (ClothEntity[])[game.Cape, game.Flag])
        {
            var simulation = cloth.Simulation;
            var palette = game.World.EditPalette(cloth.Entity);
            var reach = new Vector2(simulation.Width, simulation.Length).Length() * 0.6f;
            for (var i = 0; i < palette.Length; i++)
            {
                var rest = new Vector3(simulation.Width * (i % simulation.Columns) / (simulation.Columns - 1f),
                    -simulation.Length * (i / simulation.Columns) / (simulation.Rows - 1f), 0f);
                var drawn = Vector3.Transform(rest, palette[i]);
                Assert.InRange(Vector3.Distance(simulation.Positions[i], drawn + cloth.Entity.Position), 0f, 1e-4f);
                Assert.True(Vector3.Max(Vector3.Abs(drawn), new(reach)) == new Vector3(reach), $"Particle {i} leaves the culling bounds.");
                Assert.Equal(1f, palette[i].GetDeterminant(), 1e-3f);
            }
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 20; i++)
            game.Cape.Commit();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task ClothIsDrawnWhereItWasSimulated()
    {
        EnsureVulkanOrSkipOrFail();
        var root = SkinnedOutputDirectory("cloth");
        var messages = new List<string>();
        var visible = true;
        await using var session = await GameTestSession<ClothGame>.CreateAsync(static () => new ClothGame(),
            cancellationToken: TestContext.Current.CancellationToken);
        session.StepFrames(180, 1d / 60d, cancellationToken: TestContext.Current.CancellationToken);
        var drawn = await CaptureAsync("cloth");
        visible = false;
        var empty = await CaptureAsync("empty");
        var changed = VisualImageComparer.Compare(drawn, empty, new VisualComparisonOptions { ChannelTolerance = 8 }).Metrics!.Value;
        Assert.True(changed.DivergentPixels > 40_000, $"The cloth and its shadows cover only {changed.DivergentPixels} pixels. evidence={root}");
        DeleteTemporaryOutput(root);

        async Task<VisualImageBuffer> CaptureAsync(string name)
        {
            foreach (var entity in (Entity[])[session.Game.Cape.Entity, session.Game.Flag.Entity])
            {
                var cloth = entity;
                cloth.Visible = visible;
            }
            var result = await VisualVulkanCaptureSession.CaptureExistingSessionAsync(session, static g => g.World,
                [new VisualCaptureStage<ClothGame>(name, "front", Look(new(0.2f, 2f, 5f), new(0.2f, 1.5f, 0f), 50f), Path.Combine(root, name + ".png"))],
                width: 1280, height: 720, warmupFrames: 6,
                configureRenderer: static (renderer, preset) => VisualDeterministicRenderer.Configure(renderer, preset),
                vulkanValidation: true,
                validationMessageHandler: message => { lock (messages) messages.Add(message); },
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.DoesNotContain(messages, IsRendererMessage);
            var capture = Assert.Single(result.Captures);
            Assert.True(capture.Succeeded, $"{capture.ErrorCode}: {capture.ErrorMessage}");
            return capture.Image!;
        }
    }
}
