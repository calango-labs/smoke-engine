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
    private enum RegionPresenceClassification
    {
        Absent,
        Ambiguous,
        Present
    }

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

    private static double MaxChannelDelta((double R, double G, double B) a, (double R, double G, double B) b) =>
        Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));

    /// <summary>
    /// Classifies a sampled RGB region into disjoint Present / Ambiguous / Absent bands for a dominant channel
    /// relative to an unoccluded background sample. Any sample in the middle zone is classified as
    /// <see cref="RegionPresenceClassification.Ambiguous"/> and fails both Present and Absent assertions.
    /// </summary>
    private static RegionPresenceClassification ClassifyChannelPresence(
        (double R, double G, double B) sample,
        (double R, double G, double B) background,
        char channel)
    {
        double dom = channel switch
        {
            'R' => sample.R,
            'G' => sample.G,
            'B' => sample.B,
            _ => throw new ArgumentOutOfRangeException(nameof(channel))
        };
        double other1 = channel == 'R' ? sample.G : sample.R;
        double other2 = channel == 'B' ? sample.G : sample.B;

        double dominance = Math.Min(dom - other1, dom - other2);
        double bgDelta = MaxChannelDelta(sample, background);

        if (dominance >= 40.0 && bgDelta >= 40.0)
            return RegionPresenceClassification.Present;

        if (bgDelta <= 15.0)
            return RegionPresenceClassification.Absent;

        return RegionPresenceClassification.Ambiguous;
    }

    [Fact]
    public void SceneLayerColorClassifierRejectsAmbiguousCounterexample()
    {
        // Regression test for PR #58 review finding: RGB (20, 30, 65) previously satisfied both
        // hidden (< 40/40) and visible (> 40/25) blue predicates simultaneously.
        var background = (R: 18.0, G: 22.0, B: 28.0);
        var counterexample = (R: 20.0, G: 30.0, B: 65.0);

        var classification = ClassifyChannelPresence(counterexample, background, 'B');
        Assert.Equal(RegionPresenceClassification.Ambiguous, classification);
        Assert.NotEqual(RegionPresenceClassification.Present, classification);
        Assert.NotEqual(RegionPresenceClassification.Absent, classification);

        // Verify clear present and clear absent bands are disjoint.
        Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence((25, 45, 200), background, 'B'));
        Assert.Equal(RegionPresenceClassification.Absent, ClassifyChannelPresence((19, 23, 29), background, 'B'));
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task SceneLayerTransitionsRenderCorrectlyFromFirstFrame()
    {
        EnsureVulkanOrSkipOrFail();

        var evidenceDir = Directory.CreateTempSubdirectory("smoke-visual-layers-");
        bool passed = false;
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
                new("initial-a", "front", camera, Path.Combine(evidenceDir.FullName, "0-initial-a.png")),
                new("additive-ab", "front", camera, Path.Combine(evidenceDir.FullName, "1-additive-ab.png"), static g => g.ShowAreaB()),
                new("only-b", "front", camera, Path.Combine(evidenceDir.FullName, "2-only-b.png"), static g => g.HideAreaA()),
                new("back-to-a", "front", camera, Path.Combine(evidenceDir.FullName, "3-back-to-a.png"), static g => g.SwitchBToA())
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

            // Sample regions around the left (persistent green), center (Area A red), right (Area B blue),
            // and an unoccluded background reference on the same horizon band (far-left edge).
            static (double R, double G, double B) Background(VisualImageBuffer img) => SampleRegionRgb(img, 4, 80, 24, 100);
            static (double R, double G, double B) Left(VisualImageBuffer img) => SampleRegionRgb(img, 75, 80, 95, 100);
            static (double R, double G, double B) Center(VisualImageBuffer img) => SampleRegionRgb(img, 150, 80, 170, 100);
            static (double R, double G, double B) Right(VisualImageBuffer img) => SampleRegionRgb(img, 225, 80, 245, 100);

            var bg0 = Background(imgInitialA);
            var initL = Left(imgInitialA);
            var initC = Center(imgInitialA);
            var initR = Right(imgInitialA);

            // Stage 0 (Frame 1): Left green Present, Center red Present, Right blue Absent (matches background).
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(initL, bg0, 'G'));
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(initC, bg0, 'R'));
            Assert.Equal(RegionPresenceClassification.Absent, ClassifyChannelPresence(initR, bg0, 'B'));

            // Stage 1 (A + B): Left green Present, Center red Present, Right blue Present with strong delta vs Stage 0.
            var bg1 = Background(imgAB);
            var abL = Left(imgAB);
            var abC = Center(imgAB);
            var abR = Right(imgAB);
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(abL, bg1, 'G'));
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(abC, bg1, 'R'));
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(abR, bg1, 'B'));
            Assert.True(MaxChannelDelta(abR, initR) >= 40.0, $"Expected strong stage delta on Right when showing Area B: initR={initR}, abR={abR}");

            // Stage 2 (B only): Left green Present, Center red Absent (matches background + strong delta vs Stage 1), Right blue Present.
            var bg2 = Background(imgOnlyB);
            var bL = Left(imgOnlyB);
            var bC = Center(imgOnlyB);
            var bR = Right(imgOnlyB);
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(bL, bg2, 'G'));
            Assert.Equal(RegionPresenceClassification.Absent, ClassifyChannelPresence(bC, bg2, 'R'));
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(bR, bg2, 'B'));
            Assert.True(MaxChannelDelta(bC, abC) >= 40.0, $"Expected strong stage delta on Center when hiding Area A: abC={abC}, bC={bC}");

            // Stage 3 (Back to A): matches Stage 0 visually!
            var backToACompare = VisualImageComparer.Compare(imgBackToA, imgInitialA, new VisualComparisonOptions
            {
                ChannelTolerance = 2,
                MaxDivergentFraction = 0.002,
                AlphaMode = VisualAlphaComparisonMode.Compare
            });
            Assert.True(backToACompare.Passed, $"Expected return to Area A to match initial frame: {backToACompare.FailureMessage}");

            TestContext.Current.SendDiagnosticMessage(
                $"Vulkan device={result.Device?.Name} bg0=({bg0.R:F0},{bg0.G:F0},{bg0.B:F0}) " +
                $"initialL=({initL.R:F0},{initL.G:F0},{initL.B:F0}) initialC=({initC.R:F0},{initC.G:F0},{initC.B:F0}) " +
                $"initialR=({initR.R:F0},{initR.G:F0},{initR.B:F0}) abR=({abR.R:F0},{abR.G:F0},{abR.B:F0}) onlyBC=({bC.R:F0},{bC.G:F0},{bC.B:F0})");

            passed = true;
        }
        finally
        {
            if (passed)
            {
                evidenceDir.Delete(true);
            }
            else
            {
                TestContext.Current.SendDiagnosticMessage($"Visual test failed; preserved capture evidence at: {evidenceDir.FullName}");
            }
        }
    }
}
