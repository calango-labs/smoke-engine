using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Platform.Tests.VisualTesting;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

/// <summary>Replacing the visual of living entities in a <see cref="GameScene"/>.</summary>
public sealed class GameSceneReplacementTests
{
    private static readonly RgbaTextureImage Pixel = new(1, 1, new byte[] { 255, 255, 255, 255 });
    private static readonly SkinnedColumnFixture Column = SkinnedColumnFixture.Create();
    private static readonly SkinnedVisual Skinned = new(Column.Mesh, Column.AnimatedMin, Column.AnimatedMax);

    private static MeshVisual Plain(int segments = 8) => new(PrimitiveMeshBuilder.CreateSphere(segments, 6));

    private static MeshVisual Textured(int segments = 8) =>
        new(PrimitiveMeshBuilder.CreateSphere(segments, 6), images: new[] { Pixel }, textures: new MeshTexture[] { new(0, default) });

    private static MeshVisual WithLods(int levels) => Textured(32) with
    {
        Lods = Enumerable.Range(1, levels).Select(static level => new MeshLod(PrimitiveMeshBuilder.CreateSphere(32 >> level, 6), 0.5f / level)).ToArray()
    };

    private static SkinnedVisual NewSkin() => Skinned with { Mesh = SkinnedColumnFixture.Create().Mesh };

    public static TheoryData<string, string> Kinds => new()
    {
        { "plain", "plain" }, { "plain", "textured" }, { "textured", "plain" }, { "plain", "lods1" },
        { "lods1", "lods2" }, { "lods2", "lods1" }, { "lods2", "plain" }
    };

    private static MeshVisual Create(string kind) => kind switch
    {
        "plain" => Plain(),
        "textured" => Textured(),
        "lods1" => WithLods(1),
        _ => WithLods(2)
    };

    [Fact]
    public void EntitiesKeepTheirLevelDistancesAndShadows()
    {
        MeshVisual old = WithLods(2), replacement = WithLods(2);
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        scene.Add(old);
        scene.Add(old with { LodDistances = new[] { 10f, 40f }, CastsShadow = false });
        scene.Initialize(renderer);
        var count = renderer.Batches.Count;

        Assert.Equal(2, scene.ReplaceVisual(old, replacement));

        var added = renderer.Batches.Skip(count).ToArray();
        Assert.Equal([10f, 40f, float.PositiveInfinity], added[3..].Select(static batch => batch.Instances[0].DrawDistance.Maximum));
        Assert.NotEqual(10f, added[0].Instances[0].DrawDistance.Maximum);
        Assert.All(added[3..], static batch => Assert.False(batch.Instances[0].CastsShadow));
        Assert.Equal(2, scene.ReplaceVisual(replacement, WithLods(1)));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void AttachedEntitiesKeepTheirStateAndDrawTheNewVisual(string from, string to)
    {
        MeshVisual old = Create(from), replacement = Create(to);
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var near = scene.Add(old with { MaxDrawDistance = 30f }, new(1f, 2f, 3f), new(1f, 0.5f, 0.25f));
        var root = scene.Add(Primitives.Cube(), new(10f, 0f, 0f));
        scene.Attach(root, old, new(0f, 1f, 0f));
        near.Scale = new(2f);
        near.Orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1f);
        root.Visible = false;
        scene.Initialize(renderer);
        var oldHandles = renderer.Batches.Where(batch => batch.Mesh == old.Mesh || old.Lods.ToArray().Any(lod => lod.Mesh == batch.Mesh))
            .Select(static batch => batch.Handle.Value).Order().ToArray();
        var count = renderer.Batches.Count;
        var batches = scene.BatchCount;

        Assert.Equal(2, scene.ReplaceVisual(old, replacement));

        Assert.Equal(oldHandles, renderer.Removed.Order());
        Assert.Equal(batches, scene.BatchCount);
        var added = renderer.Batches.Skip(count).ToArray();
        Assert.Equal([replacement.Mesh, .. replacement.Lods.ToArray().Select(static lod => lod.Mesh)], added.Select(static batch => batch.Mesh));
        Assert.Equal(replacement.Images.Length, added[0].Images.Length);
        var pose = added[0].Instances[0];
        Assert.Equal((new Vector3(1f, 2f, 3f), new Vector3(2f), near.Orientation, new Vector3(1f, 0.5f, 0.25f), true),
            (pose.Position, pose.Scale, pose.Orientation, pose.Tint, pose.Visible));
        // The farthest level ends at the draw distance of the entity.
        Assert.Equal(30f, added[^1].Instances[0].DrawDistance.Maximum, 0.01f);
        Assert.Equal((new Vector3(10f, 1f, 0f), false), (added[0].Instances[1].Position, added[0].Instances[1].Visible));

        // Later moves reach the new batches only.
        root.Visible = true;
        root.Position = new(20f, 0f, 0f);
        scene.Draw(renderer);
        var handles = added.Select(static batch => batch.Handle).ToHashSet();
        var moved = renderer.Updates.Where(update => handles.Contains(update.Handle)).ToArray();
        Assert.Equal(added.Length, moved.Length);
        Assert.All(moved, static update => Assert.Equal((1, new Vector3(20f, 1f, 0f)), (update.Index, update.Instance.Position)));
        Assert.DoesNotContain(renderer.Updates, update => oldHandles.Contains(update.Handle.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReplacementBeforeTheRendererOnlyChangesTheData(bool isSealed)
    {
        MeshVisual old = Plain(), replacement = WithLods(2);
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        scene.Add(old, new(1f, 0f, 0f));
        scene.AddSkinned(Skinned, new(2f, 0f, 0f));
        if (isSealed)
            scene.Seal();
        var skin = NewSkin();
        Assert.Equal(1, scene.ReplaceVisual(old, replacement));
        Assert.Equal(1, scene.ReplaceSkinnedVisual(Skinned, skin));
        if (!isSealed)
        {
            // The old mesh starts a batch of its own, and the new one joins the replaced batch.
            scene.Add(old);
            scene.Add(replacement);
            Assert.Equal(3, scene.BatchCount);
        }
        scene.Initialize(renderer);

        Assert.Same(replacement.Mesh, renderer.Batches[0].Mesh);
        Assert.Equal(new Vector3(1f, 0f, 0f), renderer.Batches[0].Instances[0].Position);
        Assert.Same(skin.Mesh, Assert.Single(renderer.SkinnedBatches).Mesh);
        Assert.Empty(renderer.Removed);
    }

    [Fact]
    public void RepeatedReplacementsFollowAVisualThatOtherEntitiesAlreadyUse()
    {
        MeshVisual a = Plain(), b = Plain(12), c = Textured();
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        scene.Add(a);
        scene.Add(b);
        scene.Initialize(renderer);

        Assert.Equal(1, scene.ReplaceVisual(a, b));
        Assert.Equal(0, scene.ReplaceVisual(a, c));
        Assert.Equal(0, scene.ReplaceVisual(b, b));
        // Both batches draw the same visual now, so both change.
        Assert.Equal(2, scene.ReplaceVisual(b, c));
        Assert.Equal(2, scene.ReplaceVisual(c, a));
        Assert.Equal(2, scene.BatchCount);
        Assert.Equal([1, 2, 3, 4, 5], renderer.Removed.Order());
        Assert.Equal(7, renderer.Batches.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void AFailedUploadKeepsTheOldVisual(int failingLevel)
    {
        MeshVisual old = Plain(), replacement = WithLods(2);
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer { FailingUpload = 1 + failingLevel };
        var entity = scene.Add(old);
        scene.Initialize(renderer);

        Assert.Throws<InvalidOperationException>(() => scene.ReplaceVisual(old, replacement));

        // Only the levels that were already uploaded are removed again.
        Assert.Equal(Enumerable.Range(2, failingLevel), renderer.Removed.Order());
        entity.Position = Vector3.One;
        scene.Draw(renderer);
        Assert.Equal(1, Assert.Single(renderer.Updates).Handle.Value);
        Assert.Equal(1, scene.ReplaceVisual(old, replacement));
        Assert.Contains(1, renderer.Removed);
    }

    [Fact]
    public void AFailedUploadOfOneBatchRemovesTheOthers()
    {
        MeshVisual a = Plain(), b = Plain(12), c = Textured();
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer { FailingUpload = 4 };
        scene.Add(a);
        scene.Add(b);
        scene.Initialize(renderer);
        scene.ReplaceVisual(a, b);
        renderer.Removed.Clear();

        Assert.Throws<InvalidOperationException>(() => scene.ReplaceVisual(b, c));
        Assert.Equal([4], renderer.Removed);
        Assert.Equal(2, scene.ReplaceVisual(b, c));
    }

    [Fact]
    public void SkinnedEntitiesKeepTheirPoses()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var first = scene.AddSkinned(Skinned);
        var second = scene.AddSkinned(Skinned, new(4f, 0f, 0f));
        scene.Initialize(renderer);
        var pose = Column.SamplePalette("Run", 0.3f);
        pose.CopyTo(scene.EditPalette(second));
        scene.Draw(renderer);

        var skin = NewSkin() with { BoundsMax = Skinned.BoundsMax * 0.5f };
        Assert.Equal(2, scene.ReplaceSkinnedVisual(Skinned, skin));
        Assert.Equal([101], renderer.Removed);
        var batch = renderer.SkinnedBatches[1];
        Assert.Equal((skin.BoundsMin, skin.BoundsMax), (batch.BoundsMin, batch.BoundsMax));
        Assert.Equal(pose, batch.Palette(1).ToArray());
        Assert.Equal(new Vector3(4f, 0f, 0f), batch.Instances[1].Position);

        // Poses and moves go to the new batch.
        pose.CopyTo(scene.EditPalette(first));
        first.Position = Vector3.UnitX;
        scene.Draw(renderer);
        Assert.Equal(pose, batch.Palette(0).ToArray());
        Assert.Equal(102, Assert.Single(renderer.SkinnedUpdates).Handle.Value);

        // The same visual grows its bounds when needed, and never shrinks them.
        Assert.Equal(0, scene.ReplaceSkinnedVisual(skin, skin with { BoundsMax = skin.BoundsMax * 0.5f }));
        Assert.Equal(2, scene.ReplaceSkinnedVisual(skin, skin with { BoundsMax = Skinned.BoundsMax }));
        Assert.Equal(Skinned.BoundsMax, renderer.SkinnedBatches[2].BoundsMax);

        renderer.FailPalettes = true;
        Assert.Throws<InvalidOperationException>(() => scene.ReplaceSkinnedVisual(skin, NewSkin()));
        renderer.FailPalettes = false;
        Assert.Equal([101, 102, 104], renderer.Removed);
        Assert.Equal(2, scene.ReplaceSkinnedVisual(skin, NewSkin()));
    }

    [Fact]
    public void AnInterpolatedStepContinuesAcrossTheReplacement()
    {
        MeshVisual old = Plain(), replacement = WithLods(1);
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var rigid = scene.Add(old);
        var skinned = scene.AddSkinned(Skinned);
        scene.Initialize(renderer);
        scene.BeginStep();
        rigid.Position = new(8f, 0f, 0f);
        skinned.Position = new(8f, 0f, 0f);
        scene.EditPalette(skinned).Fill(Matrix4x4.CreateTranslation(8f, 0f, 0f));
        scene.EndSteps();
        scene.Draw(renderer, 0.25f);

        scene.ReplaceVisual(old, replacement);
        scene.ReplaceSkinnedVisual(Skinned, NewSkin());
        // The new batches start at the place that was drawn last.
        Assert.Equal(2f, renderer.Batches[1].Instances[0].Position.X);
        Assert.Equal(2f, renderer.SkinnedBatches[1].Instances[0].Position.X);
        renderer.Updates.Clear();
        scene.Draw(renderer, 0.5f);
        Assert.Equal(2, renderer.Updates.Count);
        Assert.All(renderer.Updates, static update => Assert.Equal(4f, update.Instance.Position.X));
        Assert.Equal(4f, renderer.SkinnedBatches[1].Instances[0].Position.X);
        Assert.Equal(4f, renderer.SkinnedBatches[1].Palettes[0].M41);
    }

    [Fact]
    public void MeshesWithOtherJointCountsAreRefused()
    {
        var scene = new GameScene();
        scene.AddSkinned(Skinned);
        var mesh = new SkinnedMeshData(Column.Mesh.Mesh, Column.Mesh.Weights.ToArray(), 4);
        Assert.Contains("4 joints", Assert.Throws<ArgumentException>(
            () => scene.ReplaceSkinnedVisual(Skinned, Skinned with { Mesh = mesh })).Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentNullException>(() => scene.ReplaceVisual(default, Plain()));
        Assert.Throws<ArgumentNullException>(() => scene.ReplaceVisual(Plain(), default));
    }

    [Fact]
    public void PooledCopiesChangeWithTheirPrototype()
    {
        MeshVisual old = Textured(), replacement = Textured(12);
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var prototype = scene.Add(old);
        var pool = new EntityPool(scene, prototype, 2);
        scene.Initialize(renderer);

        Assert.Equal(3, scene.ReplaceVisual(old, replacement));
        Assert.True(pool.TrySpawn(Vector3.One, out _));
        scene.Draw(renderer);
        Assert.All(renderer.Updates, static update => Assert.Equal(2, update.Handle.Value));
        Assert.Contains(renderer.Updates, static update => update.Instance is { Visible: true, Position.X: 1f });
    }
}
