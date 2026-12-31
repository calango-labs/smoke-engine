using Smoke.Animation;
using Smoke.Assets;
using Smoke.Characters;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Inspection.Visual;
using Smoke.Inspection.Vulkan;
using Smoke.Mathematics;
using Smoke.Physics;
using Smoke.Platform.Tests.VisualTesting;
using Smoke.Testing;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    /// <summary>
    /// A character walks along +X with a bar in its hand while eight enemies hold different poses. The reference replaces every
    /// character by a static mesh skinned on the CPU, and the bar by a separately placed one.
    /// </summary>
    private sealed class CharacterGame : Game
    {
        private static readonly MeshVisual Bar = Primitives.Box(new(0.08f, 0.08f, 1.1f));
        // One end of the bar touches the socket.
        private static readonly Quaternion GripRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -0.9f);
        private static readonly Transform3 Grip = new(Vector3.Transform(new(0f, 0f, 0.5f), GripRotation), GripRotation, Vector3.One);

        private readonly List<AnimatedCharacter> _characters = [];
        private readonly List<Vector3> _tints = [];
        private readonly List<MeshBatchHandle> _references = [];
        private SkinnedModelAsset _model = null!;
        private Entity _weapon;
        private float _time;

        public GameScene World => Scene;
        public AnimatedCharacter Player => _characters[0];
        public Entity Weapon => _weapon;

        protected override void Load()
        {
            Scene.Add(Primitives.Box(new(60f, 0.2f, 60f)), new(0f, -0.1f, 0f), new(0.55f, 0.55f, 0.52f));
            _model = SkinnedModelAssetTests.LoadColumn();
            var set = new CharacterAnimationSet(_model, AnimatedCharacterTests.CreateLocomotion(_model), _model.GetClip("Aim"),
                [new(_model.GetClip("Aim"), 0.1f, 0.1f, BoneMask.FromSubtree(_model.Skeleton, 0))]);
            Add(set, new(-2f, 0f, 1.5f), Vector3.One);
            for (var i = 0; i < 8; i++)
                Add(set, new((i - 3.5f) * 1.9f, 0f, -2.5f - i % 2), new(1f, 0.6f, 0.6f));
            _weapon = Scene.Add(Bar, default, new(0.9f, 0.8f, 0.2f));
            Player.Attach(_weapon, _model.GetSocket("Hand_R"), Grip);
        }

        private void Add(CharacterAnimationSet set, Vector3 position, Vector3 tint)
        {
            _characters.Add(new(Scene, set, position, tint));
            _tints.Add(tint);
        }

        protected override void Update(float deltaTime)
        {
            _time += deltaTime;
            Player.Advance(deltaTime, new(new(-2f + 1.5f * _time, 0f, 1.5f), new(1.5f, 0f, 0f), true, Vector3.UnitY), Vector3.UnitX);
            Player.Commit();
            for (var i = 1; i < _characters.Count; i++)
            {
                var enemy = _characters[i];
                if (i == 8 && enemy.Animator.ActionClip < 0)
                    enemy.Animator.PlayAction(0);
                enemy.Advance(deltaTime * (0.6f + i * 0.13f), new(enemy.Entity.Position, new(0f, 0f, i * 0.7f - 0.7f), i != 7, Vector3.UnitY),
                    new(i - 4f, 0f, 3f));
                enemy.Commit();
            }
        }

        public void ShowReference(IViewportRenderer renderer, bool show)
        {
            foreach (var batch in _references)
                Assert.True(renderer.RemoveMeshBatch(batch));
            _references.Clear();
            foreach (var character in _characters)
            {
                var entity = character.Entity;
                entity.Visible = !show;
            }
            _weapon.Visible = !show;
            if (!show)
                return;
            for (var i = 0; i < _characters.Count; i++)
            {
                var character = _characters[i];
                var palette = new Matrix4x4[3];
                SkeletonPose.ComputeJointPalette(_model.Skeleton, character.ModelTransforms, palette);
                // The player's pose is also known from the clips alone. It idles before the first step.
                if (i == 0)
                    palette = Column.SamplePalette(_time > 0f ? "Walk" : "Idle", _time);
                AddStatic(renderer, Column.SkinOnCpu(palette, quantizeWeights: true), character.World, Vector3.One, _tints[i]);
            }
            var hand = _model.GetSocket("Hand_R").EvaluateModelMatrix(Player.ModelTransforms);
            AddStatic(renderer, Bar.Mesh, Grip.ToMatrix() * hand * Player.World, Bar.Scale, new(0.9f, 0.8f, 0.2f));
        }

        private void AddStatic(IViewportRenderer renderer, MeshData mesh, Matrix4x4 place, Vector3 scale, Vector3 tint) =>
            _references.Add(renderer.AddMeshBatch(mesh,
                [new ViewportMeshInstance(place.Translation, Quaternion.CreateFromRotationMatrix(place), scale) { Tint = tint }]));
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task GameDrawsAWalkingCharacterWithItsWeaponAmongEightEnemies()
    {
        EnsureVulkanOrSkipOrFail();
        const int poses = 3;
        var root = SkinnedOutputDirectory("character");
        var camera = Look(new(5.5f, 3.2f, 8f), new(0.2f, 0.9f, -0.8f), 50f);
        var messages = new List<string>();
        await using var session = await GameTestSession<CharacterGame>.CreateAsync(static () => new CharacterGame(),
            cancellationToken: TestContext.Current.CancellationToken);
        var stages = new List<VisualCaptureStage<CharacterGame>>();
        for (var pose = 0; pose < poses; pose++)
        {
            // The first pair is captured before any Update.
            var steps = pose * 32;
            Stage($"pose{pose}", (g, r) =>
            {
                g.ShowReference(r, false);
                if (steps > 0)
                    session.StepFrames(steps, 1d / 60d);
            });
            Stage($"pose{pose}-reference", static (g, r) => g.ShowReference(r, true));
        }
        Stage("control-no-weapon", static (g, r) =>
        {
            g.ShowReference(r, false);
            var weapon = g.Weapon;
            weapon.Visible = false;
        });

        var result = await VisualVulkanCaptureSession.CaptureExistingSessionAsync(session, static g => g.World, stages,
            width: 1280, height: 720,
            configureRenderer: static (renderer, preset) => VisualDeterministicRenderer.Configure(renderer, preset),
            vulkanValidation: Environment.GetEnvironmentVariable("SMOKE_VULKAN_VALIDATION") == "1",
            validationMessageHandler: message => { lock (messages) messages.Add(message); },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.DoesNotContain(messages, IsRendererMessage);
        Assert.Equal(stages.Count, result.Captures.Count);
        Assert.All(result.Captures, static c => Assert.True(c.Succeeded, $"{c.ErrorCode}: {c.ErrorMessage}"));
        var images = result.Captures.Select(static c => c.Image!).ToArray();
        for (var pose = 0; pose < poses; pose++)
        {
            var difference = Difference(images[pose * 2], images[pose * 2 + 1]);
            Log($"CHARACTER pose {pose}: divergent={difference.Divergent} max={difference.MaxError} mean={difference.MeanError:F5}");
            Assert.True(difference.Divergent <= SkinnedDivergentPixels, $"Pose {pose}: {difference} evidence={root}");
            if (pose > 0)
                AssertDiffers($"pose {pose} vs previous", images[pose * 2], images[pose * 2 - 2], atLeast: 5000);
        }
        AssertDiffers("weapon hidden", images[^1], images[^3]);
        DeleteTemporaryOutput(root);

        void Stage(string name, Action<CharacterGame, IViewportRenderer> configure) => stages.Add(
            new(name, "front", camera, Path.Combine(root, name + ".png"), ConfigureStageRenderer: configure));
    }
}
