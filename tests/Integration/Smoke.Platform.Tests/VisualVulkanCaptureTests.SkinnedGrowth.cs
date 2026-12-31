using Smoke.Animation;
using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Inspection.Visual;
using Smoke.Platform;
using Smoke.Platform.Tests.VisualTesting;
using Smoke.Runtime;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    /// <summary>
    /// Setting <c>SMOKE_SKINNED_TIMING=1</c> repeats the skinned workloads for stable times and records the uncompared motion limit.
    /// It takes about 30 seconds more.
    /// </summary>
    private static bool SkinnedTimingEnabled => Environment.GetEnvironmentVariable("SMOKE_SKINNED_TIMING") == "1";

    /// <summary>One presented frame of the growth workload.</summary>
    private readonly record struct GrowthFrame(int Visible, int Drawn, ulong PaletteRingBytes, long UpdateBytes, long RenderBytes,
        double RenderMilliseconds, double PackMilliseconds);

    /// <summary>
    /// Shows 1, 9 and 33 of 33 animated poses, then repeats the same steps. The rings only grow in the first pass, so the
    /// second pass isolates the cost of the extra poses from the cost of the growth.
    /// </summary>
    private sealed class SkinnedGrowthApplication(int framesPerPhase) : IRuntimeApplication<IViewportRenderer>
    {
        public static readonly int[] Phases = [1, 9, 33, 1, 9, 33];
        private const int PoseCount = 33;

        private readonly ViewportMeshInstance[] _instances = new ViewportMeshInstance[PoseCount];
        private readonly Matrix4x4[] _palettes = new Matrix4x4[PoseCount * 3];
        private readonly JointTransform[] _local = new JointTransform[3];
        private readonly Matrix4x4[] _model = new Matrix4x4[3];
        private readonly AnimationClip _clip = Column.Clip("Run");
        private Func<VulkanInstanceResources> _paletteUsage = null!;
        private SkinnedBatchHandle _batch;
        private int _frame;

        public GrowthFrame[] Frames { get; } = new GrowthFrame[framesPerPhase * Phases.Length];
        public bool MeasureFrameAllocations => true;

        public void Initialize(IViewportRenderer renderer)
        {
            VisualDeterministicRenderer.Configure(renderer);
            renderer.SetCamera(Look(new(0f, 6f, 20f), new(0f, 1f, 0f), 60f));
            for (var i = 0; i < PoseCount; i++)
                _instances[i] = Pose(new((i % 11 - 5) * 1.5f, 0f, (i / 11 - 1) * 2f), i * 11f) with { Visible = i < Phases[0] };
            _batch = renderer.AddSkinnedMeshBatch(Column.Mesh, _instances, Column.AnimatedMin, Column.AnimatedMax);
            var vulkan = (VulkanViewportRenderer)renderer;
            vulkan.FrameWaitTimingEnabled = true;
            // The ring reports its size only internally. Reading it proves which frames grew.
            var ring = typeof(VulkanViewportRenderer).GetField("_paletteRing", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vulkan)!;
            _paletteUsage = ring.GetType().GetProperty("Usage")!.GetMethod!.CreateDelegate<Func<VulkanInstanceResources>>(ring);
        }

        public bool ProcessInput(IViewportRenderer renderer, in InputEvent input) => true;

        public void Update(IViewportRenderer renderer, bool drawable)
        {
            if (_frame >= Frames.Length)
                return;
            var visible = Phases[_frame / framesPerPhase];
            if (_frame % framesPerPhase == 0)
                for (var i = 0; i < PoseCount; i++)
                    renderer.SetSkinnedMeshInstance(_batch, i, _instances[i] with { Visible = i < visible });
            for (var i = 0; i < PoseCount; i++)
                SkeletonPose.EvaluateLoopingPalette(Column.Skeleton, _clip, _frame / 60f + i * 0.07f, _local, _model, _palettes.AsSpan(i * 3, 3));
            renderer.SetSkinnedMeshPalettes(_batch, _palettes);
        }

        public bool OnPresented(IApplicationWindow window, IViewportRenderer renderer, RuntimeFrameTiming timing)
        {
            var vulkan = (VulkanViewportRenderer)renderer;
            var waits = vulkan.LastPresentedSubmission;
            var skinning = vulkan.LastPresentedSkinning;
            Frames[_frame] = new(Phases[_frame / framesPerPhase], skinning.Instances, _paletteUsage().AllocatedBytes,
                timing.UpdateAllocatedBytes, timing.RenderAllocatedBytes,
                Milliseconds(timing.RenderTicks - waits.FenceWaitTicks - waits.ImageAcquireTicks - waits.QueuePresentTicks),
                Milliseconds(skinning.PackTicks));
            return ++_frame < Frames.Length;
        }

        private static double Milliseconds(long ticks) => ticks * 1000d / Stopwatch.Frequency;
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public void SkinnedRingGrowthAllocatesNothingInSteadyState()
    {
        EnsureVulkanOrSkipOrFail();
        var timing = SkinnedTimingEnabled;
        var frames = timing ? 90 : 12;
        var runs = timing ? 8 : 1;
        var all = new List<GrowthFrame[]>();
        // With timing on, the first run compiles the code paths and is not reported.
        for (var run = 0; run < runs; run++)
        {
            var application = new SkinnedGrowthApplication(frames);
            var messages = new List<string>();
            SmokeRuntime.Run("Smoke Skinned Growth", 1280, 720, application, messages.Add, new RuntimeOptions
            {
                ShowWindow = false,
                Resizable = false,
                VulkanValidation = Environment.GetEnvironmentVariable("SMOKE_VULKAN_VALIDATION") == "1",
                PipelineCacheDirectory = "off"
            });
            Assert.DoesNotContain(messages, IsRendererMessage);
            if (run > 0 || !timing)
                all.Add(application.Frames);
        }

        for (var phase = 0; phase < SkinnedGrowthApplication.Phases.Length; phase++)
        {
            var start = phase * frames;
            var phaseRuns = all.Select(f => f[start..(start + frames)]).ToArray();
            Assert.All(phaseRuns, f => Assert.All(f, x => Assert.Equal(x.Visible, x.Drawn)));
            var growths = phase == 0 ? [] : all.Select(f => Enumerable.Range(start, frames).Where(i => f[i].PaletteRingBytes != f[i - 1].PaletteRingBytes)
                .Select(i => i - start).ToArray()).ToArray();
            var steady = phaseRuns.Select(f => f[(frames / 2)..]).ToArray();
            Log($"GROWTH phase {phase} visible={SkinnedGrowthApplication.Phases[phase]} pass={(phase < 3 ? "first" : "second")} " +
                $"ringGrowthFrames=[{(growths.Length == 0 ? "n/a" : string.Join(' ', growths[0]))}] ringBytes={phaseRuns[0][^1].PaletteRingBytes} " +
                $"managed bytes frame0={Join(phaseRuns.Select(static f => f[0].RenderBytes))} frame1={Join(phaseRuns.Select(static f => f[1].RenderBytes))} " +
                $"steady max render={steady.Max(static f => f.Max(static x => x.RenderBytes))} update={steady.Max(static f => f.Max(static x => x.UpdateBytes))} | " +
                $"CPU ms frame0={Median(phaseRuns.Select(static f => f[0].RenderMilliseconds)):F3} frame1={Median(phaseRuns.Select(static f => f[1].RenderMilliseconds)):F3} " +
                $"steady={Median(steady.SelectMany(static f => f.Select(static x => x.RenderMilliseconds))):F3} | " +
                $"pack ms frame0={Median(phaseRuns.Select(static f => f[0].PackMilliseconds)):F4} frame1={Median(phaseRuns.Select(static f => f[1].PackMilliseconds)):F4} " +
                $"steady={Median(steady.SelectMany(static f => f.Select(static x => x.PackMilliseconds))):F4}");
            // Two frames in flight own one buffer each, so a first visit grows exactly twice and a second visit never does.
            if (phase is 1 or 2)
                Assert.All(growths, static g => Assert.Equal([0, 1], g));
            else if (phase > 2)
                Assert.All(growths, static g => Assert.Empty(g));
            Assert.All(steady, static f => Assert.All(f, static x => Assert.Equal((0L, 0L), (x.UpdateBytes, x.RenderBytes))));
        }

        static double Median(IEnumerable<double> values)
        {
            var sorted = values.Order().ToArray();
            return sorted[sorted.Length / 2];
        }
        static string Join(IEnumerable<long> values) => string.Join('/', values.Distinct().Order());
    }
}
