using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Inspection;
using Smoke.Platform.Tests.VisualTesting;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class GameSceneSkinnedTests
{
    private static readonly SkinnedColumnFixture Column = SkinnedColumnFixture.Create();
    private static readonly SkinnedVisual Visual = new(Column.Mesh, Column.AnimatedMin, Column.AnimatedMax);
    private static readonly SkinnedVisual OtherVisual = Visual with { Mesh = SkinnedColumnFixture.Create().Mesh };

    [Fact]
    public void VisualsOfOneMeshShareOneBatchInTheirBindPose()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        for (var i = 0; i < 9; i++)
            scene.AddSkinned(Visual, new(i, 0, 0), new(1f, 0.5f, i / 9f));
        scene.AddSkinned(Visual with { BoundsMax = Visual.BoundsMax + Vector3.One }, new(4, 0, 0));
        var other = scene.AddSkinned(OtherVisual);
        other.Scale = new(2f);
        scene.Initialize(renderer);

        Assert.Equal(2, scene.BatchCount);
        Assert.Empty(renderer.Batches);
        var batch = renderer.SkinnedBatches[0];
        Assert.Equal(10, batch.Instances.Length);
        // The renderer culls every instance with the same box, so it holds the largest one.
        Assert.Equal((Visual.BoundsMin, Visual.BoundsMax + Vector3.One), (batch.BoundsMin, batch.BoundsMax));
        Assert.Equal(new Vector3(8, 0, 0), batch.Instances[8].Position);
        Assert.Equal(new Vector3(1f, 0.5f, 8 / 9f), batch.Instances[8].Tint);
        Assert.Equal(1, batch.PaletteSubmissions);
        Assert.All(batch.Palettes, static m => Assert.Equal(Matrix4x4.Identity, m));
        Assert.Equal(new Vector3(2f), Assert.Single(renderer.SkinnedBatches[1].Instances).Scale);
        // The preview covers the skinned bounds of both ends of the row.
        Assert.Equal(Visual.BoundsMin.X * 2f, renderer.Preview!.Value.Min.X, 1e-4f);
        Assert.Equal(9 + Visual.BoundsMax.X, renderer.Preview.Value.Max.X, 1e-4f);
    }

    [Fact]
    public void ARigidVisualWithTheSameTexturedMeshKeepsItsOwnBatch()
    {
        var images = new RgbaTextureImage[] { new(1, 1, new byte[] { 255, 255, 255, 255 }) };
        var textures = new MeshTexture[] { new(0, default) };
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        scene.AddSkinned(Visual with { Images = images, Textures = textures });
        scene.Add(new MeshVisual(Column.Mesh.Mesh, images: images, textures: textures));
        scene.Initialize(renderer);

        Assert.Single(Assert.Single(renderer.SkinnedBatches).Instances);
        Assert.Single(renderer.Batches);
    }

    [Fact]
    public void MovingASkinnedEntityUpdatesItsInstanceAndAttachedPartsOnly()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        scene.AddSkinned(Visual);
        var moved = scene.AddSkinned(Visual);
        scene.Attach(moved, Primitives.Cube(0.2f), new(0, 2, 0));
        scene.Initialize(renderer);

        moved.Position = new(3, 0, 0);
        scene.Draw(renderer);
        scene.Draw(renderer);

        var skinned = Assert.Single(renderer.SkinnedUpdates);
        Assert.Equal((1, new Vector3(3, 0, 0)), (skinned.Index, skinned.Instance.Position));
        Assert.Equal(new Vector3(3, 2, 0), Assert.Single(renderer.Updates).Instance.Position);
        // No pose changed, so the palettes of the upload stay in place.
        Assert.Equal(1, renderer.SkinnedBatches[0].PaletteSubmissions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResetMotionHidesTheOldPoseOnce(bool skinned)
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var entity = skinned ? scene.AddSkinned(Visual) : scene.Add(Primitives.Cube());
        scene.Initialize(renderer);

        entity.Position = new(1, 0, 0);
        entity.ResetMotion();
        scene.Draw(renderer);
        Assert.Equal([(false, 1f), (true, 1f)], Drain());

        // Without another call the next move continues the motion.
        entity.Position = new(2, 0, 0);
        scene.Draw(renderer);
        Assert.Equal([(true, 2f)], Drain());

        // A reset without a move also restarts the history. A hidden entity needs no extra submission.
        entity.ResetMotion();
        scene.Draw(renderer);
        Assert.Equal([(false, 2f), (true, 2f)], Drain());
        entity.Visible = false;
        entity.ResetMotion();
        scene.Draw(renderer);
        Assert.Equal([(false, 2f)], Drain());

        (bool, float)[] Drain()
        {
            (bool, float)[] result = [.. renderer.Updates.Select(static u => (u.Instance.Visible, u.Instance.Position.X)),
                .. renderer.SkinnedUpdates.Select(static u => (u.Instance.Visible, u.Instance.Position.X))];
            renderer.Updates.Clear();
            renderer.SkinnedUpdates.Clear();
            return result;
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(-1, true)]
    public void AFailedUploadRollsBackEarlierBatchesAndCanBeRetried(int failingUpload, bool failPalettes)
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer { FailingUpload = failingUpload, FailPalettes = failPalettes };
        scene.Add(Primitives.Cube());
        scene.AddSkinned(Visual);
        scene.AddSkinned(OtherVisual);

        Assert.Throws<InvalidOperationException>(() => scene.InitializeAdditive(renderer));

        Assert.False(scene.IsAttachedToRenderer);
        // Skinned handles count from 101. The batch whose palettes failed was registered, so it is removed too.
        Assert.Equal(failingUpload == 1 ? [1] : [101, 1], renderer.Removed);

        var second = new RecordingViewportRenderer();
        scene.InitializeAdditive(second);
        Assert.Equal(2, second.SkinnedBatches.Count);
        Assert.All(second.SkinnedBatches, static b => Assert.Equal(1, b.PaletteSubmissions));
        Assert.Equal(3, scene.ReleaseRendererResources(second));
        Assert.Equal([1, 101, 102], second.Removed);
        Assert.Equal(0, scene.ReleaseRendererResources(second));
    }

    [Fact]
    public void SkinnedEntitiesWorkWithInspectionLayersAndResidency()
    {
        var scene = new GameScene();
        var entity = scene.AddSkinned(Visual, new(4, 0, 0));
        var parts = new EntityPart[1];
        Assert.Equal(1, scene.CopyParts(entity, parts));
        Assert.Equal(Column.Mesh.Mesh.Name, parts[0].MeshName);
        Assert.Equal(Visual.BoundsMax, parts[0].LocalBounds.Max);
        var inspected = Assert.Single(SceneInspector.Capture(scene).Entities);
        Assert.Equal(4 + Visual.BoundsMax.X, inspected.BoundsWorld!.Value.Max.X, 1e-4f);

        var layers = new SceneLayerController(scene, 1);
        var layer = layers.CreateLayer(initiallyActive: false);
        layers.Assign(layer, entity);
        layers.Freeze();
        var residency = new SceneResidencyController();
        var renderer = new RecordingViewportRenderer();
        var handle = residency.Prepare("actors", new PreparedScene(scene, layers));
        residency.Commit(handle, renderer);
        Assert.Equal(1, residency.TotalRegisteredBatches);
        Assert.False(renderer.SkinnedBatches[0].Instances[0].Visible);

        layers.SetActive(layer, true);
        residency.DrawActive(renderer);
        Assert.True(renderer.SkinnedBatches[0].Instances[0].Visible);
        Assert.True(residency.Unload(handle, renderer));
        Assert.Equal([101], renderer.Removed);
    }

    [Fact]
    public void InvalidUsesAreRejected()
    {
        var scene = new GameScene();
        Assert.Throws<ArgumentNullException>(() => scene.AddSkinned(default));
        Assert.Throws<ArgumentException>(() => scene.AddSkinned(new(Column.Mesh, Vector3.One, Vector3.Zero)));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.AddSkinned(new(Column.Mesh, new(float.NaN), Vector3.Zero)));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.AddSkinned(Visual, new(float.NaN)));
        Assert.Equal((0, 0), (scene.EntityCount, scene.BatchCount));

        var prototype = scene.AddSkinned(Visual);
        scene.Attach(prototype, Primitives.Cube());
        Assert.Throws<ArgumentException>(() => scene.EditPalette(scene.Add(Primitives.Cube())).Length);
        Assert.Throws<ArgumentException>(() => new GameScene().EditPalette(prototype).Length);
        Assert.Throws<ArgumentException>(() => scene.EditPalette(default).Length);
        Assert.Throws<ArgumentException>(() => new EntityPool(scene, prototype, 2));
        Assert.Equal(2, scene.EntityCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EntitiesAddedWhileDrawingKeepTheirOwnPose(bool canResize)
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer { CanResize = canResize };
        scene.EditPalette(scene.AddSkinned(Visual)).Fill(Matrix4x4.CreateTranslation(1, 0, 0));
        scene.Initialize(renderer);

        for (var i = 2; i <= 12; i++)
        {
            var entity = scene.AddSkinned(Visual, new(i, 0, 0));
            scene.EditPalette(entity).Fill(Matrix4x4.CreateTranslation(i, 0, 0));
            scene.Draw(renderer);
        }

        var batch = renderer.SkinnedBatches[^1];
        Assert.Equal(12, batch.Instances.Count(static pose => pose.Visible));
        for (var i = 0; i < batch.Instances.Length; i++)
        {
            // The first entity stands at the origin. The others have their palette equal to their position.
            if (batch.Instances[i].Visible)
                Assert.Equal(MathF.Max(1f, batch.Instances[i].Position.X), batch.Palette(i)[0].M41);
        }
        Assert.Equal(canResize ? 1 : renderer.Removed.Count + 1, renderer.SkinnedBatches.Count);
    }

    [Fact]
    public void ARemovedPlaceReturnsToTheBindPoseAndItsHandleIsRefused()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var old = scene.AddSkinned(Visual);
        scene.EditPalette(old).Fill(Matrix4x4.CreateTranslation(5, 0, 0));
        scene.Initialize(renderer);
        scene.Remove(old);
        scene.Draw(renderer);
        Assert.False(renderer.SkinnedBatches[0].Instances[0].Visible);

        scene.AddSkinned(Visual);
        scene.Draw(renderer);

        Assert.Equal((1, true), (renderer.SkinnedBatches[0].Instances.Length, renderer.SkinnedBatches[0].Instances[0].Visible));
        Assert.Equal(Matrix4x4.Identity, renderer.SkinnedBatches[0].Palette(0)[0]);
        Assert.Throws<InvalidOperationException>(() => scene.EditPalette(old).Length);
    }

    [Fact]
    public void LargerBoundsReachTheRendererWithoutANewInstance()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        scene.Preload(Visual, 2);
        scene.Initialize(renderer);
        scene.AddSkinned(Visual with { BoundsMax = Visual.BoundsMax + Vector3.One });
        scene.Draw(renderer);

        Assert.Equal((1, 1), (renderer.Uploads, renderer.Resizes));
        Assert.Equal(Visual.BoundsMax + Vector3.One, renderer.SkinnedBatches[0].BoundsMax);
        Assert.Equal(2, renderer.SkinnedBatches[0].Instances.Length);
    }

    [Fact]
    public void AddingDuringInterpolationBlendsOnlyTheEntitiesThatWereThere()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var first = scene.AddSkinned(Visual);
        scene.Initialize(renderer);
        scene.BeginStep();
        scene.EditPalette(first).Fill(Matrix4x4.CreateTranslation(2, 0, 0));
        var added = Enumerable.Range(0, 9).Select(_ => scene.AddSkinned(Visual)).ToArray();
        foreach (var entity in added)
            scene.EditPalette(entity).Fill(Matrix4x4.CreateTranslation(4, 0, 0));
        scene.EndSteps();
        scene.Draw(renderer, 0.5f);

        Assert.Equal(1f, renderer.SkinnedBatches[0].Palette(0)[0].M41);
        for (var i = 1; i < 10; i++)
            Assert.Equal(4f, renderer.SkinnedBatches[0].Palette(i)[0].M41);

        scene.BeginStep();
        scene.EditPalette(added[8]).Fill(Matrix4x4.CreateTranslation(8, 0, 0));
        scene.EndSteps();
        scene.Draw(renderer, 0.5f);
        Assert.Equal(6f, renderer.SkinnedBatches[0].Palette(9)[0].M41);
    }

    [Fact]
    public void TheFirstSkinnedEntityCanArriveInASceneThatOnlyHadRigidOnes()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        scene.Add(Primitives.Cube(2f));
        scene.Initialize(renderer);
        scene.BeginStep();
        var entity = scene.AddSkinned(Visual, new(3, 0, 0));
        scene.EndSteps();
        scene.Draw(renderer, 0.5f);

        Assert.Equal(new Vector3(3, 0, 0), renderer.SkinnedBatches[0].Instances[0].Position);
        Assert.Equal(new Vector3(2f), renderer.Resident.Values.Single()[0].Scale);
        scene.Remove(entity);
        Assert.Equal(1, scene.RemoveUnusedVisuals());
        scene.Draw(renderer, 0.5f);
        Assert.Equal([101], renderer.Removed);
    }
}
