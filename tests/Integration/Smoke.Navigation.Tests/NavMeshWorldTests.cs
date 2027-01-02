using System.Numerics;
using Xunit;

namespace Smoke.Navigation.Tests;

public sealed class NavMeshWorldTests
{
    private static readonly Vector3 DefaultHalfExtents = new(2f, 4f, 2f);

    [Fact]
    public void SoloNavMeshRoutesThroughDoorwayAroundWall()
    {
        var geometry = new NavMeshGeometryBuilder();
        // 20m x 20m walkable floor at Y = 0
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 1f, 20f), Quaternion.Identity);
        // Wall along Z = 0 with a 2.4m doorway centered at X = 4.0 (gap [2.8, 5.2])
        geometry.AddBox(new Vector3(-3.6f, 1.4f, 0f), new Vector3(12.8f, 2.8f, 0.6f), Quaternion.Identity);
        geometry.AddBox(new Vector3(7.6f, 1.4f, 0f), new Vector3(4.8f, 2.8f, 0.6f), Quaternion.Identity);

        var world = NavMeshWorld.BuildSolo(geometry, NavMeshBuildSettings.HumanoidDefault);
        Assert.False(world.IsEmpty);
        Assert.False(world.SupportsDynamicObstacles);

        var query = world.CreateQuery();
        Span<Vector3> waypoints = stackalloc Vector3[32];
        var start = new Vector3(-3f, 0f, -5f);
        var goal = new Vector3(-3f, 0f, 5f);

        var count = query.FindPath(start, goal, waypoints, DefaultHalfExtents, out var isPartial);
        Assert.False(isPartial);
        Assert.True(count >= 3, $"Expected detour path with >=3 waypoints through doorway, got {count}.");

        var routedThroughDoorway = false;
        for (var i = 0; i < count; i++)
        {
            var wp = waypoints[i];
            if (wp.X > 2.4f && wp.X < 5.6f && MathF.Abs(wp.Z) < 1.5f)
                routedThroughDoorway = true;
            Assert.False(wp.X < 2.4f && MathF.Abs(wp.Z) < 0.25f, $"Waypoint {wp} cuts through the solid wall.");
        }
        Assert.True(routedThroughDoorway, "Path should route through the doorway at X=4.");

        Assert.True(query.TryRaycast(start, goal, DefaultHalfExtents, out var hitFraction, out var hitNormal));
        Assert.InRange(hitFraction, 0.1f, 0.9f);
        Assert.True(hitNormal.LengthSquared() > 0.25f);
    }

    [Fact]
    public void SoloNavMeshClimbsMultiLevelRamp()
    {
        var geometry = new NavMeshGeometryBuilder();
        // Lower floor [-10, 10] x [-10, 0] at Y = 0
        geometry.AddBox(new Vector3(0f, -0.5f, -5f), new Vector3(20f, 1f, 10f), Quaternion.Identity);
        // Upper platform [-10, 10] x [5, 13] with top surface at Y = 2.5
        geometry.AddBox(new Vector3(0f, 2.0f, 9f), new Vector3(20f, 1f, 8f), Quaternion.Identity);

        // Ramp from (X in [1, 5], Z = -0.2, Y = 0) up to (X in [1, 5], Z = 5.2, Y = 2.5)
        ReadOnlySpan<Vector3> rampVerts =
        [
            new Vector3(1f, 0f, -0.2f),
            new Vector3(5f, 0f, -0.2f),
            new Vector3(5f, 2.5f, 5.2f),
            new Vector3(1f, 2.5f, 5.2f),
        ];
        ReadOnlySpan<int> rampIndices = [0, 2, 1, 0, 3, 2];
        geometry.AddTriangles(rampVerts, rampIndices);

        var world = NavMeshWorld.BuildSolo(geometry, NavMeshBuildSettings.HumanoidDefault);
        Assert.False(world.IsEmpty);

        var query = world.CreateQuery();
        Span<Vector3> waypoints = stackalloc Vector3[32];
        var start = new Vector3(-4f, 0f, -5f);
        var goal = new Vector3(-4f, 2.5f, 9f);

        var count = query.FindPath(start, goal, waypoints, DefaultHalfExtents, out var isPartial);
        Assert.False(isPartial);
        Assert.True(count >= 3, $"Expected multi-level path via ramp, got {count} waypoints.");
        Assert.InRange(waypoints[0].Y, -0.4f, 0.4f);
        Assert.InRange(waypoints[count - 1].Y, 2.1f, 2.9f);
    }

    [Fact]
    public void TiledNavMeshDynamicObstacleForcesDetourAndRestores()
    {
        var geometry = new NavMeshGeometryBuilder();
        // 24m x 24m walkable floor at Y = 0
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(24f, 1f, 24f), Quaternion.Identity);
        // Wall along Z = 0 with two 3.0m doorways: Doorway A at X=0 ([-1.5, 1.5]) and Doorway B at X=7 ([5.5, 8.5])
        geometry.AddBox(new Vector3(-6.75f, 1.4f, 0f), new Vector3(10.5f, 2.8f, 0.6f), Quaternion.Identity);
        geometry.AddBox(new Vector3(3.5f, 1.4f, 0f), new Vector3(4.0f, 2.8f, 0.6f), Quaternion.Identity);
        geometry.AddBox(new Vector3(10.25f, 1.4f, 0f), new Vector3(3.5f, 2.8f, 0.6f), Quaternion.Identity);

        var world = NavMeshWorld.BuildTiled(geometry, NavMeshBuildSettings.HumanoidDefault, maxObstacles: 32);
        Assert.False(world.IsEmpty);
        Assert.True(world.SupportsDynamicObstacles);

        var query = world.CreateQuery();
        Span<Vector3> waypoints = stackalloc Vector3[32];
        var start = new Vector3(0f, 0f, -6f);
        var goal = new Vector3(0f, 0f, 6f);

        // 1. Open Doorway A -> direct route around X = 0
        var openCount = query.FindPath(start, goal, waypoints, DefaultHalfExtents, out var openPartial);
        Assert.False(openPartial);
        Assert.True(openCount >= 2);
        for (var i = 0; i < openCount; i++)
            Assert.True(waypoints[i].X < 2.0f, $"Initial path should stay near Doorway A, got X={waypoints[i].X}.");

        // 2. Block Doorway A dynamically -> detour through Doorway B (X ~ 7)
        var obstacleId = world.AddBoxObstacle(new Vector3(0f, 1.2f, 0f), new Vector3(1.8f, 1.5f, 0.8f));
        Assert.True(obstacleId.IsValid);
        Assert.True(world.UpdateDynamicObstacles(maxUpdates: 32));

        var blockedCount = query.FindPath(start, goal, waypoints, DefaultHalfExtents, out var blockedPartial);
        Assert.False(blockedPartial);
        Assert.True(blockedCount >= 3);
        var usedDoorwayB = false;
        for (var i = 0; i < blockedCount; i++)
        {
            if (waypoints[i].X > 4.5f)
                usedDoorwayB = true;
        }
        Assert.True(usedDoorwayB, "Blocking Doorway A must force a detour through Doorway B.");

        // 3. Remove obstacle -> restore direct Doorway A route
        world.RemoveObstacle(obstacleId);
        Assert.True(world.UpdateDynamicObstacles(maxUpdates: 32));

        var restoredCount = query.FindPath(start, goal, waypoints, DefaultHalfExtents, out var restoredPartial);
        Assert.False(restoredPartial);
        Assert.True(restoredCount >= 2);
        for (var i = 0; i < restoredCount; i++)
            Assert.True(waypoints[i].X < 2.0f, $"Restored path should return to Doorway A, got X={waypoints[i].X}.");
    }

    [Theory]
    [InlineData(0.3f)]
    [InlineData(0.6f)]
    public void PathsKeepTheAgentRadiusFromObstacles(float radius)
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(30f, 1f, 30f), Quaternion.Identity);
        var world = NavMeshWorld.BuildTiled(geometry, NavMeshBuildSettings.HumanoidDefault with { AgentRadius = radius, CellSize = 0.1f });
        world.AddBoxObstacle(new(0f, 0.5f, 0f), new(2f, 1f, 0.5f));
        world.AddCylinderObstacle(new(0f, 0f, 6f), 1f, 2f);
        while (!world.UpdateDynamicObstacles()) { }
        var query = world.CreateQuery();
        Span<Vector3> path = stackalloc Vector3[32];
        foreach (var z in (ReadOnlySpan<float>)[0f, 6f])
        {
            var count = query.FindPath(new(0.2f, 0f, z - 2.9f), new(0.2f, 0f, z + 2.9f), path, DefaultHalfExtents, out var partial);
            Assert.False(partial);
            Assert.True(count > 2);
            for (var i = 1; i < count; i++)
                for (var t = 0f; t <= 1f; t += 0.01f)
                {
                    var point = Vector3.Lerp(path[i - 1], path[i], t) - new Vector3(0f, 0f, z);
                    var gap = z == 0f ? new Vector2(MathF.Max(0f, MathF.Abs(point.X) - 2f), MathF.Max(0f, MathF.Abs(point.Z) - 0.5f)).Length()
                        : new Vector2(point.X, point.Z).Length() - 1f;
                    // The edge follows the cells and is simplified by about one of them.
                    Assert.True(gap > radius - 0.2f, $"{gap} m from the obstacle at {point}");
                }
        }
    }

    [Fact]
    public void NearestPointAndDeterministicRandomPointAroundCircle()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 1f, 20f), Quaternion.Identity);
        var world = NavMeshWorld.BuildSolo(geometry, NavMeshBuildSettings.HumanoidDefault);
        var query = world.CreateQuery();

        Assert.True(query.TryFindNearestPoint(new Vector3(2f, 2.5f, -3f), DefaultHalfExtents, out var nearest));
        Assert.InRange(nearest.X, 1.7f, 2.3f);
        Assert.InRange(nearest.Y, -0.3f, 0.3f);
        Assert.InRange(nearest.Z, -3.3f, -2.7f);

        uint seed1 = 12345u;
        uint seed2 = 12345u;
        Assert.True(query.TryFindRandomPointAroundCircle(Vector3.Zero, 6f, DefaultHalfExtents, ref seed1, out var p1));
        Assert.True(query.TryFindRandomPointAroundCircle(Vector3.Zero, 6f, DefaultHalfExtents, ref seed2, out var p2));
        Assert.Equal(p1, p2);
        Assert.Equal(seed1, seed2);
        Assert.True(new Vector2(p1.X, p1.Z).Length() <= 6.5f);
    }

    [Fact]
    public void QueryHotPathAllocationBudget()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(24f, 1f, 24f), Quaternion.Identity);
        geometry.AddBox(new Vector3(-4f, 1.4f, 0f), new Vector3(12f, 2.8f, 0.6f), Quaternion.Identity);

        var world = NavMeshWorld.BuildTiled(geometry, NavMeshBuildSettings.HumanoidDefault);
        var query = world.CreateQuery();
        Span<Vector3> waypoints = stackalloc Vector3[16];
        var start = new Vector3(-4f, 0f, -6f);
        var goal = new Vector3(-4f, 0f, 6f);

        // Warmup
        _ = query.FindPath(start, goal, waypoints, DefaultHalfExtents);
        _ = query.TryFindNextWaypoint(start, goal, DefaultHalfExtents, out _);
        _ = query.TryRaycast(start, goal, DefaultHalfExtents, out _, out _);
        uint rng = 42u;
        _ = query.TryFindRandomPointAroundCircle(start, 4f, DefaultHalfExtents, ref rng, out _);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 500; i++)
        {
            var n = query.FindPath(start, goal, waypoints, DefaultHalfExtents);
            Assert.True(n >= 2);
            Assert.True(query.TryFindNextWaypoint(start, goal, DefaultHalfExtents, out _, NavMeshFilterConfig.IgnoreHazards));
            Assert.True(query.TryFindRandomPointAroundCircle(start, 4f, DefaultHalfExtents, ref rng, out _));
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated == 0, $"Expected 0 allocated bytes across 500 NavMesh queries, measured {allocated} bytes.");
    }

    [Fact]
    public void ObstaclesThatComeAndGoReuseTheDecompressedTile()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(15f, 1f, 15f), Quaternion.Identity);
        var world = NavMeshWorld.BuildTiled(geometry, NavMeshBuildSettings.HumanoidDefault with { CellSize = 0.15f, TileSize = 100 });
        Cycle();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10; i++)
            Cycle();
        // One tile changes twice. Without reuse, its 30 KB of cells come on top each time.
        var perChange = (GC.GetAllocatedBytesForCurrentThread() - before) / 20;
        Assert.InRange(perChange, 0, 65_000);

        void Cycle()
        {
            var obstacle = world.AddBoxObstacle(new(0f, 0.8f, 0f), new(1f, 0.8f, 2.3f));
            while (!world.UpdateDynamicObstacles()) { }
            world.RemoveObstacle(obstacle);
            while (!world.UpdateDynamicObstacles()) { }
        }
    }

    /// <summary>A pillar field that makes long routes expand many more polygons than short ones.</summary>
    private static NavMeshWorld BuildPillarField()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(80f, 1f, 80f), Quaternion.Identity);
        for (var x = 0; x < 10; x++)
        {
            for (var z = 0; z < 10; z++)
                geometry.AddBox(new Vector3(-36f + x * 8f, 1.5f, -36f + z * 8f), new Vector3(2f, 3f, 2f), Quaternion.Identity);
        }
        // A raised island that no route from the floor reaches.
        geometry.AddBox(new Vector3(0f, 9.5f, 60f), new Vector3(8f, 1f, 8f), Quaternion.Identity);
        return NavMeshWorld.BuildTiled(geometry, NavMeshBuildSettings.HumanoidDefault);
    }

    /// <summary>A strip of floor along X with pillars and a raised goal platform that no route reaches.</summary>
    private static NavMeshQuery BuildStripWithUnreachableGoal(float length)
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(length * 0.5f, -0.5f, 0f), new Vector3(length, 1f, 24f), Quaternion.Identity);
        for (var x = 8f; x < length; x += 8f)
            geometry.AddBox(new Vector3(x, 1.5f, 0f), new Vector3(2f, 3f, 2f), Quaternion.Identity);
        geometry.AddBox(new Vector3(20f, 9.5f, 0f), new Vector3(6f, 1f, 6f), Quaternion.Identity);
        return NavMeshWorld.BuildTiled(geometry, NavMeshBuildSettings.HumanoidDefault).CreateQuery();
    }

    [Fact]
    public void UnreachableGoalCostDoesNotGrowWithTheLoadedWorld()
    {
        Span<Vector3> waypoints = stackalloc Vector3[16];
        var start = new Vector3(4f, 0f, 6f);
        var goal = new Vector3(20f, 10f, 0f);

        var near = BuildStripWithUnreachableGoal(120f);
        Assert.True(near.FindPath(start, goal, waypoints, DefaultHalfExtents, out var nearPartial) > 0);
        var far = BuildStripWithUnreachableGoal(360f);
        Assert.True(far.FindPath(start, goal, waypoints, DefaultHalfExtents, out var farPartial) > 0);

        Assert.True(nearPartial && farPartial, "The platform must stay out of reach.");
        Assert.True(near.LastVisitedNodes > 0);
        Assert.Equal(near.LastVisitedNodes, far.LastVisitedNodes);
    }

    [Fact]
    public void ReachableGoalBehindALongWallKeepsItsFullDetour()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(100f, 1f, 24f), Quaternion.Identity);
        // The only opening is 40 m away from both ends of the route.
        geometry.AddBox(new Vector3(-6f, 1.4f, 0f), new Vector3(92f, 2.8f, 0.6f), Quaternion.Identity);
        var query = NavMeshWorld.BuildTiled(geometry, NavMeshBuildSettings.HumanoidDefault).CreateQuery();
        Span<Vector3> waypoints = stackalloc Vector3[32];

        var count = query.FindPath(new Vector3(0f, 0f, -4f), new Vector3(0f, 0f, 4f), waypoints, DefaultHalfExtents, out var isPartial);

        Assert.False(isPartial, "A detour within the search box must still reach the goal.");
        Assert.True(count >= 3, $"Expected a route around the wall, got {count} waypoints.");
        Assert.True(waypoints[1].X > 38f, "The route must go through the far opening.");
    }

    private static long MeasureRecordSearch(NavMeshQuery query)
    {
        Span<Vector3> waypoints = stackalloc Vector3[16];
        // A short route first, so the measured route is a new record for the node pool.
        query.FindPath(new Vector3(-38f, 0f, -38f), new Vector3(-34f, 0f, -38f), waypoints, DefaultHalfExtents);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var count = query.FindPath(new Vector3(-38f, 0f, -38f), new Vector3(38f, 0f, 38f), waypoints, DefaultHalfExtents);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(count > 0, "The long route must resolve.");
        return allocated;
    }

    [Fact]
    public void RecordSearchAllocatesWithoutPrewarm()
    {
        // Guards the premise of Prewarm: DotRecast grows its node pool on record searches.
        Assert.True(MeasureRecordSearch(BuildPillarField().CreateQuery()) > 0);
    }

    [Fact]
    public void PrewarmedQueryRunsRecordSearchesWithoutAllocating()
    {
        var query = BuildPillarField().CreateQuery();
        var reservedNodes = query.Prewarm();

        Assert.True(reservedNodes > 0, "Prewarm must reserve nodes for the walkable floor.");
        var allocated = MeasureRecordSearch(query);
        Assert.True(allocated == 0, $"Expected a prewarmed record search to allocate 0 bytes, measured {allocated}.");
    }

    [Fact]
    public void PrewarmOnAnEmptyNavMeshIsANoOp()
    {
        var query = NavMeshWorld.BuildSolo(new NavMeshGeometryBuilder(), NavMeshBuildSettings.HumanoidDefault).CreateQuery();
        Assert.Equal(0, query.Prewarm());
    }

    [Fact]
    public void RepeatedPrewarmReusesItsBuffers()
    {
        var query = BuildPillarField().CreateQuery();
        query.Prewarm();

        var before = GC.GetAllocatedBytesForCurrentThread();
        query.Prewarm();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated == 0, $"Expected a repeated Prewarm on an unchanged NavMesh to allocate 0 bytes, measured {allocated}.");
    }

    [Fact]
    public void PrewarmAfterObstacleCarvingCoversTheSplitRegions()
    {
        // Gates carve tiles after the first prewarm and split polygons, so a region can grow past the first size.
        var world = BuildPillarField();
        var query = world.CreateQuery();
        query.Prewarm();

        for (var x = 0; x < 4; x++)
            world.AddBoxObstacle(new Vector3(-30f + x * 16f, 1f, 4f), new Vector3(1.5f, 1f, 0.4f), yRadians: 0.6f * x);
        Assert.True(world.UpdateDynamicObstacles(maxUpdates: 64));
        query.Prewarm();

        var allocated = MeasureRecordSearch(query);
        Assert.True(allocated == 0, $"Expected a record search after re-prewarm to allocate 0 bytes, measured {allocated}.");
    }

    [Fact]
    public void TiledNavMeshRoundTripsThroughZstandardCookedStreamWithDynamicObstacles()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(24f, 1f, 24f), Quaternion.Identity);
        geometry.AddBox(new Vector3(-6.75f, 1.4f, 0f), new Vector3(10.5f, 2.8f, 0.6f), Quaternion.Identity);
        geometry.AddBox(new Vector3(3.5f, 1.4f, 0f), new Vector3(4.0f, 2.8f, 0.6f), Quaternion.Identity);
        geometry.AddBox(new Vector3(10.25f, 1.4f, 0f), new Vector3(3.5f, 2.8f, 0.6f), Quaternion.Identity);

        var original = NavMeshWorld.BuildTiled(geometry, NavMeshBuildSettings.HumanoidDefault, maxObstacles: 32);
        var cookedBytes = original.SaveTiledToBytes();
        Assert.True(cookedBytes.Length > 8);

        var loaded = NavMeshWorld.LoadTiled(cookedBytes);
        Assert.False(loaded.IsEmpty);
        Assert.True(loaded.SupportsDynamicObstacles);

        var query = loaded.CreateQuery();
        Span<Vector3> waypoints = stackalloc Vector3[32];
        var start = new Vector3(0f, 0f, -6f);
        var goal = new Vector3(0f, 0f, 6f);

        // Initial path through Doorway A (X ~ 0)
        var openCount = query.FindPath(start, goal, waypoints, DefaultHalfExtents, out var openPartial);
        Assert.False(openPartial);
        Assert.True(openCount >= 2);
        for (var i = 0; i < openCount; i++)
            Assert.True(waypoints[i].X < 2.0f, $"Initial loaded path should stay near Doorway A, got X={waypoints[i].X}.");

        // Dynamic obstacle works on the loaded .smnav world without re-baking Recast.
        var obstacleId = loaded.AddBoxObstacle(new Vector3(0f, 1.2f, 0f), new Vector3(1.8f, 1.5f, 0.8f));
        Assert.True(loaded.UpdateDynamicObstacles(maxUpdates: 32));

        var blockedCount = query.FindPath(start, goal, waypoints, DefaultHalfExtents, out var blockedPartial);
        Assert.False(blockedPartial);
        var usedDoorwayB = false;
        for (var i = 0; i < blockedCount; i++)
        {
            if (waypoints[i].X > 4.5f)
                usedDoorwayB = true;
        }
        Assert.True(usedDoorwayB, "Loaded .smnav world should detour through Doorway B after adding dynamic obstacle.");

        loaded.RemoveObstacle(obstacleId);
        Assert.True(loaded.UpdateDynamicObstacles(maxUpdates: 32));
        var restoredCount = query.FindPath(start, goal, waypoints, DefaultHalfExtents, out var restoredPartial);
        Assert.False(restoredPartial);
        Assert.True(restoredCount >= 2);
        for (var i = 0; i < restoredCount; i++)
            Assert.True(waypoints[i].X < 2.0f, $"Restored loaded path should return to Doorway A, got X={waypoints[i].X}.");
    }

    [Fact]
    public void FailedProjectionClearsLastVisitedNodes()
    {
        var query = BuildStripWithUnreachableGoal(120f);
        Span<Vector3> waypoints = stackalloc Vector3[16];
        var start = new Vector3(4f, 0f, 6f);
        query.FindPath(start, new Vector3(20f, 10f, 0f), waypoints, DefaultHalfExtents);
        Assert.True(query.LastVisitedNodes > 0);

        Assert.Equal(0, query.FindPath(start, new Vector3(500f, 0f, 0f), waypoints, DefaultHalfExtents));
        Assert.Equal(0, query.LastVisitedNodes);
    }

    [Fact]
    public void SoloNavMeshUnreachableGoalIsBoundedByMaxSearchNodes()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(80f, 1f, 80f), Quaternion.Identity);
        for (var x = -32f; x <= 32f; x += 8f)
        {
            for (var z = -32f; z <= 32f; z += 8f)
                geometry.AddBox(new Vector3(x, 1.5f, z), new Vector3(2f, 3f, 2f), Quaternion.Identity);
        }
        geometry.AddBox(new Vector3(12f, 9.5f, 12f), new Vector3(6f, 1f, 6f), Quaternion.Identity);

        var world = NavMeshWorld.BuildSolo(geometry, NavMeshBuildSettings.HumanoidDefault);
        var query = world.CreateQuery();
        Span<Vector3> waypoints = stackalloc Vector3[32];
        var start = new Vector3(-28f, 0f, -28f);
        var goal = new Vector3(12f, 10f, 12f);

        query.MaxSearchNodes = 512;
        Assert.True(query.FindPath(start, goal, waypoints, DefaultHalfExtents, out var widePartial) > 0);
        var wideNodes = query.LastVisitedNodes;

        query.MaxSearchNodes = 32;
        Assert.True(query.FindPath(start, goal, waypoints, DefaultHalfExtents, out var tightPartial) > 0);
        var tightNodes = query.LastVisitedNodes;

        Assert.True(widePartial && tightPartial, "The raised goal must remain unreachable.");
        Assert.True(wideNodes > tightNodes, $"Expected tight iteration budget ({tightNodes}) to visit fewer nodes than wide budget ({wideNodes}).");
    }

    [Fact]
    public void CustomDetourMarginUnlocksLongDetourAndClearsBoundsAfterward()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(160f, 1f, 24f), Quaternion.Identity);
        // The only opening is around X = 65 m (outside the default 48 m detour margin).
        geometry.AddBox(new Vector3(-10f, 1.4f, 0f), new Vector3(140f, 2.8f, 0.6f), Quaternion.Identity);
        var query = NavMeshWorld.BuildTiled(geometry, NavMeshBuildSettings.HumanoidDefault).CreateQuery();
        Span<Vector3> waypoints = stackalloc Vector3[32];

        query.FindPath(new Vector3(0f, 0f, -4f), new Vector3(0f, 0f, 4f), waypoints, DefaultHalfExtents, out var defaultPartial);
        Assert.True(defaultPartial, "Default 48 m margin should stop before the 65 m opening.");

        // Bounds from the previous query must not leak into subsequent queries far outside that box.
        Assert.True(query.TryFindNearestPoint(new Vector3(70f, 0f, 4f), DefaultHalfExtents, out _));
        Assert.False(query.TryRaycast(new Vector3(68f, 0f, -4f), new Vector3(68f, 0f, 4f), DefaultHalfExtents, out _, out _));

        query.DetourMarginMeters = 80f;
        var count = query.FindPath(new Vector3(0f, 0f, -4f), new Vector3(0f, 0f, 4f), waypoints, DefaultHalfExtents, out var widePartial);
        Assert.False(widePartial, "Expanded 80 m detour margin should reach the goal through the 65 m opening.");
        Assert.True(count >= 3);
        Assert.True(waypoints[1].X > 58f);

        Assert.Throws<ArgumentOutOfRangeException>(() => query.DetourMarginMeters = -1f);
        Assert.Throws<ArgumentOutOfRangeException>(() => query.DetourMarginMeters = float.NaN);
        Assert.Throws<ArgumentOutOfRangeException>(() => query.MaxSearchNodes = -1);
    }

    [Fact]
    public void PrewarmedBoundedAndExhaustedSearchesAllocateZeroBytes()
    {
        var query = BuildStripWithUnreachableGoal(240f);
        query.Prewarm();
        Span<Vector3> waypoints = stackalloc Vector3[16];
        var start = new Vector3(4f, 0f, 6f);
        var goal = new Vector3(20f, 10f, 0f);

        // Warm once for both spatial-bounded and iteration-budget-exhausted paths.
        query.MaxSearchNodes = 2048;
        query.FindPath(start, goal, waypoints, DefaultHalfExtents, out _);
        query.MaxSearchNodes = 16;
        query.FindPath(start, goal, waypoints, DefaultHalfExtents, out _);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 64; i++)
        {
            query.MaxSearchNodes = 2048;
            query.FindPath(start, goal, waypoints, DefaultHalfExtents, out var spatialPartial);
            Assert.True(spatialPartial);

            query.MaxSearchNodes = 16;
            query.FindPath(start, goal, waypoints, DefaultHalfExtents, out var budgetPartial);
            Assert.True(budgetPartial);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated == 0, $"Expected 0 allocated bytes across bounded/exhausted searches, measured {allocated}.");
    }

    [Fact]
    public void CreateQueryAppliesRequestedMaxNodesBudget()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(16f, 1f, 16f), Quaternion.Identity);
        var world = NavMeshWorld.BuildSolo(geometry, NavMeshBuildSettings.HumanoidDefault);

        var query = world.CreateQuery(512);
        Assert.Equal(512, query.MaxSearchNodes);
    }
}
