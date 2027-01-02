using Smoke.Animation;
using Smoke.Characters;
using Smoke.Hosting;
using Smoke.Inspection.Visual;
using Smoke.Mathematics;
using Smoke.Platform.Tests.VisualTesting;
using Smoke.Testing;
using System.Numerics;
using Xunit;
using static Smoke.Platform.Tests.VisualTesting.HumanoidFixture;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    /// <summary>Four characters strafe to their left. The second one aims, the third one is hit, and the fourth one does both.</summary>
    private sealed class LayersGame : Game
    {
        private readonly AnimatedCharacter[] _characters = new AnimatedCharacter[4];
        private readonly CharacterLayer?[] _aims = new CharacterLayer?[4];
        private readonly CharacterLayer?[] _hits = new CharacterLayer?[4];
        private AnimationClip _aim = null!, _hit = null!;
        private int _step;

        public GameScene World => Scene;

        protected override void Load()
        {
            Scene.Add(Primitives.Box(new(60f, 0.2f, 60f)), new(0f, -0.1f, 0f), new(0.55f, 0.55f, 0.52f));
            (string, Quaternion[])[] arms =
            [
                ("UpperArm.L", [Turn(0f, 0f, -75f)]), ("UpperArm.R", [Turn(0f, 0f, 75f)]), ("LowerArm.L", [Turn(0f, -20f)]), ("LowerArm.R", [Turn(0f, 20f)])
            ];
            var idle = Clip("Idle", 1f, arms);
            var model = new HumanoidFixture().CreateModel(idle,
                Clip("Walk", 1f, [.. arms, .. Legs(Turn(-30f), Turn(30f))]),
                Clip("Left", 0.8f, [.. arms, .. Legs(Turn(0f, 0f, 28f), Turn(0f, 0f, -4f))]),
                Clip("Aim", 1f, ("Chest", [Turn(0f, 10f)]), ("UpperArm.R", [Turn(0f, 80f)]), ("LowerArm.R", [Turn(0f)]),
                    ("UpperArm.L", [Turn(0f, -60f)]), ("LowerArm.L", [Turn(0f, -75f)])),
                Clip("Hit", 0.5f, ("Spine", [Turn(0f), Turn(-28f, 0f, 14f), Turn(0f)]), ("Head", [Turn(0f), Turn(-35f), Turn(0f)])));
            _aim = model.GetClip("Aim");
            _hit = model.GetClip("Hit");
            var skeleton = model.Skeleton;
            var set = new CharacterAnimationSet(model, new DirectionalLocomotion(Toward("Walk"), Toward("Walk"), Toward("Left"), Toward("Left")));
            var upperBody = BoneMask.FromSubtree(skeleton, skeleton.IndexOf("Chest"));
            for (var i = 0; i < _characters.Length; i++)
            {
                _characters[i] = new(Scene, set, new(i * 1.7f - 3.2f, 0f, 0f));
                if (i is 1 or 3)
                    _aims[i] = _characters[i].AddLayer(upperBody);
                if (i is 2 or 3)
                    _hits[i] = _characters[i].AddLayer(overAction: true, isAdditive: true);
            }

            LocomotionBlend Toward(string clip) => new(skeleton, [new(idle, 0f), new(model.GetClip(clip), 1.2f)], 2f, 0f);
            static (string, Quaternion[])[] Legs(Quaternion a, Quaternion b) => [("UpperLeg.L", [a, b, a]), ("UpperLeg.R", [Quaternion.Conjugate(a), Quaternion.Conjugate(b), Quaternion.Conjugate(a)])];
        }

        protected override void Update(float deltaTime)
        {
            _step++;
            for (var i = 0; i < _characters.Length; i++)
            {
                _aims[i]?.Loop(_aim);
                if (_step == 48)
                    _hits[i]?.Play(_hit);
                _characters[i].Advance(deltaTime, new(new(i * 1.7f - 3.2f + _step * deltaTime, 0f, 0f), new(1f, 0f, 0f), true, Vector3.UnitY), Vector3.UnitZ);
                _characters[i].Commit();
            }
        }
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task CharactersStrafeAimAndFlinchAtTheSameTime()
    {
        EnsureVulkanOrSkipOrFail();
        var root = SkinnedOutputDirectory("character-layers");
        await using var session = await GameTestSession<LayersGame>.CreateAsync(static () => new LayersGame(),
            cancellationToken: TestContext.Current.CancellationToken);
        var stages = new List<VisualCaptureStage<LayersGame>>();
        foreach (var (name, steps) in (ReadOnlySpan<(string, int)>)[("strafe", 40), ("hit", 22), ("recovered", 38)])
            stages.Add(new(name, "front", Look(new(0.4f, 1.9f, 7.5f), new(0.4f, 0.9f, 0f), 45f), Path.Combine(root, name + ".png"),
                ConfigureStageRenderer: (_, _) => session.StepFrames(steps, 1d / 60d)));
        var result = await VisualVulkanCaptureSession.CaptureExistingSessionAsync(session, static g => g.World, stages, width: 1280, height: 720,
            configureRenderer: static (renderer, preset) => VisualDeterministicRenderer.Configure(renderer, preset),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.All(result.Captures, static c => Assert.True(c.Succeeded, $"{c.ErrorCode}: {c.ErrorMessage}"));
        AssertDiffers("hit", result.Captures[0].Image!, result.Captures[1].Image!, atLeast: 5000);
        AssertDiffers("recovered", result.Captures[1].Image!, result.Captures[2].Image!, atLeast: 5000);
        DeleteTemporaryOutput(root);
    }
}
