using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Hosting;
using Smoke.Inspection.Visual;
using Smoke.Platform.Tests.VisualTesting;
using Smoke.Testing;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    /// <summary>A green sphere in front of a red wall, so that a hole in the sphere shows red.</summary>
    private sealed class StaticLodGame(Func<MeshVisual, MeshVisual> prepare) : Game
    {
        public const int MiddleTriangles = 24 * 12 * 2;
        public const int FarTriangles = 12 * 8 * 2;
        public static readonly MeshData Full = PrimitiveMeshBuilder.CreateSphere(64, 48);

        // With a radius of sqrt(3) the levels begin 12 and 37.5 metres away.
        public const float MiddleDistance = 12f;
        public const float FarDistance = 37.5f;

        public GameScene World => Scene;

        protected override void Load()
        {
            Scene.Add(Primitives.Box(new(400f, 400f, 1f)), new(0f, 0f, -12f), new(1f, 0f, 0f));
            Scene.Add(Primitives.Box(new(400f, 0.2f, 400f)), new(0f, -1.1f, 0f), new(0.6f, 0.6f, 0.6f));
            Scene.Add(prepare(new MeshVisual(Full, new Vector3(2f))), default, new(0.1f, 1f, 0.1f));
        }

        protected override void Update(float deltaTime) { }

        public static MeshVisual WithLevels(MeshVisual visual) => visual with
        {
            Lods = new MeshLod[]
            {
                new(PrimitiveMeshBuilder.CreateSphere(24, 12), 0.25f),
                new(PrimitiveMeshBuilder.CreateSphere(12, 8), 0.08f)
            }
        };
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(12f)]
    [Trait("Category", "VisualVulkan")]
    public async Task StaticLevelsSwitchWithoutHoles(float fadeMeters)
    {
        EnsureVulkanOrSkipOrFail();
        var root = SkinnedOutputDirectory($"static-lods-{fadeMeters}");
        const float middle = StaticLodGame.MiddleDistance, far = StaticLodGame.FarDistance;
        float[] distances = [5f, middle * 0.8f, middle * 0.85f, middle * 0.9f, middle * 0.94f, middle * 0.97f, middle * 0.995f, middle * 1.01f,
            middle * 1.05f, middle * 1.1f, far * 0.7f, far * 0.94f, far * 1.02f, 60f];

        var plain = await CaptureStaticLodsAsync(root, "plain", static visual => visual, distances, fadeMeters);
        var levels = await CaptureStaticLodsAsync(root, "levels", StaticLodGame.WithLevels, distances, fadeMeters);

        var full = StaticLodGame.Full.Indices.Length / 3;
        for (var i = 0; i < distances.Length; i++)
        {
            // The corners of the polygons differ, so only the inside of the sphere must be solid.
            Assert.True(CountWallPixels(plain[i].Image, distances[i]) == 0, $"The test looks past the sphere at {distances[i]} m.");
            var holes = CountWallPixels(levels[i].Image, distances[i]);
            Assert.True(holes == 0, $"{holes} wall pixels show through the sphere at {distances[i]} m. evidence={root}");
            // The sun lights the upper left. The far level is too coarse to compare its shading.
            if (distances[i] < far * 0.7f)
            {
                var darkest = DarkestChange(plain[i].Image, levels[i].Image, distances[i]);
                Assert.True(darkest < 24, $"A level darkens a lit pixel by {darkest} at {distances[i]} m. evidence={root}");
            }
        }
        Assert.Equal(plain[0].Triangles, levels[0].Triangles);
        Assert.Equal(full - StaticLodGame.MiddleTriangles, plain[10].Triangles - levels[10].Triangles);
        Assert.Equal(full - StaticLodGame.FarTriangles, plain[^1].Triangles - levels[^1].Triangles);
        DeleteTemporaryOutput(root);

        static int DarkestChange(VisualImageBuffer expected, VisualImageBuffer actual, float distance)
        {
            var radius = (int)(0.9f * expected.Height / (2f * MathF.Tan(MathF.PI / 6f) * distance));
            var darkest = 0;
            for (var y = -radius; y <= 0; y++)
            {
                for (var x = -radius; x <= 0; x++)
                {
                    if (x * x + y * y > radius * radius)
                        continue;
                    var offset = ((expected.Height / 2 + y) * expected.Width + expected.Width / 2 + x) * 4; // Green is saturated.
                    darkest = Math.Max(darkest, expected.Pixels.Span[offset] - actual.Pixels.Span[offset]);
                }
            }
            return darkest;
        }

        static int CountWallPixels(VisualImageBuffer image, float distance)
        {
            var radius = (int)(0.8f * image.Height / (2f * MathF.Tan(MathF.PI / 6f) * distance));
            var count = 0;
            for (var y = -radius; y <= radius; y++)
            {
                for (var x = -radius; x <= radius; x++)
                {
                    if (x * x + y * y > radius * radius)
                        continue;
                    var pixel = image.Pixels.Span.Slice(((image.Height / 2 + y) * image.Width + image.Width / 2 + x) * 4, 4);
                    if (pixel[0] > pixel[1])
                        count++;
                }
            }
            return count;
        }
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(12f)]
    [Trait("Category", "VisualVulkan")]
    public async Task ScopeBringsTheDetailBack(float fadeMeters)
    {
        EnsureVulkanOrSkipOrFail();
        var root = SkinnedOutputDirectory($"static-lods-scope-{fadeMeters}");
        float[] distances = [60f];
        var wide = await CaptureStaticLodsAsync(root, "wide", StaticLodGame.WithLevels, distances, fadeMeters);
        var plain = await CaptureStaticLodsAsync(root, "plain", static visual => visual, distances, fadeMeters, fieldOfView: 8f);
        var scope = await CaptureStaticLodsAsync(root, "scope", StaticLodGame.WithLevels, distances, fadeMeters, fieldOfView: 8f);

        Assert.Equal(StaticLodGame.Full.Indices.Length / 3 - StaticLodGame.FarTriangles, scope[0].Triangles - wide[0].Triangles);
        Assert.Equal(plain[0].Triangles, scope[0].Triangles);
        Assert.Equal(plain[0].ShadowCasters, scope[0].ShadowCasters);
        DeleteTemporaryOutput(root);
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task DrawDistanceHidesTheMeshAndItsShadow()
    {
        EnsureVulkanOrSkipOrFail();
        var root = SkinnedOutputDirectory("static-draw-distance");
        float[] distances = [19f, 21f];
        var plain = await CaptureStaticLodsAsync(root, "plain", static visual => visual, distances, 0f);
        var limited = await CaptureStaticLodsAsync(root, "limited", static visual => visual with { MaxDrawDistance = 20f }, distances, 0f);

        Assert.True(plain[0].Image.Pixels.Span.SequenceEqual(limited[0].Image.Pixels.Span), $"The limit changed a near mesh. evidence={root}");
        Assert.Equal(StaticLodGame.Full.Indices.Length / 3, plain[1].Triangles - limited[1].Triangles);
        Assert.True(plain[0].ShadowCasters == limited[0].ShadowCasters && plain[1].ShadowCasters > limited[1].ShadowCasters,
            $"Casters: {plain[0].ShadowCasters}, {limited[0].ShadowCasters}, {plain[1].ShadowCasters}, {limited[1].ShadowCasters}.");
        DeleteTemporaryOutput(root);
    }

    private static async Task<List<(VisualImageBuffer Image, long Triangles, int ShadowCasters)>> CaptureStaticLodsAsync(string root, string name,
        Func<MeshVisual, MeshVisual> prepare, float[] distances, float fadeMeters, float fieldOfView = 60f)
    {
        var messages = new List<string>();
        var stats = new Dictionary<string, (long, int)>();
        await using var session = await GameTestSession<StaticLodGame>.CreateAsync(() => new StaticLodGame(prepare),
            cancellationToken: TestContext.Current.CancellationToken);
        session.StepFrames(1, 1d / 60d);
        var current = string.Empty;
        var result = await VisualVulkanCaptureSession.CaptureExistingSessionAsync(session, static g => g.World,
            [.. distances.Select((distance, i) => new VisualCaptureStage<StaticLodGame>($"{name}-{i:00}", "front",
                Look(new(0f, 0f, distance), Vector3.Zero, fieldOfView), Path.Combine(root, FormattableString.Invariant($"{name}-{i:00}-{distance:0.00}m.png")),
                BeforeStage: _ => current = $"{name}-{i:00}"))],
            width: 960, height: 540, warmupFrames: 4,
            configureRenderer: (renderer, preset) =>
            {
                var info = VisualDeterministicRenderer.Configure(renderer, preset);
                renderer.UniversalDitherFadeMeters = fadeMeters;
                return info;
            },
            drawAdditional: (_, renderer) =>
            {
                var frame = ((IViewportRendererDiagnostics)renderer).LastPresentedFrameStats;
                if (current.Length != 0)
                    stats[current] = (frame.SubmittedTriangles, ((VulkanViewportRenderer)renderer).LastPresentedShadows.Casters);
            },
            vulkanValidation: true,
            validationMessageHandler: message => { lock (messages) messages.Add(message); },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.DoesNotContain(messages, IsRendererMessage);
        var captures = new List<(VisualImageBuffer, long, int)>();
        for (var i = 0; i < distances.Length; i++)
        {
            var capture = result.Captures[i];
            Assert.True(capture.Succeeded, $"{capture.ErrorCode}: {capture.ErrorMessage}");
            var (triangles, casters) = stats[$"{name}-{i:00}"];
            captures.Add((capture.Image!, triangles, casters));
        }
        return captures;
    }
}
