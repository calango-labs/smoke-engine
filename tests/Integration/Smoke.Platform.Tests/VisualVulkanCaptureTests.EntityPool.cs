using Smoke.Characters;
using Smoke.Core;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Inspection.Visual;
using Smoke.Platform.Tests.VisualTesting;
using Smoke.Mathematics;
using Smoke.Testing;
using Smoke.World;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    /// <summary>
    /// Moves one visible cube from A to B between two frames, either by reusing a single pool slot or, as the
    /// control, by hiding one copy and showing another. Both must present the same pixels.
    /// </summary>
    private sealed class RespawnGame(bool reuseSlot, bool glide, Vector3 from, Vector3 to, bool character = false) : Game
    {
        private EntityPool _pool = null!;
        private readonly List<(AnimatedCharacter Body, Entity Weapon)> _characters = [];
        private SlotHandle _first;
        private Action<RespawnGame>? _pending;
        private int _drawsUntilPending;

        public GameScene World => Scene;

        protected override void Load()
        {
            // A backdrop with edges gives TAA some history to smear.
            for (int i = -6; i <= 6; i++)
                Scene.Add(Primitives.Box(new(0.5f, 8f, 0.5f)), new(i * 1.2f, 0f, -4f), i % 2 == 0 ? new(0.9f, 0.9f, 0.2f) : new(0.1f, 0.2f, 0.5f));
            if (character)
            {
                var model = SkinnedModelAssetTests.LoadColumn();
                var set = new CharacterAnimationSet(model, AnimatedCharacterTests.CreateLocomotion(model));
                AddCharacter(from, visible: true);
                if (!reuseSlot)
                    AddCharacter(to, visible: false);
                return;

                void AddCharacter(Vector3 position, bool visible)
                {
                    var body = new AnimatedCharacter(Scene, set, position, new(0.95f, 0.1f, 0.1f));
                    var weapon = Scene.Add(Primitives.Box(new(0.3f, 0.3f, 0.9f)), default, new(0.1f, 0.9f, 0.2f));
                    body.Attach(weapon, model.GetSocket("Hand_R"), Transform3.Identity);
                    _characters.Add((body, weapon));
                    Show(_characters.Count - 1, visible);
                }
            }
            var prototype = Scene.Add(Primitives.Box(new(1f, 1f, 1f)), default, new(0.95f, 0.1f, 0.1f));
            prototype.Visible = false;
            _pool = new EntityPool(Scene, prototype, reuseSlot ? 1 : 2);
            Assert.True(_pool.TrySpawn(from, out _first));
        }

        protected override void Update(float deltaTime) { }

        /// <summary>
        /// Without warmup the controller requests its readback after a stage's first present and reads the second frame.
        /// Applying the change after the second draw puts it on exactly that frame.
        /// </summary>
        public void ApplyOnCapturedFrame(Action<RespawnGame> change) => (_pending, _drawsUntilPending) = (change, 2);

        public void AfterDraw()
        {
            if (_pending is null || --_drawsUntilPending > 0) return;
            _pending(this);
            _pending = null;
        }

        public void Release() => Assert.True(_pool.Despawn(_first));

        public void Spawn() => Assert.True(_pool.TrySpawn(to, out _));

        private void Show(int index, bool visible)
        {
            var (body, weapon) = _characters[index];
            var entity = body.Entity;
            entity.Visible = visible;
            weapon.Visible = visible;
        }

        private void MoveCharacter()
        {
            if (!reuseSlot)
            {
                Show(1, true);
                Show(0, false);
            }
            else if (glide)
            {
                _characters[0].Body.Advance(0f, new(to, default, true, Vector3.UnitY), Vector3.UnitZ);
                _characters[0].Body.Commit();
            }
            else
            {
                _characters[0].Body.Restart(to, Vector3.UnitZ);
            }
        }

        public void Move()
        {
            if (character)
                MoveCharacter();
            else if (glide && reuseSlot)
            {
                Assert.True(_pool.TryGet(_first, out var copy));
                copy.Position = to;
            }
            else if (reuseSlot)
            {
                Release();
                Spawn();
            }
            else
            {
                Spawn();
                Release();
            }
        }
    }

    /// <summary>
    /// Divergent pixels whose whole 3x3 neighborhood diverges. Two runs may be out of phase in the TAA jitter,
    /// which shifts one-pixel edges; a trail covers an area.
    /// </summary>
    private static int CountSolidDivergence(VisualImageBuffer actual, VisualImageBuffer reference)
    {
        int width = actual.Width, height = actual.Height, solid = 0;
        var a = actual.Pixels.Span;
        var b = reference.Pixels.Span;
        var divergent = new bool[width * height];
        for (int i = 0; i < divergent.Length; i++)
            for (int channel = 0; channel < 3; channel++)
                divergent[i] |= Math.Abs(a[i * 4 + channel] - b[i * 4 + channel]) > 16;
        for (int y = 1; y < height - 1; y++)
            for (int x = 1; x < width - 1; x++)
            {
                bool all = true;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                        all &= divergent[(y + dy) * width + x + dx];
                if (all) solid++;
            }
        return solid;
    }

    [Theory]
    [Trait("Category", "VisualVulkan")]
    [InlineData("far", 6f, false)]
    [InlineData("far-blur", 6f, true)]
    [InlineData("near", 2f, false)]
    [InlineData("near-blur", 2f, true)]
    [InlineData("next-frame-blur", 2f, true)]
    [InlineData("glide-blur", 2f, true)]
    [InlineData("character-blur", 1f, true)]
    // Short enough for the skinned motion to be representable, so a missing reset would blur the body as well as the weapon.
    [InlineData("character-near-blur", 0.35f, true)]
    [InlineData("character-glide-blur", 0.35f, true)]
    public async Task RecycledPoolCopyLeavesNoTemporalTrail(string name, float distance, bool motionBlur)
    {
        EnsureVulkanOrSkipOrFail();
        const int settleFrames = 12;
        var from = new Vector3(-distance / 2f, 0f, 0f);
        var to = new Vector3(distance / 2f, 0f, 0f);
        bool nextFrame = name.StartsWith("next-frame", StringComparison.Ordinal);
        // Moving a live copy is real motion: it must streak, which proves the measurement can see a trail.
        bool glide = name.Contains("glide", StringComparison.Ordinal);
        bool character = name.StartsWith("character", StringComparison.Ordinal);
        var requested = Environment.GetEnvironmentVariable("SMOKE_POOL_CAPTURE_DIR");
        var root = string.IsNullOrWhiteSpace(requested)
            ? Directory.CreateTempSubdirectory("smoke-visual-pool-").FullName
            : Directory.CreateDirectory(Path.Combine(requested, name)).FullName;

        var recycled = await CaptureAsync(reuseSlot: true, "recycled");
        var control = await CaptureAsync(reuseSlot: false, "control");

        Assert.Equal(control.Count, recycled.Count);
        int trail = 0;
        var perFrame = new List<int>();
        for (int i = settleFrames; i < control.Count; i++)
        {
            perFrame.Add(CountSolidDivergence(recycled[i], control[i]));
            trail = Math.Max(trail, perFrame[^1]);
        }
        TestContext.Current.TestOutputHelper?.WriteLine($"{name}: solid divergent pixels per frame [{string.Join(", ", perFrame)}]");
        if (glide)
            Assert.True(trail >= 100, $"{name}: expected a visible streak, got {trail} evidence={root}");
        else
            // Measured in six runs: identical controls differ by up to 11 pixels, because the TAA phase varies and the narrow body stands
            // beside a backdrop bar. Without the motion reset the trail has 419 pixels at 1 m and 1,290 at 0.35 m.
            Assert.True(trail <= (character ? 16 : 4), $"{name}: respawn trail of {trail} pixels [{string.Join(", ", perFrame)}] evidence={root}");
        if (string.IsNullOrWhiteSpace(requested))
            Directory.Delete(root, true);

        async Task<List<VisualImageBuffer>> CaptureAsync(bool reuseSlot, string label)
        {
            var camera = new Camera3D(new(0f, 0.5f, 8f), Vector3.Zero, Vector3.UnitY, MathF.PI / 3f, 0.1f, 100f);
            var stages = new List<VisualCaptureStage<RespawnGame>>();
            for (int i = 0; i < settleFrames; i++)
                stages.Add(Stage($"settle-{i:00}"));
            if (nextFrame)
            {
                stages.Add(Stage("released", static g => g.ApplyOnCapturedFrame(static g => g.Release())));
                stages.Add(Stage("respawned", static g => g.ApplyOnCapturedFrame(static g => g.Spawn())));
            }
            else
            {
                stages.Add(Stage("respawned", static g => g.ApplyOnCapturedFrame(static g => g.Move())));
            }
            stages.Add(Stage("after"));

            var result = await VisualVulkanCaptureSession.CaptureAsync(
                ct => GameTestSession<RespawnGame>.CreateAsync(() => new RespawnGame(reuseSlot, glide, from, to, character), cancellationToken: ct),
                static g => g.World,
                stages,
                width: 480,
                height: 270,
                warmupFrames: 0,
                configureRenderer: (renderer, preset) =>
                {
                    var info = VisualDeterministicRenderer.Configure(renderer, preset);
                    renderer.TemporalAntiAliasingEnabled = true;
                    // Per-object motion vectors only exist without MSAA.
                    renderer.MsaaSampleCount = 1;
                    if (motionBlur)
                        // A shutter far beyond any frame time saturates the blur, whatever the frame rate.
                        renderer.MotionBlur = new MotionBlurSettings(Enabled: true, ShutterSeconds: 10f, MaxVelocityFraction: MotionBlurSettings.MaxAllowedVelocityFraction);
                    return info with { TemporalAntiAliasingEnabled = true, MotionBlurSeconds = renderer.MotionBlurSeconds };
                },
                drawAdditional: static (g, _) => g.AfterDraw(),
                vulkanValidation: Environment.GetEnvironmentVariable("SMOKE_VULKAN_VALIDATION") == "1",
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.All(result.Captures, c => Assert.True(c.Succeeded, $"{c.ErrorCode}: {c.ErrorMessage}"));
            return [.. result.Captures.Select(static c => c.Image!)];

            VisualCaptureStage<RespawnGame> Stage(string checkpoint, Action<RespawnGame>? before = null) =>
                new(checkpoint, "front", camera, Path.Combine(root, $"{label}-{stages.Count:00}-{checkpoint}.png"), before);
        }
    }
}
