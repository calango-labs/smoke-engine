using Smoke.Core;
using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

public sealed class JobCoordinatorPhysicsTests
{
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
