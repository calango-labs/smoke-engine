using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Hosting;
using Smoke.Inspection.Visual;
using Smoke.Mathematics;
using Smoke.Platform;
using Smoke.Runtime;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    /// <summary>What one presented frame selected, and how many selections it kept from the frame before.</summary>
    private readonly record struct SelectionFrame(int Candidates, int Visible, int ShadowCasters, long Reused, long RenderBytes);

    /// <summary>Applies one change to a grid of cubes, then presents the same scene again a few times.</summary>
    private sealed class SelectionReuseApplication : IRuntimeApplication<IViewportRenderer>
    {
        public const int FramesPerStep = 4;
        public const int Cascades = 4;
        public const int PoseCount = 100;

        public static readonly string[] Steps =
            ["add", "hide", "move away", "stop casting", "turn light", "turn camera", "turn back", "replace", "occluder", "no occluder"];

        private static readonly Camera3D Camera = Look(new(0f, 12f, 24f), Vector3.Zero, 60f);
        private MeshBatchHandle _batch;
        private int _frame;
        private long _reused;

        public SelectionFrame[] Frames { get; } = new SelectionFrame[Steps.Length * FramesPerStep];
        public bool MeasureFrameAllocations => true;

        private static ViewportMeshInstance Cube(int i) => Pose(new((i % 10 - 4.5f) * 1.5f, 0.5f, (i / 10 - 4.5f) * 1.5f));

        public void Initialize(IViewportRenderer renderer)
        {
            VisualDeterministicRenderer.Configure(renderer);
            renderer.SetBatchPreview("Selection reuse", new(-10f), new(10f));
            var vulkan = (VulkanViewportRenderer)renderer;
            vulkan.ShadowsEnabled = true;
            vulkan.ShadowCascadeCount = Cascades;
            vulkan.OcclusionCullingEnabled = true;
        }

        public bool ProcessInput(IViewportRenderer renderer, in InputEvent input) => true;

        public void Update(IViewportRenderer renderer, bool drawable)
        {
            if (_frame >= Frames.Length || _frame % FramesPerStep != 0)
                return;
            var vulkan = (VulkanViewportRenderer)renderer;
            switch (Steps[_frame / FramesPerStep])
            {
                case "add":
                    renderer.SetCamera(Camera);
                    _batch = renderer.AddMeshBatch(Primitives.Box(Vector3.One).Mesh, Enumerable.Range(0, PoseCount).Select(Cube).ToArray());
                    break;
                case "hide":
                    renderer.SetMeshBatchInstance(_batch, 0, Cube(0) with { Visible = false });
                    break;
                case "move away":
                    renderer.SetMeshBatchInstance(_batch, 1, Cube(1) with { Position = new(0f, 0f, 500f) });
                    break;
                case "stop casting":
                    for (var i = 2; i < PoseCount; i += 2)
                        renderer.SetMeshBatchInstance(_batch, i, Cube(i) with { CastsShadow = false });
                    break;
                case "turn light":
                    vulkan.Light = new DirectionalLight(new(0.6f, 1f, 0.2f), Vector3.One);
                    break;
                case "turn camera":
                    renderer.SetCamera(Look(Camera.Eye, Camera.Eye + Vector3.UnitZ, 60f));
                    break;
                case "turn back":
                    renderer.SetCamera(Camera);
                    break;
                case "replace":
                    renderer.ReplaceMeshBatchInstances(_batch, Enumerable.Range(0, 40).Select(Cube).ToArray());
                    break;
                case "occluder":
                    vulkan.SetOccluders([new OccluderBox(new(0f, 6f, 12f), new(40f, 40f, 0.5f))]);
                    break;
                case "no occluder":
                    vulkan.SetOccluders([]);
                    break;
            }
        }

        public bool OnPresented(IApplicationWindow window, IViewportRenderer renderer, RuntimeFrameTiming timing)
        {
            var vulkan = (VulkanViewportRenderer)renderer;
            var visibility = vulkan.LastPresentedVisibility;
            var reused = vulkan.ReusedBatchSelections;
            Frames[_frame] = new(visibility.Candidates, visibility.VisiblePoses, vulkan.LastPresentedShadows.Casters,
                reused - _reused, timing.RenderAllocatedBytes);
            _reused = reused;
            return ++_frame < Frames.Length;
        }
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public void UnchangedBatchesKeepTheirSelectionUntilAnInputChanges()
    {
        EnsureVulkanOrSkipOrFail();
        var application = new SelectionReuseApplication();
        var messages = new List<string>();
        SmokeRuntime.Run("Smoke Selection Reuse", 640, 360, application, messages.Add, new RuntimeOptions
        {
            ShowWindow = false,
            Resizable = false,
            VulkanValidation = Environment.GetEnvironmentVariable("SMOKE_VULKAN_VALIDATION") == "1",
            PipelineCacheDirectory = "off"
        });
        Assert.DoesNotContain(messages, IsRendererMessage);

        var steps = SelectionReuseApplication.Steps
            .Select((name, i) => (name, frames: application.Frames.AsSpan(i * SelectionReuseApplication.FramesPerStep, SelectionReuseApplication.FramesPerStep).ToArray()))
            .ToDictionary(static x => x.name, static x => x.frames);
        foreach (var (name, frames) in steps)
        {
            Log($"REUSE {name}: {string.Join(" | ", frames)}");
            // The color selection always runs again after a change. A new light leaves it alone and redoes the cascades.
            Assert.Equal(name == "turn light" ? 1 : 0, frames[0].Reused);
            var reused = name switch
            {
                "occluder" => 0,
                // The scene lies behind the camera, which leaves no cascade to select for.
                "turn camera" => 1,
                _ => 1 + SelectionReuseApplication.Cascades
            };
            foreach (var later in frames[1..])
            {
                Assert.Equal((frames[0].Candidates, frames[0].Visible, frames[0].ShadowCasters), (later.Candidates, later.Visible, later.ShadowCasters));
                Assert.Equal(reused, later.Reused);
            }
            Assert.Equal(0, frames[^1].RenderBytes);
        }

        const int count = SelectionReuseApplication.PoseCount;
        Assert.Equal((count, count), (steps["add"][^1].Candidates, steps["add"][^1].Visible));
        Assert.Equal((count - 1, count - 1), (steps["hide"][^1].Candidates, steps["hide"][^1].Visible));
        Assert.Equal((count - 1, count - 2), (steps["move away"][^1].Candidates, steps["move away"][^1].Visible));
        Assert.Equal(count - 2, steps["stop casting"][^1].Visible);
        Assert.True(steps["stop casting"][^1].ShadowCasters < steps["move away"][^1].ShadowCasters);
        Assert.Equal(0, steps["turn camera"][^1].Visible);
        Assert.Equal(count - 2, steps["turn back"][^1].Visible);
        Assert.Equal((40, 40), (steps["replace"][^1].Candidates, steps["replace"][^1].Visible));
        Assert.Equal(0, steps["occluder"][^1].Visible);
        Assert.Equal(40, steps["no occluder"][^1].Visible);
    }
}
