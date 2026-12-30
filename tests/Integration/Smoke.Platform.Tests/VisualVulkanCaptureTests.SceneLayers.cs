using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Inspection.Visual;
using Smoke.Inspection.Vulkan;
using Smoke.Mathematics;
using Smoke.Testing;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    private sealed class LayeredAreasGame : Game
    {
        private SceneLayerController _layers = null!;
        private SceneLayer _areaA;
        private SceneLayer _areaB;
        private Entity _aRoot;

        public GameScene World => Scene;

        protected override void Load()
        {
            // Persistent green cube on the left.
            Scene.Add(Primitives.Box(new(1.8f, 1.8f, 1.8f)), new(-3.2f, 0f, 0f), new(0.1f, 0.9f, 0.15f));

            // Area A: red box in the center with an attached red sphere above it.
            _aRoot = Scene.Add(Primitives.Box(new(1.8f, 1.8f, 1.8f)), new(0f, 0f, 0f), new(0.95f, 0.12f, 0.12f));
            Scene.Attach(_aRoot, Primitives.Sphere(0.75f), new(0f, 1.4f, 0f), new(0.95f, 0.12f, 0.12f));

            // Area B: blue cube on the right (shares the Unit box mesh with persistent and A).
            var bRoot = Scene.Add(Primitives.Box(new(1.8f, 1.8f, 1.8f)), new(3.2f, 0f, 0f), new(0.12f, 0.25f, 0.95f));

            _layers = new SceneLayerController(Scene, layerCapacity: 2, memberCapacity: 2);
            _areaA = _layers.CreateLayer(initiallyActive: true);
            _areaB = _layers.CreateLayer(initiallyActive: false);
            _layers.Assign(_areaA, _aRoot);
            _layers.Assign(_areaB, bRoot);
            _layers.Freeze();
        }

        protected override void Update(float deltaTime) { }

        public void ShowAreaB() => _layers.Show(_areaB);
        public void HideAreaA() => _layers.Hide(_areaA);
        public void SwitchBToA() => _layers.Switch(_areaB, _areaA);
    }

    private static (double R, double G, double B) SampleRegionRgb(VisualImageBuffer image, int x0, int y0, int x1, int y1)
    {
        var span = image.Pixels.Span;
        long sumR = 0, sumG = 0, sumB = 0;
        int count = 0;
        for (int y = y0; y < y1; y++)
        {
            int row = y * image.Width * 4;
            for (int x = x0; x < x1; x++)
            {
                int offset = row + x * 4;
                sumR += span[offset];
                sumG += span[offset + 1];
                sumB += span[offset + 2];
                count++;
            }
        }
        return (sumR / (double)count, sumG / (double)count, sumB / (double)count);
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task SceneLayerTransitionsRenderCorrectlyFromFirstFrame()
    {
        EnsureVulkanOrSkipOrFail();

        var tempDir = Directory.CreateTempSubdirectory("smoke-visual-layers-");
        try
        {
            const uint width = 320;
            const uint height = 180;
            var camera = new Camera3D(
                Eye: new Vector3(0f, 0.2f, 9.0f),
                Target: new Vector3(0f, 0.2f, 0f),
                Up: Vector3.UnitY,
                VerticalFovRadians: MathF.PI / 3f,
                NearPlane: 0.1f,
                FarPlane: 100f);

            VisualCaptureStage<LayeredAreasGame>[] stages =
            [
                new("initial-a", "front", camera, Path.Combine(tempDir.FullName, "0-initial-a.png")),
                new("additive-ab", "front", camera, Path.Combine(tempDir.FullName, "1-additive-ab.png"), static g => g.ShowAreaB()),
                new("only-b", "front", camera, Path.Combine(tempDir.FullName, "2-only-b.png"), static g => g.HideAreaA()),
                new("back-to-a", "front", camera, Path.Combine(tempDir.FullName, "3-back-to-a.png"), static g => g.SwitchBToA())
            ];

            var ct = TestContext.Current.CancellationToken;
            var result = await VisualVulkanCaptureSession.CaptureAsync(
                ct2 => GameTestSession<LayeredAreasGame>.CreateAsync(static () => new LayeredAreasGame(), cancellationToken: ct2),
                static g => g.World,
                stages,
                width: width,
                height: height,
                warmupFrames: 0,
                vulkanValidation: Environment.GetEnvironmentVariable("SMOKE_VULKAN_VALIDATION") == "1",
                cancellationToken: ct);

            Assert.True(result.ReadbackSupported);
            Assert.True(result.ReadbackRestored);
            Assert.Equal(4, result.Captures.Count);
            foreach (var cap in result.Captures)
                Assert.True(cap.Succeeded, $"{cap.ErrorCode}: {cap.ErrorMessage}");

            var imgInitialA = result.Captures[0].Image!;
            var imgAB = result.Captures[1].Image!;
            var imgOnlyB = result.Captures[2].Image!;
            var imgBackToA = result.Captures[3].Image!;

            // Sample regions around the left (persistent green), center (Area A red), and right (Area B blue) cubes.
            // At 320x180, horizontal centers are approx x=85 (left), x=160 (center), x=235 (right), y=90.
            static (double R, double G, double B) Left(VisualImageBuffer img) => SampleRegionRgb(img, 75, 80, 95, 100);
            static (double R, double G, double B) Center(VisualImageBuffer img) => SampleRegionRgb(img, 150, 80, 170, 100);
            static (double R, double G, double B) Right(VisualImageBuffer img) => SampleRegionRgb(img, 225, 80, 245, 100);

            var initL = Left(imgInitialA);
            var initC = Center(imgInitialA);
            var initR = Right(imgInitialA);

            // Stage 0 (Frame 1): Left is green-dominant, Center is red-dominant, Right is NOT blue-dominant.
            Assert.True(initL.G > initL.R + 25 && initL.G > initL.B + 25, $"Expected persistent green on left, got RGB=({initL.R:F1},{initL.G:F1},{initL.B:F1})");
            Assert.True(initC.R > initC.G + 25 && initC.R > initC.B + 25, $"Expected Area A red on center, got RGB=({initC.R:F1},{initC.G:F1},{initC.B:F1})");
            Assert.False(initR.B > initR.R + 40 && initR.B > initR.G + 40, $"Expected Area B hidden on frame 1, got RGB=({initR.R:F1},{initR.G:F1},{initR.B:F1})");

            // Stage 1 (A + B): Left green, Center red, Right blue.
            var abL = Left(imgAB);
            var abC = Center(imgAB);
            var abR = Right(imgAB);
            Assert.True(abL.G > abL.R + 25 && abL.G > abL.B + 25, $"Expected persistent green in A+B, got RGB=({abL.R:F1},{abL.G:F1},{abL.B:F1})");
            Assert.True(abC.R > abC.G + 25 && abC.R > abC.B + 25, $"Expected Area A red in A+B, got RGB=({abC.R:F1},{abC.G:F1},{abC.B:F1})");
            Assert.True(abR.B > abR.R + 40 && abR.B > abR.G + 25, $"Expected Area B blue in A+B, got RGB=({abR.R:F1},{abR.G:F1},{abR.B:F1})");

            // Stage 2 (B only): Left green, Center hidden (no longer red-dominant), Right blue.
            var bL = Left(imgOnlyB);
            var bC = Center(imgOnlyB);
            var bR = Right(imgOnlyB);
            Assert.True(bL.G > bL.R + 25 && bL.G > bL.B + 25, $"Expected persistent green in B-only, got RGB=({bL.R:F1},{bL.G:F1},{bL.B:F1})");
            Assert.False(bC.R > bC.G + 25 && bC.R > bC.B + 25, $"Expected Area A hidden in B-only, got RGB=({bC.R:F1},{bC.G:F1},{bC.B:F1})");
            Assert.True(bR.B > bR.R + 40 && bR.B > bR.G + 25, $"Expected Area B blue in B-only, got RGB=({bR.R:F1},{bR.G:F1},{bR.B:F1})");

            // Stage 3 (Back to A): matches Stage 0 visually!
            var backToACompare = VisualImageComparer.Compare(imgBackToA, imgInitialA, new VisualComparisonOptions
            {
                ChannelTolerance = 2,
                MaxDivergentFraction = 0.002,
                AlphaMode = VisualAlphaComparisonMode.Compare
            });
            Assert.True(backToACompare.Passed, $"Expected return to Area A to match initial frame: {backToACompare.FailureMessage}");

            TestContext.Current.SendDiagnosticMessage(
                $"Vulkan device={result.Device?.Name} initialL=({initL.R:F0},{initL.G:F0},{initL.B:F0}) " +
                $"initialC=({initC.R:F0},{initC.G:F0},{initC.B:F0}) initialR=({initR.R:F0},{initR.G:F0},{initR.B:F0}) " +
                $"abR=({abR.R:F0},{abR.G:F0},{abR.B:F0}) onlyBC=({bC.R:F0},{bC.G:F0},{bC.B:F0})");
        }
        finally
        {
            tempDir.Delete(true);
        }
    }
}
