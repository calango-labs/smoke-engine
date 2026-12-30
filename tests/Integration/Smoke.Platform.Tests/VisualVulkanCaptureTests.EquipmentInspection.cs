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
    private sealed class EquipmentInspectionGame : Game
    {
        private readonly EquipmentInspectionController _inspection = new();
        private bool _pendingOpen;
        private bool _pendingPreview;
        private bool _pendingCancel;
        private bool _pendingConfirm;
        private bool _pendingClose;

        public GameScene World => Scene;
        public EquipmentInspectionController Inspection => _inspection;

        protected override void Load()
        {
            // Main gameplay scene: green cube on the left (must remain untouched by inspection!).
            Scene.Add(Primitives.Box(new(1.6f, 1.6f, 1.6f)), new(-3.2f, 0f, 0f), new(0.1f, 0.9f, 0.15f));
        }

        protected override void Update(float deltaTime) { }

        public void DrawInspection(IViewportRenderer renderer)
        {
            if (_pendingOpen)
            {
                _pendingOpen = false;
                _inspection.Open(renderer, new BoundingBox3(new(-1, -1, -1), new(1, 1, 1)), scene =>
                {
                    // Base equipment chassis in center (neutral gray) + optional blue attachment on right (starts hidden).
                    scene.Add(Primitives.Box(new(1.4f, 1.4f, 1.4f)), new(0f, 0f, 0f), new(0.75f, 0.75f, 0.75f));
                    var previewPart = scene.Add(Primitives.Box(new(1.8f, 1.8f, 1.8f)), new(3.2f, 0f, 0f), new(0.12f, 0.25f, 0.95f));
                    previewPart.Visible = false;
                    return new Dictionary<string, Entity>(StringComparer.Ordinal) { ["aux"] = previewPart };
                });
            }
            if (_pendingPreview)
            {
                _pendingPreview = false;
                _inspection.BeginPartPreview("aux", "aux-lens");
            }
            if (_pendingCancel)
            {
                _pendingCancel = false;
                _inspection.CancelPartPreview();
            }
            if (_pendingConfirm)
            {
                _pendingConfirm = false;
                _inspection.BeginPartPreview("aux", "aux-lens");
                _inspection.ConfirmPartPreview();
            }
            if (_pendingClose)
            {
                _pendingClose = false;
                _inspection.Close(renderer);
            }

            _inspection.Draw(renderer);
        }

        public void RequestOpen() => _pendingOpen = true;
        public void RequestPreview() => _pendingPreview = true;
        public void RequestCancel() => _pendingCancel = true;
        public void RequestConfirm() => _pendingConfirm = true;
        public void RequestClose() => _pendingClose = true;
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task EquipmentInspectionReadbackVerifiesPreviewCancelConfirmAndCleanClose()
    {
        EnsureVulkanOrSkipOrFail();

        var evidenceDir = Directory.CreateTempSubdirectory("smoke-visual-inspection-");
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

            VisualCaptureStage<EquipmentInspectionGame>[] stages =
            [
                new("main-only", "front", camera, Path.Combine(evidenceDir.FullName, "0-main-only.png")),
                new("open-inspection", "front", camera, Path.Combine(evidenceDir.FullName, "1-open.png"), static g => g.RequestOpen()),
                new("preview-part", "front", camera, Path.Combine(evidenceDir.FullName, "2-preview.png"), static g => g.RequestPreview()),
                new("cancel-preview", "front", camera, Path.Combine(evidenceDir.FullName, "3-cancel.png"), static g => g.RequestCancel()),
                new("confirm-part", "front", camera, Path.Combine(evidenceDir.FullName, "4-confirm.png"), static g => g.RequestConfirm()),
                new("closed-back-to-main", "front", camera, Path.Combine(evidenceDir.FullName, "5-closed.png"), static g => g.RequestClose())
            ];

            var ct = TestContext.Current.CancellationToken;
            var result = await VisualVulkanCaptureSession.CaptureAsync(
                ct2 => GameTestSession<EquipmentInspectionGame>.CreateAsync(static () => new EquipmentInspectionGame(), cancellationToken: ct2),
                static g => g.World,
                stages,
                width: width,
                height: height,
                warmupFrames: 0,
                vulkanValidation: Environment.GetEnvironmentVariable("SMOKE_VULKAN_VALIDATION") == "1",
                drawAdditional: static (g, r) => g.DrawInspection(r),
                cancellationToken: ct);

            Assert.True(result.ReadbackSupported);
            Assert.True(result.ReadbackRestored);
            Assert.Equal(6, result.Captures.Count);
            foreach (var cap in result.Captures)
                Assert.True(cap.Succeeded, $"{cap.ErrorCode}: {cap.ErrorMessage}");

            static (double R, double G, double B) Background(VisualImageBuffer img) => SampleRegionRgb(img, 4, 80, 24, 100);
            static (double R, double G, double B) Left(VisualImageBuffer img) => SampleRegionRgb(img, 75, 80, 95, 100);
            static (double R, double G, double B) Right(VisualImageBuffer img) => SampleRegionRgb(img, 225, 80, 245, 100);

            var imgMain = result.Captures[0].Image!;
            var imgOpen = result.Captures[1].Image!;
            var imgPreview = result.Captures[2].Image!;
            var imgCancel = result.Captures[3].Image!;
            var imgConfirm = result.Captures[4].Image!;
            var imgClosed = result.Captures[5].Image!;

            // Main scene green persists across all stages; blue preview part appears on preview, disappears on cancel, stays on confirm!
            Assert.Equal(RegionPresenceClassification.Absent, ClassifyChannelPresence(Right(imgOpen), Background(imgOpen), 'B'));
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(Right(imgPreview), Background(imgPreview), 'B'));
            Assert.Equal(RegionPresenceClassification.Absent, ClassifyChannelPresence(Right(imgCancel), Background(imgCancel), 'B'));
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(Right(imgConfirm), Background(imgConfirm), 'B'));
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(Left(imgConfirm), Background(imgConfirm), 'G'));

            // Closing inspection restores the exact main scene image!
            var closedVsMain = VisualImageComparer.Compare(imgClosed, imgMain, new VisualComparisonOptions
            {
                ChannelTolerance = 2,
                MaxDivergentFraction = 0.002,
                AlphaMode = VisualAlphaComparisonMode.Compare
            });
            Assert.True(closedVsMain.Passed, $"Expected closed inspection frame to match initial main frame: {closedVsMain.FailureMessage}");

            passed = true;
        }
        finally
        {
            if (passed)
                evidenceDir.Delete(true);
            else
                TestContext.Current.SendDiagnosticMessage($"Visual inspection test failed; preserved captures at: {evidenceDir.FullName}");
        }
    }
}
