using Smoke.Animation;
using Smoke.Assets;
using Smoke.Characters;
using Smoke.Hosting;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class AnimatedCharacterTests
{
    /// <summary>A new version of the clip that plays at another speed.</summary>
    private static AnimationClip Retimed(AnimationClip clip, float factor) => new(clip.Name, clip.JointCount,
        [.. clip.Tracks.ToArray().Select(track => new AnimationTrack(track.Joint, track.Path, track.Interpolation,
            [.. track.Times.ToArray().Select(time => time * factor)], track.Values.ToArray()))]);

    private static SkinnedModelAsset WithClips(SkinnedModelAsset model, params AnimationClip[] clips) =>
        new(model.Mesh, model.Skeleton, model.Images.Span, model.Textures.Span, clips, model.Sockets);

    private static CharacterAnimationSet ActionSet(SkinnedModelAsset model, params AnimationMarker<int>[] markers) =>
        new(model, CreateLocomotion(model), null, [new(model.GetClip("Aim"), 0f, 0f, Markers: markers)]);

    [Fact]
    public void AReloadedCharacterKeepsItsActionWeaponAndBatch()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var set = ActionSet(Model, new AnimationMarker<int>(0.35f, 1), new AnimationMarker<int>(0.9f, 2));
        var characters = Enumerable.Range(0, 3).Select(i => new AnimatedCharacter(scene, set, new(i, 0f, 0f),
            animator: new CharacterAnimator(1, 0, 0))).ToArray();
        var character = characters[1];
        var weapon = scene.Add(Primitives.Cube());
        character.Attach(weapon, Model.GetSocket("Hand_R"), Grip);
        scene.Initialize(renderer);
        character.Animator.SetFloat(0, 7f);
        character.Animator.PlayAction(0);
        for (var i = 0; i < 4; i++)
            character.Advance(0.05f, Grounded(new(5f, 0f, 0f)), Vector3.UnitX);
        character.Commit();
        scene.Draw(renderer);
        Assert.Equal([1], character.Events.ToArray());
        var entity = character.Entity;
        var held = weapon.Position;

        // The whole file again, so that every object is new.
        var reloaded = ActionSet(SkinnedModelAssetTests.LoadColumn(), new AnimationMarker<int>(0.35f, 1), new AnimationMarker<int>(0.9f, 2));
        foreach (var each in characters)
            each.ReplaceAnimationSet(reloaded);

        Assert.Same(reloaded, character.AnimationSet);
        Assert.Equal((entity, new Vector3(5f, 0f, 0f), 7f, 0), (character.Entity, entity.Position, character.Animator.GetFloat(0), character.Animator.ActionClip));
        Assert.True(Vector3.Distance(held, weapon.Position) < 1e-4f);
        Assert.Equal(2, renderer.SkinnedBatches.Count);
        Assert.Equal([101], renderer.Removed);
        Assert.Equal(3, renderer.SkinnedBatches[1].Instances.Length);

        character.Advance(0.05f, Grounded(new(5f, 0f, 0f)), Vector3.UnitX);
        Assert.Empty(character.Events.ToArray());
        AssertPose(Sample("Aim", 0.25f), character.LocalPose);
        character.Commit();
        AssertNear([HeldPlace(character, Grip)], [Matrix4x4.CreateScale(weapon.Scale) * Matrix4x4.CreateFromQuaternion(weapon.Orientation) *
            Matrix4x4.CreateTranslation(weapon.Position)]);
        scene.Draw(renderer);
        AssertNear(Column.SamplePalette("Aim", 0.25f), renderer.SkinnedBatches[1].Palette(1));
        character.Advance(1f, Grounded(new(5f, 0f, 0f)), Vector3.UnitX);
        Assert.Equal([2], character.Events.ToArray());
    }

    [Theory]
    [InlineData(4f)]
    [InlineData(0.2f)]
    public void EachMarkerIsReportedOnceAcrossReloads(float factor)
    {
        var character = new AnimatedCharacter(new GameScene(), ActionSet(Model,
            new AnimationMarker<int>(0.2f, 1), new AnimationMarker<int>(0.3f, 1), new AnimationMarker<int>(0.9f, 3)));
        character.Animator.PlayAction(0);
        var events = new List<int>();
        Step(0.25f);
        Assert.Equal([1, 1], events);

        // The reported ones moved ahead, there is a third of them, and another was added behind the current time.
        var model = WithClips(Model, [.. Model.Clips.ToArray().Select(clip => clip.Name == "Aim" ? Retimed(clip, factor) : clip)]);
        for (var reload = 0; reload < 2; reload++)
        {
            character.ReplaceAnimationSet(ActionSet(model, new AnimationMarker<int>(0.01f, 4), new AnimationMarker<int>(0.6f, 1),
                new AnimationMarker<int>(0.7f, 1), new AnimationMarker<int>(0.8f, 1), new AnimationMarker<int>(1f, 3)));
            Step(0.01f);
        }
        while (character.Animator.ActionClip >= 0)
            Step(0.01f);
        Assert.Equal([1, 1, 4, 1, 3], events);

        // The next action reports all of its markers.
        events.Clear();
        character.Animator.PlayAction(0);
        Step(10f);
        Assert.Equal([4, 1, 1, 1, 3], events);

        void Step(float seconds)
        {
            character.Advance(seconds, Grounded(), Vector3.UnitZ);
            events.AddRange(character.Events);
        }
    }

    [Fact]
    public void AnActionThatTheNewSetLacksIsCanceled()
    {
        var character = new AnimatedCharacter(new GameScene(), ActionSet(Model));
        character.Animator.PlayAction(0);
        character.Advance(0.1f, Grounded(), Vector3.UnitZ);
        character.ReplaceAnimationSet(CreateSet());
        character.Advance(0.1f, Grounded(), Vector3.UnitZ);
        Assert.Equal(-1, character.Animator.ActionClip);
    }

    [Fact]
    public void LayersContinueWithTheClipOfTheSameName()
    {
        var character = new AnimatedCharacter(new GameScene(), CreateSet());
        var kept = character.AddLayer(BoneMask.FromSubtree(Model.Skeleton, Tip), fade: 0f);
        var removed = character.AddLayer(BoneMask.FromSubtree(Model.Skeleton, Tip), fade: 0f);
        var added = character.AddLayer(fade: 0f, isAdditive: true);
        kept.Loop(Model.GetClip("Run"));
        removed.Loop(Model.GetClip("Aim"));
        added.Loop(Model.GetClip("Idle"));
        character.Advance(0.2f, Grounded(speed: 1.5f), Vector3.UnitZ);

        var model = WithClips(Model, [.. Model.Clips.ToArray().Where(static clip => clip.Name != "Aim")
            .Select(static clip => clip.Name == "Run" ? Retimed(clip, 2f) : clip)]);
        character.ReplaceAnimationSet(new(model, CreateLocomotion(model)));

        Assert.Same(model.GetClip("Run"), kept.Clip);
        Assert.Equal((0.2f, true), (kept.Time, kept.IsPlaying));
        Assert.Equal((null, false), (removed.Clip, removed.IsPlaying));
        added.Stop();
        character.Advance(0.2f, Grounded(speed: 1.5f), Vector3.UnitZ);
        // Twice as long, so the same pose comes at twice the time.
        var (walk, run) = (Sample("Walk", 0.4f), Sample("Run", 0.2f));
        AssertPose([run[Tip], walk[Root], walk[Mid]], character.LocalPose);
        Assert.Throws<ArgumentException>(() => kept.Play(Model.GetClip("Aim")));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("parent")]
    [InlineData("count")]
    [InlineData("socket")]
    [InlineData("upload")]
    public void AnIncompatibleModelIsRefusedAndNothingChanges(string difference)
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var set = CreateSet();
        var character = new AnimatedCharacter(scene, set);
        var weapon = scene.Add(Primitives.Cube());
        character.Attach(weapon, Model.GetSocket("Hand_R"), Grip);
        scene.Initialize(renderer);
        var layer = character.AddLayer();
        layer.Loop(Model.GetClip("Run"));
        character.Advance(0.1f, Grounded(), Vector3.UnitZ);

        var old = Model.Skeleton;
        var skeleton = difference switch
        {
            "name" => new Skeleton(["Tip", "Root", "Middle"], old.Parents, old.RestPose, old.InverseBindMatrices),
            "parent" => new Skeleton(old.Names, [1, -1, 1], old.RestPose, old.InverseBindMatrices),
            "count" => new Skeleton(["Tip"], [-1], old.RestPose[..1], old.InverseBindMatrices[..1]),
            _ => old
        };
        var mesh = SkinnedModelAssetTests.LoadColumn().Mesh;
        if (difference == "count")
            mesh = new(mesh.Mesh, [.. mesh.Weights.ToArray().Select(static weight => new Graphics.Abstractions.MeshSkinWeights(0, 0, 0, 0, 1f, 0f, 0f, 0f))], 1);
        AnimationClip[] clips = difference is "socket" or "upload"
            ? Model.Clips.ToArray()
            : [new("Still", skeleton.JointCount, [new(0, AnimationPath.Translation, AnimationInterpolation.Linear, [0f, 1f], [default, default])])];
        var model = new SkinnedModelAsset(mesh, skeleton, [], [], clips, difference == "socket" ? [] : Model.Sockets);
        var replacement = new CharacterAnimationSet(model, new LocomotionBlend(skeleton, [new(clips[0], 0f)], 1.5f, 0f));

        renderer.FailPalettes = difference == "upload";
        var error = Assert.ThrowsAny<Exception>(() => character.ReplaceAnimationSet(replacement));
        renderer.FailPalettes = false;
        Assert.Contains(difference switch
        {
            "name" => "joint 2 is 'Middle' instead of 'Mid'",
            "parent" => "joint 'Tip' has another parent",
            "count" => "1 joints instead of 3",
            "socket" => "Hand_R",
            _ => "Palette submission failed"
        }, error.Message, StringComparison.Ordinal);

        Assert.Same(set, character.AnimationSet);
        Assert.Same(Model.GetClip("Run"), layer.Clip);
        character.Advance(0.1f, Grounded(), Vector3.UnitZ);
        character.Commit();
        scene.Draw(renderer);
        Assert.DoesNotContain(101, renderer.Removed);
    }

    [Fact]
    public void NewClipsAloneKeepTheMeshOnTheRenderer()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var character = new AnimatedCharacter(scene, CreateSet());
        scene.Initialize(renderer);

        var model = WithClips(Model, [.. Model.Clips.ToArray().Select(static clip => Retimed(clip, 2f))]);
        character.ReplaceAnimationSet(new(model, CreateLocomotion(model)));
        Assert.Single(renderer.SkinnedBatches);

        // A clip that reaches farther needs larger culling bounds.
        var wide = new SkinnedModelAsset(Model.Mesh, Model.Skeleton, Model.Images.Span, Model.Textures.Span, Model.Clips, Model.Sockets, boundsMargin: 3f);
        character.ReplaceAnimationSet(new(wide, CreateLocomotion(wide)));
        Assert.Equal(wide.AnimatedBounds.Max, renderer.SkinnedBatches[1].BoundsMax);
        Assert.Equal([101], renderer.Removed);
    }
}
