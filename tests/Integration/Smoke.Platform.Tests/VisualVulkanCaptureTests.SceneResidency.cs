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
    private sealed class ResidentAreasGame : Game
    {
        private readonly SceneResidencyController _residency = new(maxResidentScenes: 4);
        private ResidentSceneHandle _areaA;
        private ResidentSceneHandle _areaB;
        private readonly MeshVisual _sharedBox = Primitives.Box(new(1.8f, 1.8f, 1.8f));
        private bool _committed;
        private bool _pendingUnloadA;
        private bool _pendingUnloadB;

        public GameScene World => Scene;
        public SceneResidencyController Residency => _residency;

        protected override void Load()
        {
            // Persistent green cube in the primary Game.Scene on the left.
            Scene.Add(_sharedBox, new(-3.2f, 0f, 0f), new(0.1f, 0.9f, 0.15f));

            // Additive Area A (red center) and Area B (blue right) sharing the exact same box mesh.
            var sceneA = new GameScene();
            sceneA.Add(_sharedBox, new(0f, 0f, 0f), new(0.95f, 0.12f, 0.12f));
            _areaA = _residency.Prepare("area-a", new PreparedScene(sceneA));

            var sceneB = new GameScene();
            sceneB.Add(_sharedBox, new(3.2f, 0f, 0f), new(0.12f, 0.25f, 0.95f));
            _areaB = _residency.Prepare("area-b", new PreparedScene(sceneB));
        }

        protected override void Update(float deltaTime) { }

        public void DrawResidency(IViewportRenderer renderer)
        {
            if (!_committed)
            {
                _committed = true;
                _residency.Commit(_areaA, renderer);
                _residency.Commit(_areaB, renderer);
            }
            if (_pendingUnloadA)
            {
                _pendingUnloadA = false;
                _residency.Unload(_areaA, renderer);
            }
            if (_pendingUnloadB)
            {
                _pendingUnloadB = false;
                _residency.Unload(_areaB, renderer);
            }
            _residency.DrawActive(renderer);
        }

        public void RequestUnloadAreaA() => _pendingUnloadA = true;
        public void RequestUnloadAreaB() => _pendingUnloadB = true;
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task AdditiveResidentScenesCommitUnloadAndDrainCleanlyOnVulkan()
    {
        EnsureVulkanOrSkipOrFail();

        var evidenceDir = Directory.CreateTempSubdirectory("smoke-visual-residency-");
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

            VisualCaptureStage<ResidentAreasGame>[] stages =
            [
                new("all-resident", "front", camera, Path.Combine(evidenceDir.FullName, "0-all-resident.png")),
                new("after-unload-a", "front", camera, Path.Combine(evidenceDir.FullName, "1-after-unload-a.png"), static g => g.RequestUnloadAreaA()),
                new("after-unload-b", "front", camera, Path.Combine(evidenceDir.FullName, "2-after-unload-b.png"), static g => g.RequestUnloadAreaB()),
                // Extra frames to drain Vulkan deferred retirement queue under normal presentation sync.
                new("post-drain-1", "front", camera, Path.Combine(evidenceDir.FullName, "3-post-drain-1.png")),
                new("post-drain-2", "front", camera, Path.Combine(evidenceDir.FullName, "4-post-drain-2.png"))
            ];

            var ct = TestContext.Current.CancellationToken;
            var result = await VisualVulkanCaptureSession.CaptureAsync(
                ct2 => GameTestSession<ResidentAreasGame>.CreateAsync(static () => new ResidentAreasGame(), cancellationToken: ct2),
                static g => g.World,
                stages,
                width: width,
                height: height,
                warmupFrames: 0,
                vulkanValidation: Environment.GetEnvironmentVariable("SMOKE_VULKAN_VALIDATION") == "1",
                drawAdditional: static (g, r) => g.DrawResidency(r),
                cancellationToken: ct);

            Assert.True(result.ReadbackSupported);
            Assert.True(result.ReadbackRestored);
            Assert.Equal(5, result.Captures.Count);
            foreach (var cap in result.Captures)
                Assert.True(cap.Succeeded, $"{cap.ErrorCode}: {cap.ErrorMessage}");

            static (double R, double G, double B) Background(VisualImageBuffer img) => SampleRegionRgb(img, 4, 80, 24, 100);
            static (double R, double G, double B) Left(VisualImageBuffer img) => SampleRegionRgb(img, 75, 80, 95, 100);
            static (double R, double G, double B) Center(VisualImageBuffer img) => SampleRegionRgb(img, 150, 80, 170, 100);
            static (double R, double G, double B) Right(VisualImageBuffer img) => SampleRegionRgb(img, 225, 80, 245, 100);

            // Stage 0: Persistent green, Area A red, Area B blue all visible from frame 1.
            var img0 = result.Captures[0].Image!;
            var bg0 = Background(img0);
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(Left(img0), bg0, 'G'));
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(Center(img0), bg0, 'R'));
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(Right(img0), bg0, 'B'));

            // Stage 1: After unloading Area A, persistent green and Area B blue persist; center is absent.
            var img1 = result.Captures[1].Image!;
            var bg1 = Background(img1);
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(Left(img1), bg1, 'G'));
            Assert.Equal(RegionPresenceClassification.Absent, ClassifyChannelPresence(Center(img1), bg1, 'R'));
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(Right(img1), bg1, 'B'));

            // Stage 2 & 4: After unloading Area B and draining frames, only persistent green remains.
            var img4 = result.Captures[4].Image!;
            var bg4 = Background(img4);
            Assert.Equal(RegionPresenceClassification.Present, ClassifyChannelPresence(Left(img4), bg4, 'G'));
            Assert.Equal(RegionPresenceClassification.Absent, ClassifyChannelPresence(Center(img4), bg4, 'R'));
            Assert.Equal(RegionPresenceClassification.Absent, ClassifyChannelPresence(Right(img4), bg4, 'B'));

            passed = true;
        }
        finally
        {
            if (passed)
                evidenceDir.Delete(true);
            else
                TestContext.Current.SendDiagnosticMessage($"Visual residency test failed; preserved captures at: {evidenceDir.FullName}");
        }
    }
}
