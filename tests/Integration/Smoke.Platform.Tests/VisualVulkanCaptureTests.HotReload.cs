using Smoke.Animation;
using Smoke.Assets;
using Smoke.Characters;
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
    /// <summary>A crate with levels of detail and two characters, in an old and a new version.</summary>
    private sealed class HotReloadGame(bool startsNew) : Game
    {
        private readonly MeshVisual[] _crates = [Crate(Primitives.Cube().Mesh, 200, 40), Crate(PrimitiveMeshBuilder.CreateSphere(32, 24), 40, 200)];
        private readonly CharacterAnimationSet[] _sets = [Character(1f), Character(1.4f)];
        private readonly List<AnimatedCharacter> _characters = [];
        private int _shown = startsNew ? 1 : 0;

        public GameScene World => Scene;

        protected override void Load()
        {
            Scene.Add(Primitives.Box(new(40f, 0.2f, 40f)), new(0f, -0.1f, 0f), new(0.5f, 0.5f, 0.5f));
            Scene.Add(_crates[_shown], new(-1.5f, 1f, 0f));
            for (var i = 0; i < 2; i++)
                _characters.Add(new(Scene, _sets[_shown], new(1f + i * 1.2f, 0f, 0f), new(1f, 0.8f, 0.6f)));
        }

        protected override void Update(float deltaTime) { }

        public void Swap()
        {
            var next = 1 - _shown;
            Assert.Equal(1, Scene.ReplaceVisual(_crates[_shown], _crates[next]));
            foreach (var character in _characters)
                character.ReplaceAnimationSet(_sets[next]);
            _shown = next;
        }

        private static MeshVisual Crate(MeshData mesh, byte red, byte green)
        {
            var pixels = new byte[64 * 64 * 4];
            for (var i = 0; i < pixels.Length; i += 4)
                (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (red, green, 30, 255);
            var textured = new MeshData(mesh.Name, mesh.Vertices.ToArray(), mesh.Indices.ToArray(), mesh.Primitives.ToArray(),
                [mesh.Materials.Span[0] with { BaseColorTextureIndex = 0 }]);
            return new MeshVisual(textured, new Vector3(1.5f), new RgbaTextureImage[] { new(64, 64, pixels) }, new MeshTexture[] { new(0, default) })
            {
                Lods = new MeshLod[] { new(new MeshData("far", mesh.Vertices.ToArray(), mesh.Indices.ToArray(), mesh.Primitives.ToArray(), textured.Materials.ToArray()), 0.05f) }
            };
        }

        private static CharacterAnimationSet Character(float width)
        {
            var model = SkinnedModelAssetTests.LoadColumn();
            var mesh = model.Mesh.Mesh;
            var wide = new MeshData(mesh.Name, [.. mesh.Vertices.ToArray().Select(v => new MeshVertex(v.X * width, v.Y, v.Z * width, v.R, v.G, v.B, v.NX, v.NY, v.NZ, v.U, v.V))],
                mesh.Indices.ToArray(), mesh.Primitives.ToArray(), mesh.Materials.ToArray());
            model = new(new SkinnedMeshData(wide, model.Mesh.Weights.ToArray(), model.Mesh.JointCount), model.Skeleton,
                model.Images.Span, model.Textures.Span, model.Clips, model.Sockets);
            return new(model, new LocomotionBlend(model.Skeleton, [new(model.GetClip("Walk"), 1.5f)], 1.5f, 0f));
        }
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task ReplacedModelsDrawLikeModelsLoadedAtTheStart()
    {
        EnsureVulkanOrSkipOrFail();
        var root = SkinnedOutputDirectory("hot-reload");
        var token = TestContext.Current.CancellationToken;
        // The last stage also replaces everything in 41 frames in a row, while earlier ones are still on the GPU.
        var live = await CaptureAsync("live", startsNew: false, [static _ => { }, static game => game.Swap(), static game => game.Swap()], swaps: 41);
        var reference = await CaptureAsync("reference", startsNew: true, [static _ => { }], swaps: 0);

        Assert.True(Differing(live[0], reference[0]) > 5_000, $"The versions look the same. evidence={root}");
        Assert.True(Differing(live[1], reference[0]) == 0, $"{Differing(live[1], reference[0])} pixels differ after one replacement. evidence={root}");
        Assert.True(Differing(live[2], reference[0]) == 0, $"{Differing(live[2], reference[0])} pixels differ after many. evidence={root}");
        DeleteTemporaryOutput(root);

        async Task<List<VisualImageBuffer>> CaptureAsync(string name, bool startsNew, Action<HotReloadGame>[] stages, int swaps)
        {
            var messages = new List<string>();
            var stage = -1;
            await using var session = await GameTestSession<HotReloadGame>.CreateAsync(() => new HotReloadGame(startsNew), cancellationToken: token);
            session.StepFrames(1, 1d / 60d);
            var result = await VisualVulkanCaptureSession.CaptureExistingSessionAsync(session, static g => g.World,
                [.. stages.Select((before, i) => new VisualCaptureStage<HotReloadGame>($"{name}-{i}", "front", Look(new(0.3f, 1.6f, 6f), new(0.3f, 1f, 0f), 50f),
                    Path.Combine(root, $"{name}-{i}.png"), BeforeStage: game =>
                    {
                        stage++;
                        before(game);
                    }))],
                width: 960, height: 540, warmupFrames: 60,
                drawAdditional: (game, _) =>
                {
                    if (stage == 2 && swaps > 0)
                    {
                        swaps--;
                        game.Swap();
                    }
                },
                vulkanValidation: true,
                validationMessageHandler: message => { lock (messages) messages.Add(message); },
                cancellationToken: token);
            Assert.DoesNotContain(messages, IsRendererMessage);
            Assert.Equal(0, swaps);
            return [.. result.Captures.Select(static capture =>
            {
                Assert.True(capture.Succeeded, $"{capture.ErrorCode}: {capture.ErrorMessage}");
                return capture.Image!;
            })];
        }

        // The stages end at other frames of the jitter sequence, which can round a channel differently.
        static int Differing(VisualImageBuffer a, VisualImageBuffer b)
        {
            var count = 0;
            ReadOnlySpan<byte> first = a.Pixels.Span, second = b.Pixels.Span;
            for (var i = 0; i < first.Length; i += 4)
                if (Math.Abs(first[i] - second[i]) > 2 || Math.Abs(first[i + 1] - second[i + 1]) > 2 || Math.Abs(first[i + 2] - second[i + 2]) > 2)
                    count++;
            return count;
        }
    }
}
