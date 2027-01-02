using Smoke.Animation;
using Smoke.Assets;
using Smoke.Characters;
using Smoke.Combat;
using Smoke.Hosting;
using Smoke.Mathematics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class AnimatedCharacterTests
{
    private static readonly Transform3 Grip = new(new(0.1f, 0.2f, 0f), Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.7f), new(0.5f));

    /// <summary>The place of a held entity, composed from matrices without the code under test.</summary>
    private static Matrix4x4 HeldPlace(AnimatedCharacter character, Transform3 grip) =>
        grip.ToMatrix() * Model.GetSocket("Hand_R").EvaluateModelMatrix(character.ModelTransforms) * character.World;

    [Fact]
    public void WeaponAndBodyAreSubmittedTogetherWithMatchingTransforms()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var character = new AnimatedCharacter(scene, CreateSet(), new(5f, 0f, 0f));
        var body = character.Entity;
        body.Scale = new(1.2f);
        var weapon = scene.Add(Primitives.Cube());
        character.Attach(weapon, Model.GetSocket("Hand_R"), Grip);
        character.Commit();
        scene.Initialize(renderer);
        // The first frame already holds the weapon in the hand.
        AssertHeld(renderer.Batches[0].Instances[0]);

        for (var step = 1; step <= 5; step++)
        {
            character.Advance(0.07f, Grounded(new(5f, 0f, step), 5f), new(1f, 0f, step));
            scene.Draw(renderer);
            Assert.Empty(renderer.Updates);
            Assert.Empty(renderer.SkinnedUpdates);

            character.Commit();
            scene.Draw(renderer);
            var drawnBody = Assert.Single(renderer.SkinnedUpdates).Instance;
            AssertNear([character.World], [new Transform3(drawnBody.Position, drawnBody.Orientation, drawnBody.Scale).ToMatrix()]);
            AssertHeld(Assert.Single(renderer.Updates).Instance);
            renderer.Updates.Clear();
            renderer.SkinnedUpdates.Clear();
        }

        void AssertHeld(Graphics.Abstractions.ViewportMeshInstance drawn) => AssertNear([HeldPlace(character, Grip)],
            [new Transform3(drawn.Position, drawn.Orientation, drawn.Scale).ToMatrix()]);
    }

    [Fact]
    public void RestartResetsTheMotionOfBodyAndWeapon()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var character = new AnimatedCharacter(scene, CreateSet());
        character.Attach(scene.Add(Primitives.Cube()), Model.GetSocket("Hand_R"), Transform3.Identity);
        scene.Initialize(renderer);

        // A normal step is continuous motion.
        character.Advance(Step, Grounded(new(0.1f, 0f, 0f)), Vector3.UnitZ);
        character.Commit();
        scene.Draw(renderer);
        Assert.Equal([true], renderer.SkinnedUpdates.Select(static u => u.Instance.Visible));
        Assert.Equal([true], renderer.Updates.Select(static u => u.Instance.Visible));
        renderer.Updates.Clear();
        renderer.SkinnedUpdates.Clear();

        character.Restart(new(1.1f, 0f, 0f), Vector3.UnitZ);
        scene.Draw(renderer);
        Assert.Equal([false, true], renderer.SkinnedUpdates.Select(static u => u.Instance.Visible));
        Assert.Equal([false, true], renderer.Updates.Select(static u => u.Instance.Visible));
        Assert.Equal(1.1f, renderer.Updates[1].Instance.Position.X, 1e-4f);
    }

    [Fact]
    public void HitsFollowTheAnimatedHeadBeforeCommit()
    {
        var character = new AnimatedCharacter(new GameScene(), CreateSet());
        const int head = 7;
        var hitboxes = new SkeletalHitboxSet(1, [SkeletalHitVolumeDescriptor.Sphere(1, Tip, head, new(0f, 0f, 0.6f), 0.15f)]);
        character.AddLayer(fade: 0f).Loop(Model.GetClip("Aim"));
        character.Advance(0.25f, Grounded(new(10f, 0f, 0f)), Vector3.UnitZ);
        hitboxes.UpdateFromModelTransforms(character.ModelTransforms, character.World);

        // Aim bends the column 90 degrees toward +X at 0.7 m, and 5 degrees more at the tip.
        var center = Vector3.Transform(new Vector3(0f, 0f, 0.6f), character.ModelTransforms[Tip] * character.World);
        Assert.InRange(center.X, 11.25f, 11.35f);
        Assert.InRange(center.Y, 0.6f, 0.75f);
        Assert.True(Shoot(center, out var hit));
        Assert.Equal(head, hit.RegionId);
        Assert.False(Shoot(new(10f, 2f, 0f), out _), "The bind pose head must not be hit.");

        bool Shoot(Vector3 target, out SkeletalHitResult result) =>
            SkeletalHitQuery.TryRaycast(hitboxes.WorldVolumes, target + new Vector3(0f, 0f, 5f), -Vector3.UnitZ, 20f, out result);
    }

    [Fact]
    public void SolversEditThePoseBetweenAdvanceAndCommit()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var character = new AnimatedCharacter(scene, CreateSet());
        character.Attach(scene.Add(Primitives.Cube()), Model.GetSocket("Hand_R"), Transform3.Identity);
        scene.Initialize(renderer);

        character.Advance(0.1f, Grounded(speed: 1.5f), Vector3.UnitZ);
        var target = new Vector3(0.6f, 0.9f, 0.1f);
        Assert.True(Vector3.Distance(target, character.ModelTransforms[Tip].Translation) > 0.2f);
        TwoBoneIK.Solve(Model.Skeleton, character.LocalPose, character.ModelTransforms, Root, Mid, Tip, target, new(-1f, 0.5f, 0f));
        character.Commit();
        scene.Draw(renderer);
        // The tip joint rests at 1.4 m in bind space.
        Assert.True(Vector3.Distance(target, Vector3.Transform(new Vector3(0f, 1.4f, 0f), renderer.SkinnedBatches[0].Palettes[Tip])) < 1e-3f);

        character.Advance(0.1f, Grounded(speed: 1.5f), Vector3.UnitZ);
        var aimAt = new Vector3(2f, 3f, 1f);
        var solver = new AimChainSolver(Model.Skeleton, [Mid, Tip], [0.5f, 1f], iterations: 6);
        Vector3 muzzle = new(0f, 0f, SkinnedLength), breech = Vector3.Zero;
        Assert.True(AimChainSolver.AimError(character.ModelTransforms, Tip, muzzle, breech, aimAt) > 0.2f);
        var error = solver.Solve(character.LocalPose, character.ModelTransforms, Tip, muzzle, breech, aimAt, 1f);
        character.Commit();
        scene.Draw(renderer);
        Assert.InRange(error, 0f, 0.02f);
        // Commit keeps the solution.
        Assert.Equal(error, AimChainSolver.AimError(character.ModelTransforms, Tip, muzzle, breech, aimAt), 1e-3f);
        // The held entity follows the solved hand, not the animated one.
        var drawn = renderer.Updates[^1].Instance;
        AssertNear([HeldPlace(character, Transform3.Identity)], [new Transform3(drawn.Position, drawn.Orientation, drawn.Scale).ToMatrix()]);
    }

    private const float SkinnedLength = 0.7f;

    [Fact]
    public void InvalidAttachmentsAreRejected()
    {
        var scene = new GameScene();
        var character = new AnimatedCharacter(scene, CreateSet());
        var weapon = scene.Add(Primitives.Cube());
        var hand = Model.GetSocket("Hand_R");
        Assert.Throws<ArgumentException>(() => character.Attach(default, hand, Transform3.Identity));
        Assert.Throws<ArgumentException>(() => character.Attach(character.Entity, hand, Transform3.Identity));
        Assert.Throws<ArgumentException>(() => character.Attach(new GameScene().Add(Primitives.Cube()), hand, Transform3.Identity));
        Assert.Throws<ArgumentException>(() => character.Attach(weapon, AssetSocketBinding.Missing("Hand_L"), Transform3.Identity));
        Assert.Throws<ArgumentException>(() => character.Attach(weapon, hand with { ParentJointIndex = 3 }, Transform3.Identity));
        // A default grip has no scale or orientation.
        Assert.Throws<ArgumentOutOfRangeException>(() => character.Attach(weapon, hand, default));
        Assert.Throws<ArgumentException>(() => character.Attach(weapon, hand, new(Vector3.Zero, default, Vector3.One)));
        Assert.Equal(Vector3.Zero, weapon.Position);

        var body = character.Entity;
        body.Scale = new(1f, 1.5f, 1f);
        // Without attachments any scale is fine.
        character.Commit();
        Assert.Contains("uniform scale", Assert.Throws<InvalidOperationException>(
            () => character.Attach(weapon, hand, Transform3.Identity)).Message, StringComparison.Ordinal);
        body.Scale = new(1.5f);
        character.Attach(weapon, hand, Transform3.Identity);
        body.Scale = new(1.5f, 1.5f, 1f);
        Assert.Contains("uniform scale", Assert.Throws<InvalidOperationException>(character.Commit).Message, StringComparison.Ordinal);
        body.Scale = Vector3.One;
        character.Commit();
        Assert.Throws<ArgumentException>(() => character.Attach(weapon, hand, Transform3.Identity));
    }

    [Fact]
    public void ACharacterCreatedWhileDrawingCanPickUpAndLoseAWeapon()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        scene.Initialize(renderer);
        var model = SkinnedModelAssetTests.LoadColumn();
        var character = new AnimatedCharacter(scene, new CharacterAnimationSet(model, CreateLocomotion(model)), new(2, 0, 0));
        var weapon = scene.Add(Primitives.Cube());
        character.Attach(weapon, model.GetSocket("Hand_R"), Transform3.Identity);
        scene.Draw(renderer);
        Assert.Equal(new Vector3(2, 0, 0), Assert.Single(renderer.SkinnedBatches).Instances[0].Position);
        Assert.Equal(weapon.Position, Assert.Single(renderer.Visible).Position);

        scene.Remove(weapon);
        character.Commit();
        character.Restart(new(3, 0, 0), Vector3.UnitZ);
        var body = character.Entity;
        // Without attachments any scale is fine again.
        body.Scale = new(1f, 1.5f, 1f);
        character.Commit();
        scene.Draw(renderer);
        Assert.Empty(renderer.Visible);
        Assert.Equal(new Vector3(3, 0, 0), renderer.SkinnedBatches[0].Instances[0].Position);

        scene.Remove(body);
        Assert.Throws<InvalidOperationException>(character.Commit);
    }
}
