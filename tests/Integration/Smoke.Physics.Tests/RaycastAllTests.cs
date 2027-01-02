using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

public sealed class RaycastAllTests
{
    [Fact]
    public void EveryColliderOnTheRayCountsOnceNearestFirst()
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        foreach (var z in (ReadOnlySpan<float>)[9f, 3f, 12f, 6f])
            world.AddStaticBox(new(4f, 4f, 0.4f), new(0f, 0f, z));
        world.AddStaticBox(new(4f, 4f, 0.4f), new(10f, 0f, 4f));
        var body = world.AddDynamicBox(Vector3.One, new(0f, 0f, 7.5f), 5f);
        // Two parallel sheets in one mesh: one collider, met at the nearer sheet.
        Vector3[] sheets = [new(-2f, -2f, 1f), new(2f, -2f, 1f), new(0f, 3f, 1f), new(-2f, -2f, 14f), new(2f, -2f, 14f), new(0f, 3f, 14f)];
        world.AddStaticMesh(sheets, [0, 1, 2, 2, 1, 0, 3, 4, 5, 5, 4, 3], Vector3.Zero, Quaternion.Identity);

        Span<PhysicsRayHit> hits = [];
        Assert.Equal(0, world.RaycastAll(default, Vector3.UnitZ, 20f, CollisionLayer.All, hits));
        hits = new PhysicsRayHit[8];
        var count = world.RaycastAll(default, Vector3.UnitZ * 3f, 20f, CollisionLayer.All, hits);
        float[] expected = [1f, 2.8f, 5.8f, 7f, 8.8f, 11.8f];
        Assert.Equal(expected.Length, count);
        for (var i = 0; i < count; i++)
        {
            Assert.Equal(expected[i], hits[i].Distance, 1e-3f);
            Assert.Equal(expected[i], hits[i].Position.Z, 1e-3f);
            Assert.Equal(i == 3 ? body : null, hits[i].Body);
        }
        Assert.Equal(-1f, hits[1].Normal.Z, 1e-3f);

        // The closest hit is the one that Raycast finds, and a short buffer keeps the nearest.
        Assert.True(world.Raycast(default, Vector3.UnitZ, 20f, CollisionLayer.All, out var closest));
        Assert.Equal(closest, hits[0]);
        Assert.Equal(3, world.RaycastAll(default, Vector3.UnitZ, 20f, CollisionLayer.All, hits[..3]));
        Assert.Equal(5.8f, hits[2].Distance, 1e-3f);
        Assert.Equal(2, world.RaycastAll(default, Vector3.UnitZ, 4f, CollisionLayer.All, hits));
        Assert.Equal(1, world.RaycastAll(default, Vector3.UnitZ, 20f, CollisionLayer.WorldDynamic, hits));
        Assert.Equal(0, world.RaycastAll(default, -Vector3.UnitZ, 20f, CollisionLayer.All, hits));
        Assert.Throws<ArgumentException>(() => world.RaycastAll(default, Vector3.Zero, 1f, CollisionLayer.All, new PhysicsRayHit[1]));

        var large = new PhysicsRayHit[200];
        world.RaycastAll(default, Vector3.UnitZ, 20f, CollisionLayer.All, large);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            world.RaycastAll(default, Vector3.UnitZ, 20f, CollisionLayer.All, hits);
            count = world.RaycastAll(default, Vector3.UnitZ, 20f, CollisionLayer.All, large);
        }
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(6, count);
    }

    [Fact]
    public void ManyCollidersInAnyOrderKeepTheNearest()
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        var random = new Random(4);
        foreach (var z in Enumerable.Range(1, 100).OrderBy(_ => random.Next()))
            world.AddStaticBox(new(1f, 1f, 0.2f), new(0f, 0f, z));
        var hits = new PhysicsRayHit[100];
        foreach (var capacity in (ReadOnlySpan<int>)[1, 7, 64, 65, 100])
        {
            Assert.Equal(capacity, world.RaycastAll(default, Vector3.UnitZ, 200f, CollisionLayer.All, hits.AsSpan(0, capacity)));
            for (var i = 0; i < capacity; i++)
                Assert.Equal(i + 0.9f, hits[i].Distance, 1e-3f);
        }
    }
}