using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Hosting;
using Smoke.Inspection.Visual;
using Smoke.Inspection.Vulkan;
using Smoke.Mathematics;
using Smoke.Platform.Tests.VisualTesting;
using Smoke.Testing;
using System.Numerics;
using System.Runtime.CompilerServices;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    /// <summary>
    /// Channel difference allowed between a GPU-skinned draw and the same pose skinned on the CPU. The two paths quantize
    /// normals to 8 bits before and after the rotation, and the GPU also quantizes weights to 8 bits.
    /// </summary>
    private const int SkinnedChannelTolerance = 6;

    /// <summary>Pixels past the tolerance allowed per comparison: silhouette samples that sub-millimetre differences flip.</summary>
    private const int SkinnedDivergentPixels = 24;

    private static readonly SkinnedColumnFixture Column = SkinnedColumnFixture.Create();

    /// <summary>Owns the ground and the skinned or static batches that the current stage submitted directly.</summary>
    private sealed class SkinnedDrawGame(bool backdrop) : Game
    {
        private readonly List<SkinnedBatchHandle> _skinned = [];
        private readonly List<MeshBatchHandle> _static = [];
        private Action<IViewportRenderer>? _pending;
        private int _drawsUntilPending;

        public GameScene World => Scene;
        public SkinnedBatchHandle Skinned => _skinned[^1];
        public int LastVisiblePoses { get; private set; }

        protected override void Load()
        {
            Scene.Add(Primitives.Box(new(60f, 0.2f, 60f)), new(0f, -0.1f, 0f), new(0.55f, 0.55f, 0.52f));
            if (backdrop)
                for (var i = -8; i <= 8; i++)
                    Scene.Add(Primitives.Box(new(0.5f, 8f, 0.5f)), new(i * 1.2f, 0f, -4f), i % 2 == 0 ? new(0.9f, 0.9f, 0.2f) : new(0.1f, 0.2f, 0.5f));
        }

        protected override void Update(float deltaTime) { }

        public void Clear(IViewportRenderer renderer)
        {
            foreach (var batch in _skinned)
                Assert.True(renderer.RemoveSkinnedMeshBatch(batch));
            foreach (var batch in _static)
                Assert.True(renderer.RemoveMeshBatch(batch));
            _skinned.Clear();
            _static.Clear();
        }

        public void AddSkinned(IViewportRenderer renderer, ReadOnlySpan<ViewportMeshInstance> instances, ReadOnlySpan<Matrix4x4> palettes,
            bool bindBounds = false)
        {
            var batch = renderer.AddSkinnedMeshBatch(Column.Mesh, instances,
                bindBounds ? SkinnedColumnFixture.BindMin : Column.AnimatedMin, bindBounds ? SkinnedColumnFixture.BindMax : Column.AnimatedMax);
            if (!palettes.IsEmpty)
                renderer.SetSkinnedMeshPalettes(batch, palettes);
            _skinned.Add(batch);
        }

        public void AddStatic(IViewportRenderer renderer, MeshData mesh, ViewportMeshInstance instance) =>
            _static.Add(renderer.AddMeshBatch(mesh, [instance]));

        /// <summary>
        /// Without warmup the capture reads the second frame of a stage. Draw callbacks run once when the stage starts and once
        /// before each frame, so the third callback precedes exactly that frame.
        /// </summary>
        public void OnCapturedFrame(Action<IViewportRenderer> change) => (_pending, _drawsUntilPending) = (change, 3);

        public void AfterDraw(IViewportRenderer renderer)
        {
            LastVisiblePoses = ((VulkanViewportRenderer)renderer).LastPresentedSkinning.Instances;
            if (_pending is null || --_drawsUntilPending > 0)
                return;
            _pending(renderer);
            _pending = null;
        }
    }

    private sealed record SkinnedStage(string Name, Camera3D Camera, Action<SkinnedDrawGame, IViewportRenderer> Submit);

    private sealed record SkinnedCapture(Dictionary<string, VisualImageBuffer> Images, Dictionary<string, int> VisiblePoses,
        List<string> Validation, bool ValidationEnabled)
    {
        public VisualImageBuffer this[string name] => Images[name];
    }

    private static string SkinnedOutputDirectory(string group)
    {
        var requested = Environment.GetEnvironmentVariable("SMOKE_SKINNED_CAPTURE_DIR");
        return string.IsNullOrWhiteSpace(requested)
            ? Directory.CreateTempSubdirectory("smoke-visual-skinned-").FullName
            : Directory.CreateDirectory(Path.Combine(requested, group)).FullName;
    }

    private static void DeleteTemporaryOutput(string root)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SMOKE_SKINNED_CAPTURE_DIR")))
            Directory.Delete(root, true);
    }

    private static async Task<SkinnedCapture> CaptureSkinnedAsync(string root, IReadOnlyList<SkinnedStage> stages, bool motion = false,
        uint width = 640, uint height = 360, bool validation = false, Action<VulkanViewportRenderer>? onConfigured = null,
        Action<List<string>>? onMessages = null, string prefix = "")
    {
        var validationMessages = new List<string>();
        onMessages?.Invoke(validationMessages);
        var visible = new Dictionary<string, int>();
        var validationEnabled = false;
        string? current = null;
        SkinnedDrawGame? game = null;
        var captureStages = stages.Select((stage, index) => new VisualCaptureStage<SkinnedDrawGame>(
            stage.Name, "front", stage.Camera, Path.Combine(root, $"{prefix}{index:00}-{stage.Name}.png"),
            ConfigureStageRenderer: (g, renderer) =>
            {
                Finish();
                game = g;
                current = stage.Name;
                stage.Submit(g, renderer);
            })).ToList();
        void Finish()
        {
            if (current is not null)
                visible[current] = game!.LastVisiblePoses;
        }

        var result = await VisualVulkanCaptureSession.CaptureAsync(
            ct => GameTestSession<SkinnedDrawGame>.CreateAsync(() => new SkinnedDrawGame(motion), cancellationToken: ct),
            static g => g.World,
            captureStages,
            width: width,
            height: height,
            warmupFrames: motion ? 0 : 4,
            configureRenderer: (renderer, preset) =>
            {
                var info = VisualDeterministicRenderer.Configure(renderer, preset);
                var vulkan = (VulkanViewportRenderer)renderer;
                validationEnabled = vulkan.ValidationEnabled;
                if (motion)
                {
                    renderer.TemporalAntiAliasingEnabled = true;
                    // Per-object motion vectors only exist without MSAA. The shutter saturates the blur at any frame rate.
                    renderer.MsaaSampleCount = 1;
                    renderer.MotionBlur = new MotionBlurSettings(Enabled: true, ShutterSeconds: 10f, MaxVelocityFraction: MotionBlurSettings.MaxAllowedVelocityFraction);
                    info = info with { TemporalAntiAliasingEnabled = true, MotionBlurSeconds = renderer.MotionBlurSeconds };
                }
                onConfigured?.Invoke(vulkan);
                return info;
            },
            drawAdditional: static (g, renderer) => g.AfterDraw(renderer),
            vulkanValidation: validation || Environment.GetEnvironmentVariable("SMOKE_VULKAN_VALIDATION") == "1",
            validationMessageHandler: message => { lock (validationMessages) validationMessages.Add(message); },
            cancellationToken: TestContext.Current.CancellationToken);
        Finish();
        // A caller that takes the messages checks them itself.
        if (onMessages is null)
            Assert.DoesNotContain(validationMessages, IsRendererMessage);
        Assert.All(result.Captures, static c => Assert.True(c.Succeeded, $"{c.ErrorCode}: {c.ErrorMessage}"));
        Assert.Equal(stages.Count, result.Captures.Count);
        var images = new Dictionary<string, VisualImageBuffer>();
        for (var i = 0; i < stages.Count; i++)
            images[stages[i].Name] = result.Captures[i].Image!;
        return new(images, visible, validationMessages, validationEnabled);
    }

    private readonly record struct SkinnedDifference(int Divergent, int MaxError, double MeanError, int MinX, int MaxX, int MinY, int MaxY);

    /// <summary>Compares RGB inside a pixel rectangle and returns the pixels past <paramref name="tolerance"/>.</summary>
    private static SkinnedDifference Difference(VisualImageBuffer actual, VisualImageBuffer expected, int tolerance = SkinnedChannelTolerance,
        int left = 0, int right = int.MaxValue)
    {
        var a = actual.Pixels.Span;
        var b = expected.Pixels.Span;
        int divergent = 0, maximum = 0, minX = int.MaxValue, maxX = -1, minY = int.MaxValue, maxY = -1;
        long sum = 0, count = 0;
        for (var y = 0; y < actual.Height; y++)
            for (var x = Math.Max(0, left); x < Math.Min(actual.Width, right); x++)
            {
                var offset = (y * actual.Width + x) * 4;
                var error = 0;
                for (var channel = 0; channel < 3; channel++)
                {
                    var delta = Math.Abs(a[offset + channel] - b[offset + channel]);
                    error = Math.Max(error, delta);
                    sum += delta;
                    count++;
                }
                maximum = Math.Max(maximum, error);
                if (error <= tolerance)
                    continue;
                divergent++;
                (minX, maxX, minY, maxY) = (Math.Min(minX, x), Math.Max(maxX, x), Math.Min(minY, y), Math.Max(maxY, y));
            }
        return new(divergent, maximum, (double)sum / count, minX, maxX, minY, maxY);
    }

    private static void Log(string text) => TestContext.Current.TestOutputHelper?.WriteLine(text);

    private static void AssertMatches(string name, VisualImageBuffer actual, VisualImageBuffer expected, VisualImageBuffer empty,
        int allowed = SkinnedDivergentPixels)
    {
        var difference = Difference(actual, expected);
        var covered = Difference(expected, empty).Divergent;
        Log($"MATCH {name}: divergent={difference.Divergent} max={difference.MaxError} mean={difference.MeanError:F5} drawn={covered}");
        Assert.True(covered > 500, $"{name}: the reference draws only {covered} pixels.");
        Assert.True(difference.Divergent <= allowed, $"{name}: {difference}");
    }

    private static void AssertDiffers(string name, VisualImageBuffer actual, VisualImageBuffer expected, int atLeast = 500)
    {
        var difference = Difference(actual, expected);
        Log($"CONTROL {name}: divergent={difference.Divergent} max={difference.MaxError}");
        Assert.True(difference.Divergent >= atLeast, $"{name}: the control must be visible, got {difference}");
    }

    private static ViewportMeshInstance Pose(Vector3 position, float yawDegrees = 0f, float scale = 1f) =>
        new(position, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawDegrees * MathF.PI / 180f), new(scale));

    private static Camera3D Look(Vector3 eye, Vector3 target, float fovDegrees = 45f) =>
        new(eye, target, Vector3.UnitY, fovDegrees * MathF.PI / 180f, 0.1f, 200f);

    private static List<SkinnedStage> PoseStages()
    {
        var camera = Look(new(1.6f, 1.9f, 4.6f), new(0.3f, 1f, 0f));
        var bend = Column.SamplePalette("Run", 0.05f);
        var instance = Pose(new(0.1f, 0.05f, 0.2f), 35f, 1.1f) with { Tint = new(1f, 0.9f, 0.8f) };
        var transposed = Array.ConvertAll(bend, static m => Matrix4x4.Transpose(m));
        Matrix4x4[] shuffled = [bend[1], bend[2], bend[0]];
        return
        [
            Stage("empty", static (_, _) => { }),
            Stage("bind-static", (g, r) => g.AddStatic(r, Column.Mesh.Mesh, instance)),
            Stage("bind-skinned", (g, r) => g.AddSkinned(r, [instance], default)),
            Stage("bind-rest-palette", (g, r) => g.AddSkinned(r, [instance], Column.RestPalette())),
            Stage("pose-static", (g, r) => g.AddStatic(r, Column.SkinOnCpu(bend), instance)),
            Stage("pose-static-8bit", (g, r) => g.AddStatic(r, Column.SkinOnCpu(bend, quantizeWeights: true), instance)),
            Stage("pose-skinned", (g, r) => g.AddSkinned(r, [instance], bend)),
            Submit("pose-static-8bit-unshadowed", camera, (g, r) => g.AddStatic(r, Column.SkinOnCpu(bend, quantizeWeights: true), instance), shadows: false),
            Submit("pose-skinned-unshadowed", camera, (g, r) => g.AddSkinned(r, [instance], bend), shadows: false),
            Stage("control-transposed", (g, r) => g.AddSkinned(r, [instance], transposed)),
            Stage("control-shuffled", (g, r) => g.AddSkinned(r, [instance], shuffled)),
            Stage("control-bind-normals", (g, r) => g.AddStatic(r, Column.SkinOnCpu(bend, keepBindNormals: true), instance))
        ];
        SkinnedStage Stage(string name, Action<SkinnedDrawGame, IViewportRenderer> submit) => Submit(name, camera, submit);
    }

    private static SkinnedStage Submit(string name, Camera3D camera, Action<SkinnedDrawGame, IViewportRenderer> submit, bool shadows = true) =>
        new(name, camera, (g, r) =>
        {
            g.Clear(r);
            r.ShadowsEnabled = shadows;
            submit(g, r);
        });

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task SkinnedPoseMatchesTheSameMeshSkinnedOnTheCpu()
    {
        EnsureVulkanOrSkipOrFail();
        var root = SkinnedOutputDirectory("pose");
        var capture = await CaptureSkinnedAsync(root, PoseStages());
        var empty = capture["empty"];
        AssertMatches("bind pose, identity palettes", capture["bind-skinned"], capture["bind-static"], empty);
        AssertMatches("bind pose, sampled rest palettes", capture["bind-rest-palette"], capture["bind-static"], empty);
        AssertMatches("animated pose", capture["pose-skinned"], capture["pose-static"], empty);
        AssertMatches("animated pose, 8-bit weights", capture["pose-skinned"], capture["pose-static-8bit"], empty);
        // With the same weight rounding and no shadow edge on the body, color and lighting agree everywhere.
        AssertMatches("animated pose, 8-bit weights, no shadows", capture["pose-skinned-unshadowed"], capture["pose-static-8bit-unshadowed"], empty, allowed: 2);
        AssertDiffers("animated vs bind", capture["pose-skinned"], capture["bind-static"]);
        AssertDiffers("transposed palette", capture["control-transposed"], capture["pose-static"]);
        AssertDiffers("shuffled joints", capture["control-shuffled"], capture["pose-static"]);
        AssertDiffers("unrotated normals", capture["control-bind-normals"], capture["pose-static"]);
        DeleteTemporaryOutput(root);
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task EightPosesInOneBatchStayIndependent()
    {
        EnsureVulkanOrSkipOrFail();
        const int count = 8, changed = 3;
        const float spacing = 3.2f, distance = 15f, fov = 50f;
        const int width = 1280, height = 720;
        var root = SkinnedOutputDirectory("crowd");
        var camera = Look(new(0f, 1f, distance), new(0f, 1f, 0f), fov);
        (string Clip, float Time)[] poses =
            [("Idle", 1f), ("Walk", 0f), ("Walk", 0.2f), ("Walk", 0.45f), ("Run", 0f), ("Run", 0.12f), ("Run", 0.27f), ("Aim", 0.25f)];
        var instances = new ViewportMeshInstance[count];
        var palettes = new Matrix4x4[count][];
        for (var i = 0; i < count; i++)
        {
            instances[i] = Pose(new((i - 3.5f) * spacing, 0f, 0f), i * 17f) with { Tint = new(1f, 1f - i * 0.05f, 1f) };
            palettes[i] = Column.SamplePalette(poses[i].Clip, poses[i].Time);
        }
        Matrix4x4[][] changedPalettes = [.. palettes];
        changedPalettes[changed] = Column.SamplePalette("Aim", 0.1f);
        Matrix4x4[][] swapped = [.. palettes];
        (swapped[1], swapped[6]) = (swapped[6], swapped[1]);

        // Without shadows a column only touches its own screen strip.
        var capture = await CaptureSkinnedAsync(root,
        [
            Submit("empty", camera, static (_, _) => { }, shadows: false),
            Submit("static", camera, (g, r) => AddStatics(g, r, palettes), shadows: false),
            Submit("static-8bit", camera, (g, r) => AddStatics(g, r, palettes, quantizeWeights: true), shadows: false),
            Submit("skinned", camera, (g, r) => g.AddSkinned(r, instances, Flatten(palettes)), shadows: false),
            // The same batch keeps running and only its palette data changes.
            new("changed-skinned", camera, (g, r) => r.SetSkinnedMeshPalettes(g.Skinned, Flatten(changedPalettes))),
            Submit("changed-static", camera, (g, r) => AddStatics(g, r, changedPalettes), shadows: false),
            Submit("control-swapped", camera, (g, r) => g.AddSkinned(r, instances, Flatten(swapped)), shadows: false)
        ], width: width, height: height);

        Assert.Equal(count, capture.VisiblePoses["skinned"]);
        AssertMatches("eight poses", capture["skinned"], capture["static"], capture["empty"]);
        AssertMatches("eight poses after one change", capture["changed-skinned"], capture["changed-static"], capture["empty"]);
        for (var i = 0; i < count; i++)
        {
            var (left, right) = Strip(i);
            var match = Difference(capture["skinned"], capture["static-8bit"], left: left, right: right);
            var drawn = Difference(capture["static"], capture["empty"], left: left, right: right).Divergent;
            var change = Difference(capture["changed-skinned"], capture["skinned"], tolerance: 0, left: left, right: right).Divergent;
            var swap = Difference(capture["control-swapped"], capture["static"], left: left, right: right).Divergent;
            Log($"INSTANCE {i} {poses[i]}: divergent={match.Divergent} max={match.MaxError} drawn={drawn} changedByOther={change} swapControl={swap}");
            Assert.True(drawn > 500, $"Pose {i} covers only {drawn} pixels.");
            Assert.True(match.Divergent <= 2, $"Pose {i}: {match}");
            if (i == changed)
                Assert.True(change > 300, $"Pose {i} must change, got {change} pixels.");
            else
                Assert.Equal(0, change);
            if (i is 1 or 6)
                Assert.True(swap > 300, $"Swapped pose {i} must be visible, got {swap} pixels.");
        }
        DeleteTemporaryOutput(root);

        void AddStatics(SkinnedDrawGame game, IViewportRenderer renderer, Matrix4x4[][] source, bool quantizeWeights = false)
        {
            for (var i = 0; i < count; i++)
                game.AddStatic(renderer, Column.SkinOnCpu(source[i], quantizeWeights: quantizeWeights), instances[i]);
        }
        static Matrix4x4[] Flatten(Matrix4x4[][] source) => [.. source.SelectMany(static p => p)];
        static (int Left, int Right) Strip(int index)
        {
            var pixelsPerMeter = height / (2f * distance * MathF.Tan(fov * MathF.PI / 360f));
            var center = width * 0.5f + (index - 3.5f) * spacing * pixelsPerMeter;
            return ((int)(center - spacing * 0.5f * pixelsPerMeter), (int)(center + spacing * 0.5f * pixelsPerMeter));
        }
    }

    private static List<SkinnedStage> ShadowStages()
    {
        // A low sun from -X throws the shadow onto a patch of ground 4 m away. The culling box of the body misses the frustum.
        var ground = Look(new(4.6f, 3f, 1f), new(4.6f, 0f, 0f), 40f);
        var bend = Column.SamplePalette("Walk", 0f);
        var instance = Pose(Vector3.Zero, 100f);
        return
        [
            Stage("shadow-empty", static (_, _) => { }),
            Stage("shadow-static", (g, r) => g.AddStatic(r, Column.SkinOnCpu(bend), instance)),
            Stage("shadow-skinned", (g, r) => g.AddSkinned(r, [instance], bend)),
            Stage("shadow-control-bind", (g, r) => g.AddSkinned(r, [instance], default))
        ];
        SkinnedStage Stage(string name, Action<SkinnedDrawGame, IViewportRenderer> submit) => Submit(name, ground, (g, r) =>
        {
            r.Light = new DirectionalLight(new(-0.9f, 0.35f, 0f), Vector3.One);
            submit(g, r);
        });
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task SkinnedShadowFollowsThePoseWithTheBodyOutsideTheView()
    {
        EnsureVulkanOrSkipOrFail();
        var root = SkinnedOutputDirectory("shadow");
        var capture = await CaptureSkinnedAsync(root, ShadowStages());
        // No pose is drawn in color, so every pixel that differs from the empty ground is shadow.
        Assert.Equal(0, capture.VisiblePoses["shadow-skinned"]);
        AssertMatches("off-screen caster shadow", capture["shadow-skinned"], capture["shadow-static"], capture["shadow-empty"]);
        AssertDiffers("shadow vs no caster", capture["shadow-skinned"], capture["shadow-empty"]);
        AssertDiffers("animated vs bind shadow", capture["shadow-skinned"], capture["shadow-control-bind"]);
        DeleteTemporaryOutput(root);
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task SkinnedArmAtTheScreenEdgeNeedsAnimatedBounds()
    {
        EnsureVulkanOrSkipOrFail();
        var root = SkinnedOutputDirectory("culling");
        var camera = Look(new(0f, 1f, 5f), new(0f, 1f, 0f), 50f);
        var aim = Column.SamplePalette("Aim", 0.25f);
        // The bind box ends at x = -4.62, outside the left edge near x = -4.1. The arm reaches x = -3.3.
        var instance = Pose(new(-4.8f, 0f, 0f));
        var capture = await CaptureSkinnedAsync(root,
        [
            Submit("edge-empty", camera, static (_, _) => { }, shadows: false),
            Submit("edge-static", camera, (g, r) => g.AddStatic(r, Column.SkinOnCpu(aim), instance), shadows: false),
            Submit("edge-animated-bounds", camera, (g, r) => g.AddSkinned(r, [instance], aim), shadows: false),
            Submit("edge-bind-bounds", camera, (g, r) => g.AddSkinned(r, [instance], aim, bindBounds: true), shadows: false)
        ]);
        Assert.Equal(1, capture.VisiblePoses["edge-animated-bounds"]);
        AssertMatches("arm at the edge, animated bounds", capture["edge-animated-bounds"], capture["edge-static"], capture["edge-empty"]);
        // Documents the contract: bounds must cover every animated pose.
        Assert.Equal(0, capture.VisiblePoses["edge-bind-bounds"]);
        var lost = Difference(capture["edge-bind-bounds"], capture["edge-empty"], tolerance: 0);
        Log($"CONTROL bind-only bounds: visible poses=0 pixels left={lost.Divergent}");
        Assert.Equal(0, lost.Divergent);
        DeleteTemporaryOutput(root);
    }

    private enum SkinnedMotion { Still, PoseChange, PoseFresh, MoveHiddenThenVisible, MovePlain, MoveFresh, FirstFrame, NearMovePlain, NearMoveFresh }

    /// <summary>
    /// The scene pass packs a skinned pixel's motion only up to 225/4096 (5.5%) of its view depth per axis and treats longer
    /// motion as missing history. At 22 m that is 1.2 m, so a 1 m respawn stays measurable. At 5 m it is 0.27 m.
    /// </summary>
    private static readonly Camera3D MotionCamera = Look(new(0.4f, 1.1f, 22f), new(0.4f, 1.1f, 0f), 11f);
    private static readonly Camera3D NearMotionCamera = Look(new(0.4f, 1.1f, 5f), new(0.4f, 1.1f, 0f));

    private static List<SkinnedStage> MotionStages(SkinnedMotion motion)
    {
        const int settleFrames = 12;
        var camera = motion is SkinnedMotion.NearMovePlain or SkinnedMotion.NearMoveFresh ? NearMotionCamera : MotionCamera;
        var before = Column.SamplePalette("Idle", 0f);
        var after = Column.SamplePalette("Walk", 0f);
        var origin = Pose(Vector3.Zero);
        var moved = Pose(new(1f, 0f, 0f));
        var stages = new List<SkinnedStage>
        {
            new("settle-00", camera, (g, r) =>
            {
                // A thin ground shadow needs several frames to settle in the temporal history, which is not blur.
                r.ShadowsEnabled = false;
                if (motion != SkinnedMotion.FirstFrame)
                    g.AddSkinned(r, [origin], before);
            })
        };
        for (var i = 1; i < settleFrames; i++)
            stages.Add(new($"settle-{i:00}", camera, static (_, _) => { }));
        stages.Add(new("change", camera, (g, _) => g.OnCapturedFrame(r =>
        {
            switch (motion)
            {
                case SkinnedMotion.PoseChange:
                    r.SetSkinnedMeshPalettes(g.Skinned, after);
                    break;
                case SkinnedMotion.PoseFresh:
                    // A new batch cannot have history, so this is the unblurred reference.
                    g.Clear(r);
                    g.AddSkinned(r, [origin], after);
                    break;
                case SkinnedMotion.MoveHiddenThenVisible:
                    r.SetSkinnedMeshInstance(g.Skinned, 0, origin with { Visible = false });
                    r.SetSkinnedMeshInstance(g.Skinned, 0, moved);
                    break;
                case SkinnedMotion.MovePlain:
                case SkinnedMotion.NearMovePlain:
                    r.SetSkinnedMeshInstance(g.Skinned, 0, moved);
                    break;
                case SkinnedMotion.MoveFresh:
                case SkinnedMotion.NearMoveFresh:
                    g.Clear(r);
                    g.AddSkinned(r, [moved], before);
                    break;
                case SkinnedMotion.FirstFrame:
                    g.AddSkinned(r, [origin], before);
                    break;
            }
        })));
        stages.Add(new("after", camera, static (_, _) => { }));
        for (var i = 0; i < 6; i++)
            stages.Add(new($"later-{i}", camera, static (_, _) => { }));
        return stages;
    }

    /// <summary>Copies the rows [top, bottom) of an image.</summary>
    private static VisualImageBuffer Rows(VisualImageBuffer image, int top, int bottom) =>
        new(image.Width, bottom - top, image.Pixels.Slice(top * image.Width * 4, (bottom - top) * image.Width * 4));

    private static int ProjectRow(Camera3D camera, Vector3 point, int height)
    {
        var view = Vector3.Transform(point, Matrix4x4.CreateLookAt(camera.Eye, camera.Target, camera.Up));
        var ndc = view.Y / -view.Z / MathF.Tan(camera.VerticalFovRadians * 0.5f);
        return (int)((0.5f - ndc * 0.5f) * height);
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task SkinnedMotionBlurFollowsOnlyRealMotion()
    {
        EnsureVulkanOrSkipOrFail();
        var root = SkinnedOutputDirectory("motion");
        var captures = new Dictionary<SkinnedMotion, SkinnedCapture>();
        foreach (var motion in Enum.GetValues<SkinnedMotion>().Where(static m => SkinnedTimingEnabled || m < SkinnedMotion.NearMovePlain))
            captures[motion] = await CaptureSkinnedAsync(root, MotionStages(motion), motion: true, prefix: $"{motion}-");

        var pose = Changed(SkinnedMotion.PoseChange, SkinnedMotion.PoseFresh);
        // The rigid part of the root segment spans y = 0 to 0.5 m and keeps still during the change.
        var split = ProjectRow(MotionCamera, new(0f, 0.45f, 0f), pose.Actual.Height);
        var bottom = ProjectRow(MotionCamera, Vector3.Zero, pose.Actual.Height);
        var moving = CountSolidDivergence(Rows(pose.Actual, 0, split), Rows(pose.Reference, 0, split));
        var fixedPart = CountSolidDivergence(Rows(pose.Actual, split, bottom), Rows(pose.Reference, split, bottom));
        Log($"MOTION pose change: moving segments={moving} fixed segment={fixedPart} (rows {split}..{bottom})");

        var still = captures[SkinnedMotion.Still];
        var stillPixels = CountSolidDivergence(still["change"], still["settle-11"]);
        var first = captures[SkinnedMotion.FirstFrame];
        var firstPixels = CountSolidDivergence(first["change"], still["change"]);
        var firstLater = CountSolidDivergence(first["change"], first["later-5"]);
        var respawn = Changed(SkinnedMotion.MoveHiddenThenVisible, SkinnedMotion.MoveFresh);
        var respawnPixels = CountSolidDivergence(respawn.Actual, respawn.Reference);
        var plain = Changed(SkinnedMotion.MovePlain, SkinnedMotion.MoveFresh);
        var plainPixels = CountSolidDivergence(plain.Actual, plain.Reference);
        var settledPose = CountSolidDivergence(captures[SkinnedMotion.PoseChange]["later-5"], captures[SkinnedMotion.PoseFresh]["later-5"]);
        Log($"MOTION still={stillPixels} firstFrame={firstPixels} firstFrameVsLater={firstLater} respawnHidden={respawnPixels} " +
            $"respawnPlain={plainPixels} settledAfterPoseChange={settledPose}");
        // Recorded, not asserted: the same move from 5 m passes the packing limit and gets no blur at all.
        if (SkinnedTimingEnabled)
        {
            var near = Changed(SkinnedMotion.NearMovePlain, SkinnedMotion.NearMoveFresh);
            Log($"LIMIT 1 m move seen from 5 m: {CountSolidDivergence(near.Actual, near.Reference)}");
        }

        Assert.True(moving >= 100, $"A pose change must blur the moving segments, got {moving} evidence={root}");
        Assert.True(fixedPart <= 4, $"The fixed segment must stay sharp, got {fixedPart} evidence={root}");
        Assert.True(stillPixels <= 4, $"A still pose must stay sharp, got {stillPixels} evidence={root}");
        Assert.True(firstPixels <= 4, $"The first frame must stay sharp, got {firstPixels} evidence={root}");
        Assert.True(respawnPixels <= 4, $"A hidden-then-visible respawn must stay sharp, got {respawnPixels} evidence={root}");
        Assert.True(plainPixels >= 100, $"A plain 1 m move must blur (positive control), got {plainPixels} evidence={root}");
        Assert.True(settledPose <= 4, $"The blur must end after the change, got {settledPose} evidence={root}");
        DeleteTemporaryOutput(root);

        (VisualImageBuffer Actual, VisualImageBuffer Reference) Changed(SkinnedMotion actual, SkinnedMotion reference) =>
            (captures[actual]["change"], captures[reference]["change"]);
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task SkinnedDrawReportsNoValidationMessages()
    {
        EnsureVulkanOrSkipOrFail();
        var root = SkinnedOutputDirectory("validation");
        List<SkinnedStage> stages = [.. PoseStages(), .. ShadowStages()];
        VulkanViewportRenderer? renderer = null;
        var beforeControl = -1;
        List<string>? messages = null;
        // The last stage breaks a Vulkan rule on the renderer's own device: a buffer without any usage flag.
        stages.Add(new("control-invalid-call", MotionCamera, (_, _) =>
        {
            beforeControl = messages!.Count;
            CreateBufferWithoutUsage(renderer!);
        }));
        var still = await CaptureSkinnedAsync(root, stages, validation: true, onConfigured: r => renderer = r, onMessages: m => messages = m);
        if (!still.ValidationEnabled)
            Assert.Skip("The Khronos validation layer is not available: " + string.Join(" ", still.Validation));
        var motion = await CaptureSkinnedAsync(root, MotionStages(SkinnedMotion.PoseChange), motion: true, validation: true, prefix: "motion-");
        foreach (var message in still.Validation.Concat(motion.Validation))
            Log("VALIDATION " + message);
        Log($"VALIDATION before control={beforeControl} after control={still.Validation.Count} motion session={motion.Validation.Count}");
        Assert.True(motion.ValidationEnabled);
        Assert.DoesNotContain(still.Validation.Take(beforeControl), IsRendererMessage);
        Assert.Contains("VUID-VkBufferCreateInfo", Assert.Single(still.Validation.Skip(beforeControl)), StringComparison.Ordinal);
        DeleteTemporaryOutput(root);
    }

    /// <summary>The Vulkan loader reports broken or old layers installed on the machine through the same messenger.</summary>
    private static bool IsRendererMessage(string message) =>
        !message.Contains("loader_get_json", StringComparison.Ordinal) &&
        !message.Contains("WARNING: Layer VK_LAYER_", StringComparison.Ordinal);

    private static void CreateBufferWithoutUsage(VulkanViewportRenderer renderer)
    {
        var host = (IVulkanPassHost)renderer;
        var info = new BufferCreateInfo { SType = StructureType.BufferCreateInfo, Size = 16, Usage = 0, SharingMode = SharingMode.Exclusive };
        ref readonly var noAllocator = ref Unsafe.NullRef<AllocationCallbacks>();
        if (host.Vk.CreateBuffer(host.Device, in info, in noAllocator, out var buffer) == Result.Success)
            host.Vk.DestroyBuffer(host.Device, buffer, in noAllocator);
    }
}
