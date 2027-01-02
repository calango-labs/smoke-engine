using Smoke.Animation;
using Smoke.Assets;
using Smoke.Characters;
using Smoke.Hosting;
using Smoke.Mathematics;
using Smoke.Physics;
using Smoke.Platform.Tests.VisualTesting;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class AnimatedCharacterTests
{
    private const float Step = 1f / 60f;
    private const int Tip = 0, Root = 1, Mid = 2;

    private static readonly SkinnedColumnFixture Column = SkinnedColumnFixture.Create();
    private static readonly SkinnedModelAsset Model = SkinnedModelAssetTests.LoadColumn();

    /// <summary>Idle at 0 m/s, Walk at 1.5 m/s and Run at 5 m/s, following the speed without delay.</summary>
    internal static LocomotionBlend CreateLocomotion(SkinnedModelAsset model) => new(model.Skeleton,
        [new(model.GetClip("Idle"), 0f), new(model.GetClip("Walk"), 1.5f), new(model.GetClip("Run"), 3f)], 1.5f, 0f);

    private static CharacterAnimationSet CreateSet(AnimationClip? airborne = null, params ReadOnlySpan<CharacterAction> actions) =>
        new(Model, CreateLocomotion(Model), airborne, actions);

    private static CharacterState Grounded(Vector3 position = default, float speed = 0f) => new(position, new(0f, 0f, speed), true, Vector3.UnitY);
    private static CharacterState Airborne(Vector3 position = default) => new(position, new(0f, -1f, 0f), false, Vector3.UnitY);

    private static JointTransform[] Sample(string clip, float time)
    {
        var pose = Model.Skeleton.RestPose.ToArray();
        Model.GetClip(clip).Sample(time, pose);
        return pose;
    }

    private static float Angle(in JointTransform a, in JointTransform b) =>
        2f * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(a.Rotation, b.Rotation)), 0f, 1f));

    private static void AssertPose(ReadOnlySpan<JointTransform> expected, ReadOnlySpan<JointTransform> actual)
    {
        for (var joint = 0; joint < expected.Length; joint++)
            Assert.True(Angle(expected[joint], actual[joint]) < 2e-3f, $"Joint {joint}: expected {expected[joint]}, got {actual[joint]}");
    }

    private static void AssertNear(ReadOnlySpan<Matrix4x4> expected, ReadOnlySpan<Matrix4x4> actual, float tolerance = 1e-4f)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
            for (var row = 0; row < 4; row++)
                for (var column = 0; column < 4; column++)
                    Assert.True(MathF.Abs(expected[i][row, column] - actual[i][row, column]) < tolerance,
                        $"Matrix {i} [{row},{column}]: expected {expected[i][row, column]}, got {actual[i][row, column]}");
    }

    [Fact]
    public void NineCharactersShareOneBatchAndKeepTheirOwnPoses()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var set = CreateSet();
        var characters = Enumerable.Range(0, 9).Select(i => new AnimatedCharacter(scene, set, new(i, 0f, 0f))).ToArray();
        scene.Initialize(renderer);

        var batch = Assert.Single(renderer.SkinnedBatches);
        Assert.Equal(9, batch.Instances.Length);
        Assert.Equal(new Vector3(7f, 0f, 0f), batch.Instances[7].Position);
        Assert.Equal(Model.AnimatedBounds.Max, batch.BoundsMax);
        Assert.Empty(renderer.Batches);

        var before = batch.Palettes.ToArray();
        for (var i = 0; i < 20; i++)
            characters[4].Advance(Step, Grounded(new(4f, 0f, 1f), speed: 5f), Vector3.UnitZ);
        characters[4].Commit();
        scene.Draw(renderer);

        Assert.Equal(2, batch.PaletteSubmissions);
        Assert.Equal(4, Assert.Single(renderer.SkinnedUpdates).Index);
        AssertNear(Column.SamplePalette("Run", 20 * Step), batch.Palette(4));
        for (var i = 0; i < 9; i++)
            if (i != 4)
                Assert.True(before.AsSpan(i * 3, 3).SequenceEqual(batch.Palette(i)), $"Character {i} changed.");
        Assert.False(before.AsSpan(4 * 3, 3).SequenceEqual(batch.Palette(4)));

        // Nothing changed since, so nothing is submitted.
        scene.Draw(renderer);
        Assert.Equal(2, batch.PaletteSubmissions);
    }

    [Fact]
    public void TheFirstFrameShowsTheLocomotionPoseWithoutAnyStep()
    {
        // Walk starts with a 35 degree bend, unlike the bind pose that an unwritten palette would show.
        var set = new CharacterAnimationSet(Model, new LocomotionBlend(Model.Skeleton, [new(Model.GetClip("Walk"), 1.5f)], 1.5f, 0f));
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var character = new AnimatedCharacter(scene, set, new(2f, 0f, 0f));
        scene.Initialize(renderer);

        var expected = Column.SamplePalette("Walk", 0f);
        AssertNear(expected, renderer.SkinnedBatches[0].Palettes);
        Assert.NotEqual(Matrix4x4.Identity, expected[Mid]);
        Assert.Equal(new Vector3(2f, 0f, 0f), renderer.SkinnedBatches[0].Instances[0].Position);
        AssertPose(Sample("Walk", 0f), character.LocalPose);
        Assert.Equal(new Vector3(2f, 0f, 0f), character.World.Translation);
    }

    [Theory]
    [InlineData(0f, "Idle", 1f)]
    [InlineData(1.5f, "Walk", 1f)]
    [InlineData(5f, "Run", 1f)]
    [InlineData(3f, "Walk", 2f)]
    public void SpeedSelectsTheLocomotionClip(float speed, string clip, float scale)
    {
        var character = new AnimatedCharacter(new GameScene(), CreateSet());
        var entity = character.Entity;
        entity.Scale = new(scale);
        for (var i = 0; i < 17; i++)
            character.Advance(Step, Grounded(speed: speed), Vector3.UnitZ);
        AssertPose(Sample(clip, 17 * Step), character.LocalPose);
        // A vertical speed is not a walking speed.
        var falling = new CharacterState(default, new(0f, -9f, speed), true, Vector3.UnitY);
        character.Advance(0f, falling, Vector3.UnitZ);
        AssertPose(Sample(clip, 17 * Step), character.LocalPose);
    }

    [Fact]
    public void AirborneFadesInAndOut()
    {
        var character = new AnimatedCharacter(new GameScene(), CreateSet(Model.GetClip("Aim")));
        var idle = character.LocalPose.ToArray();
        character.Advance(0.06f, Airborne(), Vector3.UnitZ);
        var half = Angle(idle[Mid], character.LocalPose[Mid]);
        Assert.InRange(half, 0.6f, 0.9f);
        character.Advance(0.06f, Airborne(), Vector3.UnitZ);
        // The airborne clock started at takeoff.
        AssertPose(Sample("Aim", 0.06f), character.LocalPose);
        character.Advance(0.06f, Grounded(), Vector3.UnitZ);
        Assert.InRange(Angle(idle[Mid], character.LocalPose[Mid]), 0.6f, 0.95f);
        character.Advance(0.06f, Grounded(), Vector3.UnitZ);
        AssertPose(Sample("Idle", 0.24f), character.LocalPose);
    }

    [Fact]
    public void ALoopingLayerMovesOnlyTheMaskedJointsAndKeepsItsTime()
    {
        var character = new AnimatedCharacter(new GameScene(), CreateSet());
        var layer = character.AddLayer(BoneMask.FromSubtree(Model.Skeleton, Tip), fade: 0f);
        for (var i = 0; i < 12; i++)
        {
            layer.Loop(Model.GetClip("Run"));
            character.Advance(Step, Grounded(speed: 1.5f), Vector3.UnitZ);
        }
        var walk = Sample("Walk", 12 * Step);
        var run = Sample("Run", 12 * Step);
        Assert.True(Angle(walk[Tip], run[Tip]) > 0.1f);
        AssertPose([run[Tip], walk[Root], walk[Mid]], character.LocalPose);

        layer.Weight = 0f;
        character.Advance(0f, Grounded(speed: 1.5f), Vector3.UnitZ);
        AssertPose(walk, character.LocalPose);
        layer.Weight = 1f;
        character.Advance(0f, Grounded(speed: 1.5f), Vector3.UnitZ);
        AssertPose([run[Tip], walk[Root], walk[Mid]], character.LocalPose);
        layer.Stop();
        character.Advance(0f, Grounded(speed: 1.5f), Vector3.UnitZ);
        AssertPose(walk, character.LocalPose);
    }

    [Fact]
    public void ActionsBlendOverTheLocomotionAndReportEachMarkerOnce()
    {
        AnimationMarker<int>[] markers = [new(0f, 10), new(0.5f, 20), new(0.55f, 21), new(1f, 30)];
        var set = CreateSet(null, new(Model.GetClip("Walk")), new CharacterAction(Model.GetClip("Aim"), 0.1f, 0.1f, Markers: markers));
        // The set keeps its own copy.
        markers[1] = new(0.5f, 99);
        var character = new AnimatedCharacter(new GameScene(), set);
        character.Animator.PlayAction(1);

        var events = new List<(int Frame, int Id)>();
        for (var frame = 1; frame <= 15; frame++)
        {
            character.Advance(0.05f, Grounded(), Vector3.UnitZ);
            foreach (var id in character.Events)
                events.Add((frame, id));
            if (frame == 1)
                Assert.InRange(Angle(Model.Skeleton.RestPose[Mid], character.LocalPose[Mid]), 0.5f, 1f);
            if (frame == 4)
                AssertPose(Sample("Aim", 0.2f), character.LocalPose);
        }
        // Aim lasts 0.5 s. The markers at 0.5 and 0.55 fall in steps five and six.
        Assert.Equal([(1, 10), (5, 20), (6, 21), (10, 30)], events);
        Assert.Equal(-1, character.Animator.ActionClip);
        AssertPose(Sample("Idle", 0.75f), character.LocalPose);

        // One long step reports all of them.
        character.Animator.PlayAction(1);
        character.Advance(1f, Grounded(), Vector3.UnitZ);
        Assert.Equal([10, 20, 21, 30], character.Events.ToArray());

        character.Animator.PlayAction(2);
        Assert.Contains("action 2, but the set has 2", Assert.Throws<InvalidOperationException>(
            () => character.Advance(Step, Grounded(), Vector3.UnitZ)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMaskedActionLeavesTheOtherJointsWalking()
    {
        var set = CreateSet(null, new CharacterAction(Model.GetClip("Run"), 0f, 0f, BoneMask.FromSubtree(Model.Skeleton, Tip)));
        var character = new AnimatedCharacter(new GameScene(), set);
        character.Animator.PlayAction(0);
        character.Advance(0.2f, Grounded(speed: 1.5f), Vector3.UnitZ);

        var walk = Sample("Walk", 0.2f);
        var run = Sample("Run", 0.2f);
        Assert.True(Angle(walk[Tip], run[Tip]) > 0.1f);
        Assert.True(Angle(walk[Mid], run[Mid]) > 0.1f);
        AssertPose([run[Tip], walk[Root], walk[Mid]], character.LocalPose);
    }

    [Fact]
    public void OnlyCommitChangesWhatIsDrawn()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var character = new AnimatedCharacter(scene, CreateSet());
        scene.Initialize(renderer);
        var batch = renderer.SkinnedBatches[0];

        // Without a Commit the entity keeps its place and pose, while the pose to edit and World are already new.
        character.Advance(0.1f, Grounded(new(1f, 0f, 0f), 5f), Vector3.UnitX);
        scene.Draw(renderer);
        Assert.Empty(renderer.SkinnedUpdates);
        Assert.Equal(1, batch.PaletteSubmissions);
        Assert.Equal(Vector3.Zero, character.Entity.Position);
        Assert.Equal(new Vector3(1f, 0f, 0f), character.World.Translation);
        AssertPose(Sample("Run", 0.1f), character.LocalPose);

        // A second Advance replaces the first pose, including edits. Both steps move the clock.
        character.LocalPose[Tip] = JointTransform.Identity;
        character.Advance(0.1f, Grounded(new(2f, 0f, 0f), 5f), Vector3.UnitX);
        character.Commit();
        scene.Draw(renderer);
        AssertNear(Column.SamplePalette("Run", 0.2f), batch.Palettes);
        var drawn = Assert.Single(renderer.SkinnedUpdates).Instance;
        Assert.Equal(new Vector3(2f, 0f, 0f), drawn.Position);
        Assert.True(Vector3.Distance(Vector3.UnitX, Vector3.Transform(Vector3.UnitZ, drawn.Orientation)) < 1e-5f);

        // Repeating Commit changes nothing. It also discards an edit made only to the model transforms.
        character.ModelTransforms[Tip] = Matrix4x4.Identity;
        character.Commit();
        scene.Draw(renderer);
        AssertNear(Column.SamplePalette("Run", 0.2f), batch.Palettes);
        Assert.Single(renderer.SkinnedUpdates);

        // A later edit of the local pose is drawn by another Commit, and Commit owns the entity's place.
        character.LocalPose[Mid] = character.LocalPose[Mid] with { Rotation = Quaternion.Identity };
        var entity = character.Entity;
        entity.Position = new(50f, 0f, 0f);
        character.Commit();
        scene.Draw(renderer);
        Assert.Equal(new Vector3(2f, 0f, 0f), character.Entity.Position);
        var local = Sample("Run", 0.2f);
        local[Mid] = local[Mid] with { Rotation = Quaternion.Identity };
        var expected = new Matrix4x4[3];
        SkeletonPose.EvaluatePalette(Model.Skeleton, local, new Matrix4x4[3], expected);
        AssertNear(expected, batch.Palettes);
    }

    [Fact]
    public void FacingUsesTheHorizontalDirectionAndKeepsTheLastOne()
    {
        var character = new AnimatedCharacter(new GameScene(), CreateSet());
        character.Advance(Step, Grounded(), new(-3f, 8f, 0f));
        AssertFaces(-Vector3.UnitX);
        character.Advance(Step, Grounded(), Vector3.UnitY);
        character.Advance(Step, Grounded(), Vector3.Zero);
        AssertFaces(-Vector3.UnitX);

        void AssertFaces(Vector3 direction) =>
            Assert.True(Vector3.Distance(direction, Vector3.TransformNormal(Vector3.UnitZ, character.World)) < 1e-5f);
    }

    [Fact]
    public void RestartReturnsToTheInitialPoseWithoutMotion()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var set = CreateSet(Model.GetClip("Aim"), new CharacterAction(Model.GetClip("Walk"), Markers: new AnimationMarker<int>[] { new(0f, 1) }));
        var character = new AnimatedCharacter(scene, set);
        scene.Initialize(renderer);
        var layer = character.AddLayer();
        layer.Loop(Model.GetClip("Run"));
        character.Animator.PlayAction(0);
        character.Advance(0.1f, Airborne(), Vector3.UnitZ);
        character.Commit();
        scene.Draw(renderer);
        Assert.Equal([1], character.Events.ToArray());
        renderer.SkinnedUpdates.Clear();

        character.Restart(new(1f, 0f, 0f), Vector3.UnitX);
        scene.Draw(renderer);

        Assert.Equal([(false, 1f), (true, 1f)], renderer.SkinnedUpdates.Select(static u => (u.Instance.Visible, u.Instance.Position.X)));
        AssertNear(Column.SamplePalette("Idle", 0f), renderer.SkinnedBatches[0].Palettes);
        Assert.Equal(-1, character.Animator.ActionClip);
        Assert.Null(layer.Clip);
        Assert.True(character.Events.IsEmpty);
        character.Advance(0.3f, Grounded(new(1f, 0f, 0f)), Vector3.Zero);
        AssertPose(Sample("Idle", 0.3f), character.LocalPose);
        Assert.True(Vector3.Distance(Vector3.UnitX, Vector3.TransformNormal(Vector3.UnitZ, character.World)) < 1e-5f);
    }

    [Fact]
    public void NoPoseLeaksFromOneStepIntoTheNext()
    {
        var tip = BoneMask.FromSubtree(Model.Skeleton, Tip);
        var set = CreateSet(Model.GetClip("Aim"), new(Model.GetClip("Run"), 0.05f, 0.05f, tip), new CharacterAction(Model.GetClip("Aim"), 0.05f, 0.05f));
        var used = new AnimatedCharacter(new GameScene(), set);
        var clean = new AnimatedCharacter(new GameScene(), set);
        // Masked, whole body, then masked again. The third starts while the second still plays.
        (int Frame, int Action)[] plays = [(5, 0), (50, 1), (60, 0), (110, 1)];
        for (var frame = 0; frame < 160; frame++)
        {
            foreach (var (at, action) in plays)
            {
                if (at != frame)
                    continue;
                used.Animator.PlayAction(action);
                clean.Animator.PlayAction(action);
            }
            // Whatever the game or an earlier layer left in the pose must not reach the next step.
            used.LocalPose.Fill(new(new(9f, 9f, 9f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 2f), new(3f)));
            used.ModelTransforms.Fill(default);
            var state = frame is > 80 and < 95 ? Airborne() : Grounded(speed: frame % 40 * 0.1f);
            used.Advance(Step, state, Vector3.UnitZ);
            clean.Advance(Step, state, Vector3.UnitZ);
            Assert.True(clean.LocalPose.SequenceEqual(used.LocalPose), $"Frame {frame}");
            Assert.True(clean.ModelTransforms.SequenceEqual(used.ModelTransforms), $"Frame {frame}");
        }
    }

    [Fact]
    public void RestartNeitherRepeatsNorAddsMarkers()
    {
        AnimationMarker<int>[] markers = [new(0f, 1), new(0.5f, 2), new(1f, 3)];
        var character = new AnimatedCharacter(new GameScene(), CreateSet(null, new CharacterAction(Model.GetClip("Aim"), Markers: markers)));
        character.Animator.PlayAction(0);
        Assert.Equal([1, 2], Play(18));
        character.Restart(default, Vector3.UnitZ);
        Assert.True(character.Events.IsEmpty);
        // The interrupted action reports nothing more.
        Assert.Empty(Play(60));
        // Playing it again reports every marker once, also right after another restart.
        for (var round = 0; round < 3; round++)
        {
            character.Restart(default, Vector3.UnitZ);
            character.Animator.PlayAction(0);
            Assert.Equal([1, 2, 3], Play(60));
        }

        List<int> Play(int steps)
        {
            var events = new List<int>();
            for (var i = 0; i < steps; i++)
            {
                character.Advance(Step, Grounded(), Vector3.UnitZ);
                events.AddRange(character.Events);
            }
            return events;
        }
    }

    [Fact]
    public void CommitWhileLoadingReachesTheFirstFrame()
    {
        // Load may pose a character and add others afterwards, which moves the palette storage.
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var set = CreateSet();
        var first = new AnimatedCharacter(scene, set);
        first.Advance(0.2f, Grounded(new(3f, 0f, 0f), 5f), Vector3.UnitZ);
        first.Commit();
        for (var i = 0; i < 40; i++)
            _ = new AnimatedCharacter(scene, set);
        first.Commit();
        scene.Initialize(renderer);

        AssertNear(Column.SamplePalette("Run", 0.2f), renderer.SkinnedBatches[0].Palette(0));
        AssertNear(Column.SamplePalette("Idle", 0f), renderer.SkinnedBatches[0].Palette(40));
        Assert.Equal(3f, renderer.SkinnedBatches[0].Instances[0].Position.X);
        scene.Draw(renderer);
        Assert.Equal(1, renderer.SkinnedBatches[0].PaletteSubmissions);
    }

    [Fact]
    public void ForeignClipsMasksAndSkeletonsAreRejected()
    {
        var other = SkinnedModelAssetTests.LoadColumn();
        var locomotion = CreateLocomotion(Model);
        AssertForeign("another skeleton", () => _ = new CharacterAnimationSet(Model, CreateLocomotion(other)));
        AssertForeign("'Aim' is not part of model", () => _ = new CharacterAnimationSet(Model, locomotion, other.GetClip("Aim")));
        AssertForeign("'Walk' is not part of model", () => _ = new CharacterAnimationSet(Model, locomotion, null, [new(other.GetClip("Walk"))]));
        // The clip would leave the culling bounds even though its skeleton is right.
        AssertForeign("'Run' is not part of model", () => _ = new CharacterAnimationSet(Model,
            new LocomotionBlend(Model.Skeleton, [new(other.GetClip("Run"), 3f)], 1f, 0f)));
        var mask = new BoneMask([1f, 1f, 1f, 1f]);
        AssertForeign("mask covers 4 joints", () => _ = new CharacterAnimationSet(Model, locomotion, null, [new(Model.GetClip("Aim"), Mask: mask)]));
        Assert.Throws<ArgumentNullException>(() => new CharacterAnimationSet(Model, locomotion, null, [default]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CharacterAnimationSet(Model, locomotion, null,
            [new(Model.GetClip("Aim"), Markers: new AnimationMarker<int>[] { new(1.5f, 1) })]));

        var scene = new GameScene();
        var character = new AnimatedCharacter(scene, CreateSet());
        AssertForeign("'Aim' is not part of model", () => character.AddLayer().Loop(other.GetClip("Aim")));
        AssertForeign("mask covers 4 joints", () => character.AddLayer(mask));
        Assert.Throws<ArgumentOutOfRangeException>(() => character.AddLayer(fade: -1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => character.AddLayer().Weight = 2f);
        Assert.Throws<ArgumentOutOfRangeException>(() => character.Advance(-1f, Grounded(), Vector3.UnitZ));
        Assert.Throws<ArgumentOutOfRangeException>(() => character.Advance(Step, Grounded(new(float.NaN)), Vector3.UnitZ));
        scene.Seal();
        Assert.Throws<InvalidOperationException>(() => new AnimatedCharacter(scene, CreateSet()));

        static void AssertForeign(string expected, Action action) =>
            Assert.Contains(expected, Assert.Throws<ArgumentException>(action).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NineCharactersAllocateNothingPerStep()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var set = CreateSet(Model.GetClip("Aim"), new CharacterAction(Model.GetClip("Walk"), Markers: new AnimationMarker<int>[] { new(0.5f, 1) }));
        var mask = BoneMask.FromSubtree(Model.Skeleton, Tip);
        var overlay = Model.GetClip("Run");
        var characters = Enumerable.Range(0, 9).Select(_ => new AnimatedCharacter(scene, set)).ToArray();
        var overlays = Array.ConvertAll(characters, character => character.AddLayer(mask));
        foreach (var character in characters)
            character.Attach(scene.Add(Primitives.Cube()), Model.GetSocket("Hand_R"), Transform3.Identity);
        var aim = new AimChainSolver(Model.Skeleton, [Mid], [1f]);
        scene.Initialize(renderer);
        renderer.SkinnedUpdates.EnsureCapacity(64);
        renderer.Updates.EnsureCapacity(64);
        var events = 0;
        for (var i = 0; i < 200; i++)
            Run(i);

        events = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 2000; i++)
            Run(i);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        // The workload really played actions, one second each.
        Assert.InRange(events, 9 * 15, 9 * 24);

        void Run(int step)
        {
            for (var i = 0; i < characters.Length; i++)
            {
                var character = characters[i];
                if (step % 90 == 0)
                    character.Animator.PlayAction(0);
                overlays[i].Loop(overlay);
                overlays[i].Weight = (step % 60) / 60f;
                var position = new Vector3(i, 0f, step * 0.01f);
                character.Advance(Step, (step / 30 & 1) == 0 ? Grounded(position, i) : Airborne(position), new(MathF.Sin(step), 0f, 1f));
                events += character.Events.Length;
                TwoBoneIK.Solve(Model.Skeleton, character.LocalPose, character.ModelTransforms, Root, Mid, Tip,
                    new(0.5f, 1f, 0f), new(0f, 0.7f, 1f), 0.5f);
                aim.Solve(character.LocalPose, character.ModelTransforms, Tip, new(0f, 0f, 0.7f), Vector3.Zero, new(0f, 1f, 9f), 0.5f);
                character.Commit();
            }
            if (step % 250 == 249)
                characters[0].Restart(default, Vector3.UnitZ);
            scene.Draw(renderer);
            renderer.SkinnedUpdates.Clear();
            renderer.Updates.Clear();
        }
    }
}
