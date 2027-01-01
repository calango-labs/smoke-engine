using Smoke.Core;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.World;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class EntityPoolTests
{
    private static readonly Quaternion QuarterYaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);

    [Fact]
    public void ConstructionValidatesArgumentsAndRequiresLoad()
    {
        var scene = new GameScene();
        var prototype = scene.Add(Primitives.Cube());
        var foreign = new GameScene().Add(Primitives.Cube());

        Assert.Throws<ArgumentNullException>(() => new EntityPool(null!, prototype, 1));
        Assert.Throws<ArgumentException>(() => new EntityPool(scene, foreign, 1));
        Assert.Throws<ArgumentException>(() => new EntityPool(scene, default, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new EntityPool(scene, prototype, 0));
        Assert.Equal(1, scene.EntityCount);

        scene.Seal();
        Assert.Throws<InvalidOperationException>(() => new EntityPool(scene, prototype, 1));
        Assert.Equal(1, scene.EntityCount);
    }

    [Fact]
    public void CopiesStartHiddenAndReproduceEveryPartInsideThePrototypeBatches()
    {
        var images = new[] { new RgbaTextureImage(1, 1, new byte[] { 255, 255, 255, 255 }) };
        var textures = new[] { new MeshTexture(0, default) };
        var textured = new MeshVisual(Primitives.Cube().Mesh, new(1, 2, 3), images, textures);
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var prototype = scene.Add(textured, new(5, 0, 0), new(0.25f, 0.5f, 0.75f));
        scene.Attach(prototype, Primitives.Sphere(0.5f), new(0, 2, 0), new(1, 0, 0));
        scene.Attach(prototype, Primitives.Cube(0.5f), new(0, 0, 1));

        var pool = new EntityPool(scene, prototype, 2);
        scene.Initialize(renderer);

        Assert.Equal(2, pool.Capacity);
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(3, scene.EntityCount);
        Assert.Equal(3, scene.BatchCount);
        Assert.All(renderer.Batches, batch => Assert.Equal(3, batch.Instances.Count));
        foreach (var batch in renderer.Batches)
        {
            var source = batch.Instances[0];
            foreach (var copy in batch.Instances.Skip(1))
            {
                Assert.False(copy.Visible);
                Assert.Equal(source.Position, copy.Position);
                Assert.Equal(source.Scale, copy.Scale);
                Assert.Equal(source.Tint, copy.Tint);
            }
        }

        Assert.True(pool.TrySpawn(Vector3.Zero, out var handle));
        Assert.True(pool.TryGet(handle, out var spawned));
        var expected = new EntityPart[3];
        var actual = new EntityPart[3];
        scene.CopyParts(prototype, expected);
        Assert.Equal(3, scene.CopyParts(spawned, actual));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ACopySpawnedDuringLoadKeepsItsFirstMovementContinuous()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var pool = new EntityPool(scene, scene.Add(Primitives.Cube()), 1);
        Assert.True(pool.TrySpawn(Vector3.Zero, out var handle));
        scene.Initialize(renderer);

        Assert.True(pool.TryGet(handle, out var entity));
        entity.Position = Vector3.UnitX;
        scene.Draw(renderer);

        Assert.True(Assert.Single(renderer.Updates).Instance.Visible);
    }

    [Fact]
    public void ReusingASlotBetweenDrawsHidesTheOldPoseBeforeShowingTheNewOne()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var pool = new EntityPool(scene, scene.Add(Primitives.Cube()), 1);
        scene.Initialize(renderer);
        Assert.True(pool.TrySpawn(Vector3.Zero, out var first));
        scene.Draw(renderer);
        Assert.Single(renderer.Updates);
        renderer.Updates.Clear();

        Assert.True(pool.Despawn(first));
        Assert.True(pool.TrySpawn(Vector3.UnitX, out var second));
        scene.Draw(renderer);

        // The renderer derives motion from consecutive poses; the hidden one breaks the link to the old copy.
        Assert.Equal([false, true], renderer.Updates.Select(static u => u.Instance.Visible));
        renderer.Updates.Clear();

        // Ordinary movement of a live copy stays a single, continuous update.
        Assert.True(pool.TryGet(second, out var entity));
        entity.Position = new(2, 0, 0);
        scene.Draw(renderer);
        Assert.True(Assert.Single(renderer.Updates).Instance.Visible);
    }

    [Fact]
    public void SpawnRestoresThePrototypeTransformAndShowsACopyOfAHiddenPrototype()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var prototype = scene.Add(Primitives.Box(new(1, 2, 3)));
        scene.Attach(prototype, Primitives.Sphere(0.5f), new(1, 0, 0));
        prototype.Orientation = QuarterYaw;
        prototype.Scale = new(2);
        prototype.Visible = false;
        var pool = new EntityPool(scene, prototype, 1);
        scene.Initialize(renderer);
        var captured = prototype.Orientation;

        // Later prototype changes do not affect the captured pose.
        prototype.Scale = new(7);

        Assert.True(pool.TrySpawn(new(10, 0, 0), out var first));
        Assert.True(pool.TryGet(first, out var entity));
        Assert.True(entity.Visible);
        Assert.Equal(new Vector3(2), entity.Scale);
        entity.Scale = new(5);
        entity.Orientation = Quaternion.Identity;
        entity.Visible = false;
        Assert.True(pool.Despawn(first));

        Assert.True(pool.TrySpawn(new(20, 0, 0), out _));
        Assert.True(entity.Visible);
        Assert.Equal(new Vector3(20, 0, 0), entity.Position);
        Assert.Equal(captured, entity.Orientation);
        Assert.Equal(new Vector3(2), entity.Scale);

        renderer.Updates.Clear();
        scene.Draw(renderer);
        var body = Assert.Single(renderer.Updates, u => u.Handle == renderer.Batches[0].Handle && u.Index == 1);
        var sphere = Assert.Single(renderer.Updates, u => u.Handle == renderer.Batches[1].Handle && u.Index == 1);
        Assert.Equal(new Vector3(2, 4, 6), body.Instance.Scale);
        Assert.True(sphere.Instance.Visible);
        Assert.Equal(new Vector3(2), sphere.Instance.Scale);
        Assert.True(Vector3.Distance(new(20, 0, -2), sphere.Instance.Position) < 1e-5f);
    }

    [Fact]
    public void FullPoolAndInvalidPositionDoNotConsumeCopies()
    {
        var scene = new GameScene();
        var pool = new EntityPool(scene, scene.Add(Primitives.Cube()), 1);
        scene.Seal();

        Assert.Throws<ArgumentOutOfRangeException>(() => pool.TrySpawn(new(float.NaN, 0, 0), out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.TrySpawn(new(0, float.PositiveInfinity, 0), out _));
        Assert.Equal(0, pool.ActiveCount);

        Assert.True(pool.TrySpawn(Vector3.One, out _));
        Assert.False(pool.TrySpawn(Vector3.Zero, out var rejected));
        Assert.False(rejected.IsValid);
        Assert.Equal(1, pool.ActiveCount);
    }

    [Fact]
    public void StaleHandlesNeverReachTheNextSpawn()
    {
        var scene = new GameScene();
        var pool = new EntityPool(scene, scene.Add(Primitives.Cube()), 1);
        scene.Seal();

        Assert.True(pool.TrySpawn(Vector3.Zero, out var stale));
        Assert.True(pool.TryGet(stale, out var entity));
        Assert.True(pool.Despawn(stale));
        Assert.False(entity.Visible);
        Assert.False(pool.Despawn(stale));

        Assert.True(pool.TrySpawn(Vector3.One, out var current));
        Assert.False(pool.TryGet(stale, out var missing));
        Assert.False(missing.IsValid);
        Assert.False(pool.Despawn(stale));
        Assert.False(pool.Despawn(default));
        Assert.False(pool.Despawn(SlotHandle.Invalid));
        Assert.True(entity.Visible);
        Assert.True(pool.TryGet(current, out _));
    }

    [Fact]
    public void ClearReleasesEveryCopyAndKeepsOldHandlesStale()
    {
        var scene = new GameScene();
        var pool = new EntityPool(scene, scene.Add(Primitives.Cube()), 3);
        scene.Seal();
        Assert.True(pool.TrySpawn(Vector3.Zero, out var released));
        Assert.True(pool.Despawn(released));
        var handles = new SlotHandle[2];
        var entities = new Entity[2];
        for (int i = 0; i < handles.Length; i++)
        {
            Assert.True(pool.TrySpawn(new(i, 0, 0), out handles[i]));
            Assert.True(pool.TryGet(handles[i], out entities[i]));
        }

        pool.Clear();

        Assert.Equal(0, pool.ActiveCount);
        Assert.All(entities, entity => Assert.False(entity.Visible));
        for (int i = 0; i < 3; i++)
            Assert.True(pool.TrySpawn(Vector3.Zero, out _));
        Assert.False(pool.TryGet(released, out _));
        Assert.All(handles, handle => Assert.False(pool.TryGet(handle, out _)));
        Assert.All(handles, handle => Assert.False(pool.Despawn(handle)));
        Assert.Equal(3, pool.ActiveCount);
    }

    [Fact]
    public void SpawnDespawnClearAndCopyTransformsAllocateZeroBytes()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var prototype = scene.Add(Primitives.Cube());
        scene.Attach(prototype, Primitives.Sphere(0.5f), new(0, 1, 0));
        var pool = new EntityPool(scene, prototype, 8);
        scene.Initialize(renderer);
        renderer.Updates.EnsureCapacity(64);
        // Warm up without writing any non-default transform, which must already be reserved.
        Cycle(0, rotate: false);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1; i <= 2000; i++)
            Cycle(i, rotate: true);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);

        void Cycle(int i, bool rotate)
        {
            renderer.Updates.Clear();
            pool.TrySpawn(new(i, 0, 0), out var first);
            pool.TrySpawn(new(i, 1, 0), out _);
            pool.TryGet(first, out var entity);
            if (rotate)
            {
                entity.Orientation = QuarterYaw;
                entity.Scale = new(2);
            }
            scene.Draw(renderer);
            pool.Despawn(first);
            pool.Clear();
            scene.Draw(renderer);
        }
    }
}
