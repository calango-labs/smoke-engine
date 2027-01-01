using Smoke.Camera;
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
    private sealed class CinematicVisualGame : Game
    {
        public GameScene World => Scene;

        protected override void Load()
        {
            // Red cube at center, blue cube at +6 X so camera pan/cut visibly shifts what is centered.
            Scene.Add(Primitives.Box(new(1.8f, 1.8f, 1.8f)), new(0f, 0f, 0f), new(0.95f, 0.12f, 0.12f));
            Scene.Add(Primitives.Box(new(1.8f, 1.8f, 1.8f)), new(6f, 0f, 0f), new(0.12f, 0.25f, 0.95f));
        }

        protected override void Update(float deltaTime) { }
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task CinematicCameraCutTransitionsAndRestoresMainCameraOnVulkan()
    {
        EnsureVulkanOrSkipOrFail();

        var initialCam = new Camera3D(new(0f, 0.2f, 7.5f), new(0f, 0.2f, 0f), Vector3.UnitY, MathF.PI / 3f, 0.1f, 100f);
        var seq = new CinematicSequenceDefinition(
            sequenceId: 1,
            durationMicroseconds: 1_000_000,
            cameraKeys:
            [
                new CinematicCameraKey(0, new(0f, 0.2f, 7.5f), new(0f, 0.2f, 0f)),
                new CinematicCameraKey(500_000, new(6f, 0.2f, 7.5f), new(6f, 0.2f, 0f), IsCut: true)
            ]);

        var sequencer = new CinematicSequencer();
        var activeCam = initialCam;
        var sinks = new CinematicSinks(ApplyCamera: c => activeCam = c);

        sequencer.Play(seq, in initialCam, in sinks);
        var camStart = activeCam;
        sequencer.Step(500_000, in sinks);
        var camCutToBlue = activeCam;
        sequencer.Skip(in sinks);
        var camRestored = activeCam;
        Assert.Equal(initialCam, camRestored);

        var evidenceDir = Directory.CreateTempSubdirectory("smoke-visual-cinematic-");
        bool passed = false;
        try
        {
            VisualCaptureStage<CinematicVisualGame>[] stages =
            [
                new("cine-start-red", "front", camStart, Path.Combine(evidenceDir.FullName, "0-start.png")),
                new("cine-cut-blue", "front", camCutToBlue, Path.Combine(evidenceDir.FullName, "1-cut.png")),
                new("cine-restored-red", "front", camRestored, Path.Combine(evidenceDir.FullName, "2-restored.png"))
            ];

            var ct = TestContext.Current.CancellationToken;
            var result = await VisualVulkanCaptureSession.CaptureAsync(
                ct2 => GameTestSession<CinematicVisualGame>.CreateAsync(static () => new CinematicVisualGame(), cancellationToken: ct2),
                static g => g.World,
                stages,
                width: 320,
                height: 180,
                warmupFrames: 0,
                vulkanValidation: Environment.GetEnvironmentVariable("SMOKE_VULKAN_VALIDATION") == "1",
                cancellationToken: ct);

            Assert.True(result.ReadbackSupported);
            Assert.True(result.ReadbackRestored);
            Assert.Equal(3, result.Captures.Count);
            foreach (var cap in result.Captures)
                Assert.True(cap.Succeeded, $"{cap.ErrorCode}: {cap.ErrorMessage}");

            static (double R, double G, double B) Background(VisualImageBuffer img) => SampleRegionRgb(img, 4, 80, 24, 100);
            static (double R, double G, double B) Center(VisualImageBuffer img) => SampleRegionRgb(img, 150, 80, 170, 100);

            var imgStart = result.Captures[0].Image!;
            var imgCut = result.Captures[1].Image!;
            var imgRestored = result.Captures[2].Image!;

            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(Center(imgStart), Background(imgStart), 'R'));
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(Center(imgCut), Background(imgCut), 'B'));

            var restoredCmp = VisualImageComparer.Compare(imgRestored, imgStart, new VisualComparisonOptions
            {
                ChannelTolerance = 2,
                MaxDivergentFraction = 0.002,
                AlphaMode = VisualAlphaComparisonMode.Compare
            });
            Assert.True(restoredCmp.Passed, $"Expected restored camera frame to match initial frame: {restoredCmp.FailureMessage}");

            passed = true;
        }
        finally
        {
            if (passed)
                evidenceDir.Delete(true);
            else
                TestContext.Current.SendDiagnosticMessage($"Visual cinematic test failed; preserved captures at: {evidenceDir.FullName}");
        }
    }
}
