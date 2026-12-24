using System.Numerics;
using Xunit;

namespace Smoke.Navigation.Tests;

public sealed class NavMeshAsyncUpdaterTests
{
    [Fact]
    public void AsyncUpdaterExecutesDynamicObstacleRebakeBatchesOffThread()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(32f, 1f, 32f), Quaternion.Identity);

        var world = NavMeshWorld.BuildTiled(geometry, NavMeshBuildSettings.HumanoidDefault);
        Assert.True(world.SupportsDynamicObstacles);

        using var updater = new NavMeshAsyncUpdater(world);

        var obstacle = world.AddBoxObstacle(new Vector3(0f, 0.5f, 0f), new Vector3(2f, 1.5f, 2f));
        Assert.True(obstacle.IsValid);

        // Pump background update batches until all dirty tiles settle
        for (var attempt = 0; attempt < 8 && (!updater.LastBatchCompletedAll || updater.CompletedUpdateBatches == 0); attempt++)
        {
            if (updater.TryScheduleUpdate(maxUpdatesPerBatch: 4))
                updater.WaitForIdle();
        }

        Assert.False(updater.IsUpdating);
        Assert.True(updater.CompletedUpdateBatches >= 1);
        Assert.True(updater.LastBatchCompletedAll);

        var query = world.CreateQuery();
        Span<Vector3> path = stackalloc Vector3[32];
        var count = query.FindPath(new Vector3(-8f, 0f, 0f), new Vector3(8f, 0f, 0f), path, new Vector3(2f, 4f, 2f), out var isPartial);
        Assert.False(isPartial);
        Assert.True(count >= 2);
    }
}
