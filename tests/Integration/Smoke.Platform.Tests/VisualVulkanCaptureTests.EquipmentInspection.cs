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
    private sealed class EquipmentInspectionGame : Game
    {
        private readonly EquipmentInspectionController _inspection = new();
        private bool _pendingOpen;
        private bool _pendingPreviewTop;
        private bool _pendingSwitchToAuxAndOrbit;
        private bool _pendingCancel;
        private bool _pendingConfirmAux;
        private bool _pendingClose;

        public GameScene World => Scene;
        public EquipmentInspectionController Inspection => _inspection;
        public Camera3D LastInspectionCamera { get; private set; }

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
                    // Base equipment chassis in center (neutral gray), red top slot, and blue right slot (both start hidden).
                    scene.Add(Primitives.Box(new(1.4f, 1.4f, 1.4f)), new(0f, 0f, 0f), new(0.75f, 0.75f, 0.75f));
                    var topPart = scene.Add(Primitives.Box(new(1.6f, 1.6f, 1.6f)), new(0f, 2.2f, 0f), new(0.95f, 0.15f, 0.12f));
                    topPart.Visible = false;
                    var auxPart = scene.Add(Primitives.Box(new(1.8f, 1.8f, 1.8f)), new(3.2f, 0f, 0f), new(0.12f, 0.25f, 0.95f));
                    auxPart.Visible = false;
                    return new Dictionary<string, Entity>(StringComparer.Ordinal)
                    {
                        ["top"] = topPart,
                        ["aux"] = auxPart
                    };
                });
            }
            if (_pendingPreviewTop)
            {
                _pendingPreviewTop = false;
                _inspection.BeginPartPreview("top", "top-visor");
            }
            if (_pendingSwitchToAuxAndOrbit)
            {
                _pendingSwitchToAuxAndOrbit = false;
                // Orbit/zoom inspection camera and switch preview from top -> aux; top must revert to hidden!
                _inspection.Orbit(0.65f, 0.35f);
                _inspection.Zoom(-0.5f);
                LastInspectionCamera = _inspection.GetInspectionCamera();
                _inspection.BeginPartPreview("aux", "aux-lens");
            }
            if (_pendingCancel)
            {
                _pendingCancel = false;
                _inspection.CancelPartPreview();
            }
            if (_pendingConfirmAux)
            {
                _pendingConfirmAux = false;
                _inspection.BeginPartPreview("aux", "aux-lens");
                _inspection.ConfirmPartPreview();
            }
            if (_pendingClose)
            {
                _pendingClose = false;
                // Close without passing renderer to prove owner-based GPU resource release on live Vulkan!
                _inspection.Close();
            }

            _inspection.Draw(renderer);
        }

        public void RequestOpen() => _pendingOpen = true;
        public void RequestPreviewTop() => _pendingPreviewTop = true;
        public void RequestSwitchToAuxAndOrbit() => _pendingSwitchToAuxAndOrbit = true;
        public void RequestCancel() => _pendingCancel = true;
        public void RequestConfirmAux() => _pendingConfirmAux = true;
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
            var mainCamera = new Camera3D(
                Eye: new Vector3(0f, 0.2f, 9.0f),
                Target: new Vector3(0f, 0.2f, 0f),
                Up: Vector3.UnitY,
                VerticalFovRadians: MathF.PI / 3f,
                NearPlane: 0.1f,
                FarPlane: 100f);

            EquipmentInspectionGame? capturedGame = null;
            VisualCaptureStage<EquipmentInspectionGame>[] stages =
            [
                new("main-only", "front", mainCamera, Path.Combine(evidenceDir.FullName, "0-main-only.png"), g => capturedGame = g),
                new("open-inspection", "front", mainCamera, Path.Combine(evidenceDir.FullName, "1-open.png"), static g => g.RequestOpen()),
                new("preview-top", "front", mainCamera, Path.Combine(evidenceDir.FullName, "2-preview-top.png"), static g => g.RequestPreviewTop()),
                new("switch-to-aux", "front", mainCamera, Path.Combine(evidenceDir.FullName, "3-switch-aux.png"), static g => g.RequestSwitchToAuxAndOrbit()),
                new("cancel-preview", "front", mainCamera, Path.Combine(evidenceDir.FullName, "4-cancel.png"), static g => g.RequestCancel()),
                new("confirm-aux", "front", mainCamera, Path.Combine(evidenceDir.FullName, "5-confirm.png"), static g => g.RequestConfirmAux()),
                new("closed-back-to-main", "front", mainCamera, Path.Combine(evidenceDir.FullName, "6-closed.png"), static g => g.RequestClose())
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
            Assert.Equal(7, result.Captures.Count);
            foreach (var cap in result.Captures)
                Assert.True(cap.Succeeded, $"{cap.ErrorCode}: {cap.ErrorMessage}");

            Assert.NotNull(capturedGame);
            // Inspection camera orbited independently without altering the main gameplay camera!
            Assert.NotEqual(mainCamera.Eye, capturedGame!.LastInspectionCamera.Eye);
            Assert.False(capturedGame.Inspection.IsOpen);
            Assert.False(capturedGame.Inspection.HasExclusiveResources);

            static (double R, double G, double B) Background(VisualImageBuffer img) => SampleRegionRgb(img, 4, 80, 24, 100);
            static (double R, double G, double B) TopBackground(VisualImageBuffer img) => SampleRegionRgb(img, 4, 46, 24, 66);
            static (double R, double G, double B) Left(VisualImageBuffer img) => SampleRegionRgb(img, 75, 80, 95, 100);
            static (double R, double G, double B) Top(VisualImageBuffer img) => SampleRegionRgb(img, 150, 46, 170, 66);
            static (double R, double G, double B) Right(VisualImageBuffer img) => SampleRegionRgb(img, 225, 80, 245, 100);

            var imgMain = result.Captures[0].Image!;
            var imgOpen = result.Captures[1].Image!;
            var imgPreviewTop = result.Captures[2].Image!;
            var imgSwitchAux = result.Captures[3].Image!;
            var imgCancel = result.Captures[4].Image!;
            var imgConfirm = result.Captures[5].Image!;
            var imgClosed = result.Captures[6].Image!;

            // Open: both top (red) and right (blue) are absent; main scene left (green) is present.
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(Left(imgOpen), Background(imgOpen), 'G'));
            Assert.Equal(RegionPresenceClassification.Absent, ClassifyChannelPresence(Top(imgOpen), TopBackground(imgOpen), 'R'));
            Assert.Equal(RegionPresenceClassification.Absent, ClassifyChannelPresence(Right(imgOpen), Background(imgOpen), 'B'));

            // Preview top: red appears, blue remains absent.
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(Top(imgPreviewTop), TopBackground(imgPreviewTop), 'R'));
            Assert.Equal(RegionPresenceClassification.Absent, ClassifyChannelPresence(Right(imgPreviewTop), Background(imgPreviewTop), 'B'));

            // Switch to aux + orbit inspection camera: top red is undone (absent), right blue appears, main left green untouched!
            Assert.Equal(RegionPresenceClassification.Absent, ClassifyChannelPresence(Top(imgSwitchAux), TopBackground(imgSwitchAux), 'R'));
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(Right(imgSwitchAux), Background(imgSwitchAux), 'B'));
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(Left(imgSwitchAux), Background(imgSwitchAux), 'G'));

            // Cancel preview: both top and right are absent; main left green still untouched.
            Assert.Equal(RegionPresenceClassification.Absent, ClassifyChannelPresence(Top(imgCancel), TopBackground(imgCancel), 'R'));
            Assert.Equal(RegionPresenceClassification.Absent, ClassifyChannelPresence(Right(imgCancel), Background(imgCancel), 'B'));
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(Left(imgCancel), Background(imgCancel), 'G'));

            // Confirm aux: right blue stays present, top stays absent, main left green stays present.
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(Right(imgConfirm), Background(imgConfirm), 'B'));
            Assert.Equal(RegionPresenceClassification.Absent, ClassifyChannelPresence(Top(imgConfirm), TopBackground(imgConfirm), 'R'));
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(Left(imgConfirm), Background(imgConfirm), 'G'));

            // Closing inspection (without renderer arg) releases exclusive resources and restores the exact main scene image!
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
