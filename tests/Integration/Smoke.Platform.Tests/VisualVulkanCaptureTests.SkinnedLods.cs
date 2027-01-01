using Smoke.Assets;
using Smoke.Characters;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Inspection.Visual;
using Smoke.Inspection.Vulkan;
using Smoke.Physics;
using Smoke.Platform.Tests.VisualTesting;
using Smoke.Testing;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    private const int NearCharacters = 3;
    private const int FarCharacters = 5;

    /// <summary>Characters in different poses and colors, near and far ones added in turns, so that grouping by level reorders them.</summary>
    private sealed class LodGame(Func<SkinnedMeshData, SkinnedMeshData> prepare) : Game
    {
        private readonly List<AnimatedCharacter> _characters = [];
        private float _time;

        public GameScene World => Scene;
        public SkinnedMeshData Mesh { get; private set; } = null!;

        protected override void Load()
        {
            Scene.Add(Primitives.Box(new(80f, 0.2f, 80f)), new(0f, -0.1f, 0f), new(0.55f, 0.55f, 0.52f));
            var column = SkinnedModelAssetTests.LoadColumn();
            Mesh = prepare(column.Mesh);
            var model = new SkinnedModelAsset(Mesh, column.Skeleton, column.Images.Span, column.Textures.Span, column.Clips, []);
            var set = new CharacterAnimationSet(model, AnimatedCharacterTests.CreateLocomotion(model));
            for (var i = 0; i < FarCharacters; i++)
            {
                _characters.Add(new(Scene, set, new((i - 2f) * 2.5f, 0f, -26f), new(1f, 0.2f * i, 0.3f)));
                if (i < NearCharacters)
                    _characters.Add(new(Scene, set, new((i - 1f) * 2f, 0f, 0f), new(0.3f, 1f, 0.4f * i)));
            }
        }

        protected override void Update(float deltaTime)
        {
            _time += deltaTime;
            for (var i = 0; i < _characters.Count; i++)
            {
                _characters[i].Advance(deltaTime, new(_characters[i].Entity.Position, new(0f, 0f, i * 0.35f), true, Vector3.UnitY), new(i - 4f, 0f, 3f));
                _characters[i].Commit();
            }
        }
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task OnlyDistantCharactersUseTheSimplerLevel()
    {
        EnsureVulkanOrSkipOrFail();
        var root = SkinnedOutputDirectory("lods");
        var (plain, plainTriangles, full) = await CaptureAsync("plain", static mesh => mesh);
        // The same triangles in every level must give the same picture, shadows included.
        var (same, sameTriangles, _) = await CaptureAsync("same", static mesh =>
            mesh.WithLods(new SkinnedMeshLod(0.25f, mesh.Mesh.Indices.Span, mesh.Mesh.Primitives.Span)));
        // A level with a single triangle shows which characters use it.
        var (_, oneTriangles, _) = await CaptureAsync("one", static mesh =>
            mesh.WithLods(new SkinnedMeshLod(0.25f, mesh.Mesh.Indices.Span[..3], [new(0, 3, 0)])));

        Assert.Equal(plainTriangles, sameTriangles);
        Assert.True(plain.Pixels.Span.SequenceEqual(same.Pixels.Span), $"The levels changed the picture. evidence={root}");
        Assert.Equal(plainTriangles - FarCharacters * (full - 1), oneTriangles);
        DeleteTemporaryOutput(root);

        async Task<(VisualImageBuffer Image, long Triangles, int MeshTriangles)> CaptureAsync(string name, Func<SkinnedMeshData, SkinnedMeshData> prepare)
        {
            var messages = new List<string>();
            long triangles = 0;
            await using var session = await GameTestSession<LodGame>.CreateAsync(() => new LodGame(prepare),
                cancellationToken: TestContext.Current.CancellationToken);
            session.StepFrames(20, 1d / 60d);
            var result = await VisualVulkanCaptureSession.CaptureExistingSessionAsync(session, static g => g.World,
                [new VisualCaptureStage<LodGame>(name, "front", Look(new(0f, 2.5f, 7f), new(0f, 0.8f, -4f), 50f), Path.Combine(root, name + ".png"))],
                width: 1280, height: 720, warmupFrames: 6,
                configureRenderer: static (renderer, preset) => VisualDeterministicRenderer.Configure(renderer, preset),
                drawAdditional: (_, renderer) =>
                    triangles = ((IViewportRendererDiagnostics)renderer).LastPresentedFrameStats.SubmittedTriangles,
                vulkanValidation: true,
                validationMessageHandler: message => { lock (messages) messages.Add(message); },
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.DoesNotContain(messages, IsRendererMessage);
            var capture = Assert.Single(result.Captures);
            Assert.True(capture.Succeeded, $"{capture.ErrorCode}: {capture.ErrorMessage}");
            return (capture.Image!, triangles, session.Game.Mesh.Mesh.Indices.Length / 3);
        }
    }
}
