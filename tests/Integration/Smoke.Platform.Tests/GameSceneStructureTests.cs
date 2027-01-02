using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

/// <summary>Entities added and removed while the scene is drawn.</summary>
public sealed class GameSceneStructureTests
{
    private readonly GameScene _scene = new() { UploadBudget = TimeSpan.MaxValue };
    private readonly RecordingViewportRenderer _renderer = new();

    private Vector3[] Drawn()
    {
        _scene.Draw(_renderer);
        return Shown();
    }

    /// <summary>A visual with a mesh of its own. Primitives of one shape share theirs.</summary>
    private static MeshVisual Own() => new(PrimitiveMeshBuilder.CreateBox());

    private Vector3[] Shown() => [.. _renderer.Visible.Select(static pose => pose.Position).OrderBy(static p => p.X)];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddedEntitiesAppearOnTheNextDraw(bool canResize)
    {
        _renderer.CanResize = canResize;
        _scene.Add(Primitives.Cube());
        _scene.Initialize(_renderer);

        for (int i = 1; i <= 20; i++)
        {
            _scene.Add(Primitives.Cube(), new(i, 0, 0), new(0.5f, 0.25f, 1f));
            Assert.Equal(Enumerable.Range(0, i + 1).Select(static x => new Vector3(x, 0, 0)), Drawn());
        }

        Assert.Equal(21, _scene.EntityCount);
        Assert.Equal(20, _renderer.Visible.Count(static pose => pose.Tint == new Vector3(0.5f, 0.25f, 1f)));
        Assert.Single(_renderer.Resident);
        // Room for later entities grows with the batch, so most additions do not resize it.
        Assert.InRange(canResize ? _renderer.Resizes : _renderer.Uploads - 1, 1, 12);
    }

    [Fact]
    public void AnEmptySceneReceivesEntitiesWithNewMeshesAndParts()
    {
        _scene.Initialize(_renderer);
        Assert.Equal((Vector3.Zero, Vector3.Zero), _renderer.Preview);

        var root = _scene.Add(Primitives.Cube(), new(1, 0, 0));
        _scene.Attach(root, Primitives.Sphere(), new(0, 2, 0));
        root.Orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI);
        root.Scale = new(2f);
        var drawn = Drawn();

        Assert.Equal(2, drawn.Length);
        Assert.Contains(drawn, static p => Vector3.Distance(p, new(1, 0, 0)) < 1e-5f);
        Assert.Contains(drawn, static p => Vector3.Distance(p, new(1, -4, 0)) < 1e-5f);
        Assert.Equal(2, _renderer.Uploads);
    }

    [Fact]
    public void RemovedEntitiesDisappearWithTheirPartsAndKeepTheOthers()
    {
        var first = _scene.Add(Primitives.Cube(), new(1, 0, 0));
        _scene.Attach(first, Primitives.Cube(), new(0.5f, 0, 0));
        var second = _scene.Add(Primitives.Cube(), new(3, 0, 0));
        _scene.Initialize(_renderer);

        Assert.True(_scene.Remove(first));
        Assert.False(_scene.Remove(first));
        second.Position = new(4, 0, 0);

        Assert.Equal([new(4, 0, 0)], Drawn());
        Assert.Equal(1, _scene.EntityCount);
        var handles = new Entity[1];
        _scene.CopyEntities(handles);
        Assert.Equal(second, handles[0]);
        Assert.Throws<ArgumentException>(() => _scene.Remove(default));
        Assert.Throws<ArgumentException>(() => _scene.Remove(new GameScene().Add(Primitives.Cube())));
    }

    [Fact]
    public void AnOldHandleNeverReachesTheEntityThatTookItsPlace()
    {
        var old = _scene.Add(Primitives.Cube(), new(1, 0, 0));
        _scene.Initialize(_renderer);
        old.Orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1f);
        old.Scale = new(3f);
        old.Visible = false;
        _scene.Remove(old);
        var current = _scene.Add(Primitives.Cube(), new(2, 0, 0));

        Assert.NotEqual(old, current);
        Assert.False(old.IsValid);
        Assert.True(current.IsValid);
        Assert.False(_scene.Contains(old));
        Assert.Equal((Quaternion.Identity, Vector3.One, true), (current.Orientation, current.Scale, current.Visible));
        var copy = old;
        Assert.Throws<InvalidOperationException>(() => old.Position);
        Assert.Throws<InvalidOperationException>(() => copy.Position = Vector3.One);
        Assert.Throws<InvalidOperationException>(() => copy.Orientation = Quaternion.Identity);
        Assert.Throws<InvalidOperationException>(() => copy.Scale = Vector3.One);
        Assert.Throws<InvalidOperationException>(() => copy.Visible = true);
        Assert.Throws<InvalidOperationException>(old.ResetMotion);
        Assert.Throws<ArgumentException>(() => _scene.Attach(old, Primitives.Cube()));
        Assert.Throws<ArgumentException>(() => _scene.SetPositions([old], [Vector3.One]));
        Assert.Equal([new(2, 0, 0)], Drawn());
        Assert.Single(_renderer.Resident.Values.Single());
    }

    /// <summary>The renderer measures motion between poses it holds while visible, so the old place must be hidden first.</summary>
    [Fact]
    public void ReusingAPlaceInTheSameFrameHidesItFirst()
    {
        var old = _scene.Add(Primitives.Cube(), new(1, 0, 0));
        _scene.Initialize(_renderer);
        _scene.Remove(old);
        _scene.Add(Primitives.Cube(), new(2, 0, 0));

        _scene.Draw(_renderer);

        Assert.Equal([false, true], _renderer.Updates.Select(static update => update.Instance.Visible));
    }

    [Fact]
    public void RemovalWhileLoadingLeavesNothingBehind()
    {
        var removed = _scene.Add(Primitives.Cube(), new(100, 0, 0));
        _scene.Attach(removed, Primitives.Sphere());
        _scene.Add(Primitives.Cube(), new(1, 0, 0)).Scale = new(2f);
        _scene.Remove(removed);
        _scene.Initialize(_renderer);

        Assert.Equal([new(1, 0, 0)], Shown());
        Assert.Equal(new Vector3(2f, 1f, 1f), _renderer.Preview!.Value.Max);
    }

    [Fact]
    public void AnEntityAddedAndRemovedBetweenDrawsIsNeverShown()
    {
        _scene.Add(Primitives.Cube());
        _scene.Initialize(_renderer);
        _scene.Remove(_scene.Add(Primitives.Cube(), new(1, 0, 0)));
        _scene.Remove(_scene.Add(Primitives.Sphere(), new(2, 0, 0)));

        Assert.Equal([Vector3.Zero], Drawn());
        Assert.DoesNotContain(_renderer.Updates, static update => update.Instance.Visible);
    }

    [Fact]
    public void EntitiesAddedInAStepAreNotBlendedFromTheEntityTheyReplace()
    {
        var old = _scene.Add(Primitives.Cube());
        _scene.Initialize(_renderer);
        _scene.BeginStep();
        old.Position = new(8, 0, 0);
        _scene.Remove(old);
        var entities = Enumerable.Range(1, 40).Select(i => _scene.Add(Primitives.Cube(), new(i, 0, 0))).ToArray();
        entities[0].Orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1f);
        _scene.EndSteps();
        _scene.Draw(_renderer, 0.5f);
        Assert.Equal(Enumerable.Range(1, 40).Select(static i => new Vector3(i, 0, 0)), Shown());

        _scene.BeginStep();
        entities[39].Position += new Vector3(2, 0, 0);
        _scene.EndSteps();
        _scene.Draw(_renderer, 0.5f);
        Assert.Equal(new Vector3(41, 0, 0), Shown()[^1]);
    }

    [Fact]
    public void LevelsOfDetailGrowTogether()
    {
        var visual = new MeshVisual(PrimitiveMeshBuilder.CreateSphere()) { Lods = new MeshLod[] { new(PrimitiveMeshBuilder.CreateSphere(8, 4), 0.2f) } };
        _scene.Add(visual);
        _scene.Initialize(_renderer);
        for (int i = 1; i <= 9; i++)
            _scene.Add(visual, new(i, 0, 0));
        _scene.Draw(_renderer);

        Assert.Equal(2, _renderer.Uploads);
        Assert.All(_renderer.Resident.Values, static batch =>
            Assert.Equal(Enumerable.Range(0, 10).Select(static i => (float)i), batch.Where(static p => p.Visible).Select(static p => p.Position.X).Order()));
    }

    [Fact]
    public void PreloadedVisualsNeedNoLaterUpload()
    {
        _scene.Preload(Primitives.Cube(), 3);
        _scene.Initialize(_renderer);
        Assert.Empty(_renderer.Visible);
        for (int i = 0; i < 3; i++)
            _scene.Add(Primitives.Cube(2f), new(i, 0, 0));

        Assert.Equal(3, Drawn().Length);
        Assert.Equal((1, 0), (_renderer.Uploads, _renderer.Resizes));
    }

    [Fact]
    public void NewVisualsArriveOnePerDrawWhenTheBudgetIsSpent()
    {
        _scene.UploadBudget = TimeSpan.Zero;
        var loaded = _scene.Add(Primitives.Cube(), new(0, 0, 0));
        _scene.Add(Own(), new(1, 0, 0));
        _scene.Initialize(_renderer);
        Assert.Equal(2, _renderer.Uploads);

        _scene.Add(Own(), new(2, 0, 0));
        var moved = _scene.Add(Own(), new(3, 0, 0));
        var removed = _scene.Add(Own(), new(4, 0, 0));
        _scene.Add(Own(), new(5, 0, 0));
        _scene.Add(Own() with { Lods = new MeshLod[] { new(Primitives.Cube().Mesh, 0.1f) } }, new(6, 0, 0));
        // Known visuals do not wait.
        _scene.Add(Primitives.Cube(), new(7, 0, 0));

        Assert.Equal([0f, 1f, 2f, 7f], DrawnX());
        moved.Position = new(3.5f, 0, 0);
        loaded.Position = new(0.5f, 0, 0);
        _scene.Remove(removed);
        Assert.Equal([0.5f, 1f, 2f, 3.5f, 7f], DrawnX());
        // The visual of the removed entity still arrives, hidden.
        Assert.Equal([0.5f, 1f, 2f, 3.5f, 7f], DrawnX());
        Assert.Equal([0.5f, 1f, 2f, 3.5f, 5f, 7f], DrawnX());
        // Both levels are resident. The distance selects the one to draw.
        Assert.Equal([0.5f, 1f, 2f, 3.5f, 5f, 6f, 6f, 7f], DrawnX());
        int uploads = _renderer.Uploads;
        DrawnX();
        Assert.Equal(uploads, _renderer.Uploads);

        float[] DrawnX() => [.. Drawn().Select(static position => position.X)];
    }

    [Fact]
    public void AWaitingVisualFollowsBlendedMotionOnceItArrives()
    {
        _scene.UploadBudget = TimeSpan.Zero;
        _scene.Add(Primitives.Cube());
        _scene.Initialize(_renderer);
        _scene.Add(Own(), new(1, 0, 0));
        var late = _scene.Add(Own(), new(2, 0, 0));
        _scene.Draw(_renderer, 0.5f);
        Assert.Equal(2, Shown().Length);

        _scene.BeginStep();
        late.Position = new(4, 0, 0);
        _scene.EndSteps();
        _scene.Draw(_renderer, 0.5f);
        Assert.Equal(3f, Shown()[^1].X);
        _scene.Draw(_renderer, 1f);
        Assert.Equal(4f, Shown()[^1].X);
    }

    [Fact]
    public void UnusedVisualsAreReleasedAndTheRestStaysUsable()
    {
        var cube = _scene.Add(Primitives.Cube(), new(1, 0, 0));
        var sphere = _scene.Add(Primitives.Sphere(), new(2, 0, 0));
        var other = _scene.Add(new MeshVisual(PrimitiveMeshBuilder.CreateBox()), new(3, 0, 0));
        _scene.Initialize(_renderer);
        Assert.Equal(0, _scene.RemoveUnusedVisuals());
        _scene.Remove(cube);
        var extra = _scene.Add(Primitives.Sphere(), new(4, 0, 0));
        _scene.Remove(sphere);

        Assert.Equal(1, _scene.RemoveUnusedVisuals());
        Assert.Equal((2, 2), (_scene.BatchCount, _renderer.Resident.Count));
        other.Position = new(5, 0, 0);
        _scene.Add(Primitives.Sphere(), new(6, 0, 0));
        _scene.Add(Primitives.Cube(), new(7, 0, 0));

        Assert.Equal([new(4, 0, 0), new(5, 0, 0), new(6, 0, 0), new(7, 0, 0)], Drawn());
        Assert.Equal(3, _renderer.Resident.Count);
        Assert.True(extra.IsValid);
    }

    [Fact]
    public void ReplacedVisualsKeepFreePlacesHidden()
    {
        var removed = _scene.Add(Primitives.Cube(), new(1, 0, 0));
        _scene.Add(Primitives.Cube(), new(2, 0, 0));
        _scene.Initialize(_renderer);
        _scene.Remove(removed);

        Assert.Equal(1, _scene.ReplaceVisual(Primitives.Cube(), Primitives.Sphere()));
        Assert.Equal([new(2, 0, 0)], Drawn());
        _scene.Add(Primitives.Sphere(), new(3, 0, 0));
        Assert.Equal([new(2, 0, 0), new(3, 0, 0)], Drawn());
        Assert.Equal(2, _renderer.Resident.Values.Single().Count);
    }

    [Fact]
    public void ASceneMovedToAnotherRendererDrawsItsCurrentEntities()
    {
        var removed = _scene.Add(Primitives.Cube(), new(1, 0, 0));
        _scene.Initialize(_renderer);
        _scene.Remove(removed);
        _scene.Add(Primitives.Cube(), new(2, 0, 0));
        _scene.ReleaseRendererResources(_renderer);
        _scene.Add(Primitives.Sphere(), new(3, 0, 0));
        var second = new RecordingViewportRenderer();
        _scene.InitializeAdditive(second);
        _scene.Draw(second);

        Assert.Equal([2f, 3f], second.Visible.Select(static pose => pose.Position.X).Order());
    }

    [Fact]
    public void ALayerIgnoresTheEntityThatTakesTheSlotOfAMember()
    {
        var member = _scene.Add(Primitives.Cube());
        var layers = new SceneLayerController(_scene, 1);
        var layer = layers.CreateLayer();
        layers.Assign(layer, member);
        layers.Freeze();
        _scene.Initialize(_renderer);
        _scene.Remove(member);
        var later = _scene.Add(Primitives.Cube());

        layers.Hide(layer);

        Assert.True(later.Visible);
        Assert.False(layers.IsManaged(later));
        Assert.Throws<ArgumentException>(() => layers.SetLocalVisible(member, true));
    }

    [Fact]
    public void APoolCanBeCreatedWhileTheSceneIsDrawn()
    {
        var prototype = _scene.Add(Primitives.Cube());
        prototype.Visible = false;
        _scene.Initialize(_renderer);
        var pool = new EntityPool(_scene, prototype, 4);
        Assert.Empty(Drawn());

        Assert.True(pool.TrySpawn(new(5, 0, 0), out _));

        Assert.Equal([new(5, 0, 0)], Drawn());
    }

    [Fact]
    public void ReplacingAnEntityEveryFrameDoesNotAllocateOrGrow()
    {
        var entity = _scene.Add(Primitives.Cube());
        _scene.Initialize(_renderer);
        _renderer.Updates.Capacity = 20_000;
        for (int i = 0; i < 100; i++)
            Step(i);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 2000; i++)
            Step(i);

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Single(_renderer.Resident.Values.Single());

        void Step(int i)
        {
            _scene.Remove(entity);
            entity = _scene.Add(Primitives.Cube(), new(i % 50, 0, 0));
            _scene.Draw(_renderer);
        }
    }
}
