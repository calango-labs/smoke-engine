using Smoke.Core;
using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

public sealed class JobCoordinatorPhysicsTests
{
    [Fact]
    public void RaycastBatchProcessesEveryRayWhenCoordinatorIsBusy()
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 4);
        world.AddStaticBox(new(10, 1, 10), new(0, -0.5f, 0));
        var rays = new PhysicsWorld.RayInput[1025];
        var hits = new PhysicsRayHit[rays.Length];
        var mask = new bool[rays.Length];
        Array.Fill(rays, new PhysicsWorld.RayInput(Vector3.UnitY, -Vector3.UnitY, 5f, CollisionLayer.All));
        Assert.Equal(rays.Length, world.RaycastBatch(rays, hits, mask));

        Array.Fill(rays, new PhysicsWorld.RayInput(Vector3.UnitY, Vector3.UnitY, 5f, CollisionLayer.All));
        int count = -1;
        world.JobCoordinator.DispatchWorkers(2, worker =>
        {
            if (worker == 0)
                count = world.RaycastBatch(rays, hits, mask);
        });

        Assert.Equal(0, count);
        Assert.All(mask, value => Assert.False(value));
        Assert.All(hits, hit => Assert.Equal(default, hit));
    }

    [Fact]
    public void PhysicsWorld_UsesSharedJobCoordinator_WithoutDisposingIt()
    {
        using var coordinator = new JobCoordinator(workerCount: 2);
        using (var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), jobCoordinator: coordinator))
        {
            Assert.Same(coordinator, world.JobCoordinator);
            Assert.Equal(2, world.WorkerThreadCount);

            for (var i = 0; i < 80; i++)
                world.AddDynamicBox(new Vector3(0.5f), new Vector3(i * 2f, 5f, 0f), Quaternion.Identity, 1f);

            world.Step(1f / 60f);
        }

        // Caller-owned JobCoordinator must remain usable after PhysicsWorld is disposed.
        var sum = 0;
        coordinator.DispatchWorkers(2, _ => Interlocked.Increment(ref sum));
        Assert.Equal(2, sum);
    }
}
