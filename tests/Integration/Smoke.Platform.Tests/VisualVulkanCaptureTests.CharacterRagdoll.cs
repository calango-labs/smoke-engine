using Smoke.Characters;
using Smoke.Hosting;
using Smoke.Inspection.Visual;
using Smoke.Mathematics;
using Smoke.Physics;
using Smoke.Platform.Tests.VisualTesting;
using Smoke.Testing;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    /// <summary>Four walking characters of different builds are knocked over at the same moment.</summary>
    private sealed class RagdollGame : Game
    {
        private static readonly Vector3 Velocity = new(0f, 0f, 1.3f);
        private readonly List<(AnimatedCharacter Character, CharacterRagdoll Ragdoll, RagdollRig Rig, Vector3 Start)> _bodies = [];
        private PhysicsWorld _world = null!;
        private int _step;

        public GameScene World => Scene;
        /// <summary>The step at which physics takes over.</summary>
        public const int Fall = 30;

        protected override void Load()
        {
            Scene.Add(Primitives.Box(new(60f, 0.2f, 60f)), new(0f, -0.1f, 0f), new(0.55f, 0.55f, 0.52f));
            _world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
            _world.AddStaticBox(new(60f, 1f, 60f), new(0f, -0.5f, 0f));
            foreach (var (height, girth, x) in (ReadOnlySpan<(float, float, float)>)[(1.1f, 1f, -3f), (2.2f, 1f, -1f), (1.78f, 0.55f, 1f), (1.78f, 1.7f, 3f)])
            {
                var start = new Vector3(x, 0f, -1f);
                var (character, ragdoll) = CharacterRagdollTests.Create(Scene, height, girth, start);
                _bodies.Add((character, ragdoll, new(_world, (uint)_bodies.Count + 1), start));
            }
        }

        protected override void Update(float deltaTime)
        {
            _step++;
            foreach (var (character, ragdoll, rig, start) in _bodies)
            {
                if (_step <= Fall)
                {
                    character.Advance(deltaTime, new(start + Velocity * (_step * deltaTime), Velocity, true, Vector3.UnitY), Vector3.UnitZ);
                    character.Commit();
                }
                if (_step == Fall)
                {
                    ragdoll.Activate(rig, character, Velocity);
                    ragdoll.Apply(rig, character);
                    character.Commit();
                    rig.BeginStumbleToDeath();
                    rig.ApplyHitImpulse(RagdollBone.Chest, new Vector3(0.3f, 0f, -1.6f) * ragdoll.Shape.Mass, rig.GetBoneState(RagdollBone.Chest).Position);
                }
            }
            if (_step <= Fall)
                return;
            _world.Step(deltaTime);
            foreach (var (character, ragdoll, rig, _) in _bodies)
            {
                rig.StepReflexes(deltaTime);
                ragdoll.Apply(rig, character);
                character.Commit();
            }
        }

        protected override void Unload()
        {
            foreach (var body in _bodies)
                body.Rig.Dispose();
            _world?.Dispose();
        }
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task BodiesOfAnyBuildFallFromTheirWalk()
    {
        EnsureVulkanOrSkipOrFail();
        var root = SkinnedOutputDirectory("character-ragdoll");
        await using var session = await GameTestSession<RagdollGame>.CreateAsync(static () => new RagdollGame(),
            cancellationToken: TestContext.Current.CancellationToken);
        var stages = new List<VisualCaptureStage<RagdollGame>>();
        foreach (var (name, steps) in (ReadOnlySpan<(string, int)>)[("1-last-animated", RagdollGame.Fall - 1), ("2-first-simulated", 2), ("3-falling", 26), ("4-rest", 260)])
            stages.Add(new(name, "front", Look(new(4f, 3.2f, 7f), new(0f, 0.7f, -0.6f), 50f), Path.Combine(root, name + ".png"),
                ConfigureStageRenderer: (_, _) => session.StepFrames(steps, 1d / 60d)));
        var result = await VisualVulkanCaptureSession.CaptureExistingSessionAsync(session, static g => g.World, stages, width: 1280, height: 720,
            configureRenderer: static (renderer, preset) => VisualDeterministicRenderer.Configure(renderer, preset),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.All(result.Captures, static c => Assert.True(c.Succeeded, $"{c.ErrorCode}: {c.ErrorMessage}"));
        AssertDiffers("falling", result.Captures[1].Image!, result.Captures[2].Image!, atLeast: 10_000);
        AssertDiffers("rest", result.Captures[2].Image!, result.Captures[3].Image!, atLeast: 10_000);
        DeleteTemporaryOutput(root);
    }
}
