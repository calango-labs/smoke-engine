using System.Numerics;
using Xunit;

namespace Smoke.Navigation.Tests;

public sealed class NavMeshPathResultTests
{
    private static readonly Vector3 DefaultHalfExtents = new(2f, 4f, 2f);

    private static NavMeshWorld BuildDoorwayRoom()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 1f, 20f), Quaternion.Identity);
        geometry.AddBox(new Vector3(-3.6f, 1.4f, 0f), new Vector3(12.8f, 2.8f, 0.6f), Quaternion.Identity);
        geometry.AddBox(new Vector3(7.6f, 1.4f, 0f), new Vector3(4.8f, 2.8f, 0.6f), Quaternion.Identity);
        return NavMeshWorld.BuildSolo(geometry, NavMeshBuildSettings.HumanoidDefault);
    }

    [Fact]
    public void EmptyWorldAndEmptyDestinationReturnObservableOutcomesWithoutSearching()
    {
        var emptyWorld = NavMeshWorld.BuildSolo(new NavMeshGeometryBuilder(), NavMeshBuildSettings.HumanoidDefault);
        var emptyQuery = emptyWorld.CreateQuery();
        Span<Vector3> path = stackalloc Vector3[8];

        var emptyResult = emptyQuery.PlanPath(Vector3.Zero, new Vector3(5f, 0f, 0f), path, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.EmptyWorld, emptyResult.Status);
        Assert.Equal(NavMeshPathFlags.None, emptyResult.Flags);
        Assert.Equal(0, emptyResult.Count);
        Assert.Equal(0, emptyResult.VisitedNodes);
        Assert.False(emptyResult.HasPath);
        Assert.False(emptyResult.IsComplete);
        Assert.False(emptyResult.IsPartial);
        Assert.Null(emptyResult.ProjectedStart);
        Assert.Null(emptyResult.ProjectedGoal);

        var emptyDestOnEmptyWorld = emptyQuery.PlanPath(Vector3.Zero, new Vector3(5f, 0f, 0f), Span<Vector3>.Empty, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.EmptyWorld, emptyDestOnEmptyWorld.Status);
        Assert.Equal(0, emptyDestOnEmptyWorld.Count);

        var world = BuildDoorwayRoom();
        var query = world.CreateQuery();
        var destEmptyResult = query.PlanPath(new Vector3(-3f, 0f, -5f), new Vector3(-3f, 0f, 5f), Span<Vector3>.Empty, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.DestinationEmpty, destEmptyResult.Status);
        Assert.Equal(NavMeshPathFlags.None, destEmptyResult.Flags);
        Assert.Equal(0, destEmptyResult.Count);
        Assert.Equal(0, destEmptyResult.VisitedNodes);
        Assert.Null(destEmptyResult.ProjectedStart);
        Assert.Null(destEmptyResult.ProjectedGoal);
        Assert.Equal(0, query.LastVisitedNodes);

        var findCount = query.FindPath(new Vector3(-3f, 0f, -5f), new Vector3(-3f, 0f, 5f), Span<Vector3>.Empty, DefaultHalfExtents, out var findPartial);
        Assert.Equal(0, findCount);
        Assert.False(findPartial);
    }

    [Fact]
    public void ProjectionFailuresDistinguishStartVsGoalAndAllowWorldOrigin()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(12f, 1f, 12f), Quaternion.Identity);
        var world = NavMeshWorld.BuildSolo(geometry, NavMeshBuildSettings.HumanoidDefault);
        var query = world.CreateQuery();
        Span<Vector3> path = stackalloc Vector3[8];

        var offMesh = new Vector3(200f, 0f, 200f);

        var startFailed = query.PlanPath(offMesh, Vector3.Zero, path, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.StartProjectionFailed, startFailed.Status);
        Assert.Equal(0, startFailed.Count);
        Assert.Equal(0, startFailed.VisitedNodes);
        Assert.Null(startFailed.ProjectedStart);
        Assert.Null(startFailed.ProjectedGoal);

        // World origin (0,0,0) is a valid walkable position and must not be treated as a missing sentinel.
        var goalFailed = query.PlanPath(Vector3.Zero, offMesh, path, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.GoalProjectionFailed, goalFailed.Status);
        Assert.Equal(0, goalFailed.Count);
        Assert.Equal(0, goalFailed.VisitedNodes);
        Assert.NotNull(goalFailed.ProjectedStart);
        Assert.Null(goalFailed.ProjectedGoal);
        Assert.True(Vector3.Distance(Vector3.Zero, goalFailed.ProjectedStart!.Value) < 0.5f);

        // Start == Goal at world origin produces a complete path with terminal point.
        var samePoint = query.PlanPath(Vector3.Zero, Vector3.Zero, path[..1], DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.Complete, samePoint.Status);
        Assert.True(samePoint.IsComplete);
        Assert.True(samePoint.ReachedGoalPolygon);
        Assert.True(samePoint.ContainsTerminalPoint);
        Assert.False(samePoint.DestinationBufferTooSmall);
        Assert.Equal(1, samePoint.Count);
        Assert.NotNull(samePoint.ProjectedStart);
        Assert.NotNull(samePoint.ProjectedGoal);
    }

    [Fact]
    public void DestinationCapacitySweepDistinguishesTruncationFromExactFitAndPreservesSentinels()
    {
        var world = BuildDoorwayRoom();
        var query = world.CreateQuery();
        var start = new Vector3(-3f, 0f, -5f);
        var goal = new Vector3(-3f, 0f, 5f);

        var reference = new Vector3[64];
        var refResult = query.PlanPath(start, goal, reference, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.Complete, refResult.Status);
        Assert.True(refResult.Count >= 3, $"Expected >= 3 waypoints, got {refResult.Count}.");
        Assert.True(refResult.ReachedGoalPolygon);
        Assert.True(refResult.ContainsTerminalPoint);
        Assert.False(refResult.DestinationBufferTooSmall);
        Assert.False(refResult.InternalBufferTooSmall);
        Assert.NotNull(refResult.ProjectedGoal);
        Assert.True(Vector3.Distance(reference[refResult.Count - 1], refResult.ProjectedGoal!.Value) < 1e-3f);

        var n = refResult.Count;
        int[] capacities = [0, 1, 2, n - 1, n, n + 1, 300];
        var sentinel = new Vector3(float.NaN, -7777f, 7777f);

        foreach (var cap in capacities)
        {
            var backing = new Vector3[cap + 2];
            Array.Fill(backing, sentinel);
            var slice = backing.AsSpan(1, cap);

            var result = query.PlanPath(start, goal, slice, DefaultHalfExtents);
            Assert.True(float.IsNaN(backing[0].X), $"Leading sentinel overwritten for cap={cap}.");
            Assert.True(float.IsNaN(backing[cap + 1].X), $"Trailing sentinel overwritten for cap={cap}.");
            Assert.InRange(result.Count, 0, cap);

            for (var i = 0; i < result.Count; i++)
            {
                Assert.True(float.IsFinite(slice[i].X) && float.IsFinite(slice[i].Y) && float.IsFinite(slice[i].Z));
                Assert.True(Vector3.Distance(slice[i], reference[i]) < 1e-4f, $"Prefix mismatch at index {i} for cap={cap}.");
            }

            // Cross-check legacy FindPath compatibility
            var legacyBuf = new Vector3[cap];
            var legacyCount = query.FindPath(start, goal, legacyBuf, DefaultHalfExtents, out var legacyPartial);
            Assert.Equal(result.Count, legacyCount);
            Assert.Equal(result.IsPartial, legacyPartial);

            if (cap == 0)
            {
                Assert.Equal(NavMeshPathStatus.DestinationEmpty, result.Status);
                Assert.Equal(0, result.Count);
            }
            else if (cap < n)
            {
                Assert.Equal(NavMeshPathStatus.Partial, result.Status);
                Assert.Equal(cap, result.Count);
                Assert.True(result.HasPath);
                Assert.True(result.ReachedGoalPolygon, $"Corridor reached goal even though cap={cap} < N={n}.");
                Assert.False(result.ContainsTerminalPoint, $"Truncated prefix at cap={cap} must not claim terminal point.");
                Assert.True(result.DestinationBufferTooSmall, $"Expected DestinationBufferTooSmall for cap={cap} < N={n}.");
                Assert.False(result.InternalBufferTooSmall);
                Assert.False(result.IsCorridorPartial);
            }
            else
            {
                // cap == n (exact fit), n + 1, and 300 must all be Complete!
                Assert.Equal(NavMeshPathStatus.Complete, result.Status);
                Assert.Equal(n, result.Count);
                Assert.True(result.ReachedGoalPolygon);
                Assert.True(result.ContainsTerminalPoint);
                Assert.False(result.DestinationBufferTooSmall, $"Exact/larger cap={cap} (N={n}) must not report truncation.");
                Assert.False(result.InternalBufferTooSmall);
                Assert.True(Vector3.Distance(slice[result.Count - 1], result.ProjectedGoal!.Value) < 1e-3f);
            }
        }
    }

    [Fact]
    public void DistinguishesIterationBudgetExhaustionDisconnectedPartialAndCombinedTruncation()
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
        Span<Vector3> path = stackalloc Vector3[64];
        var start = new Vector3(-36f, 0f, -36f);
        var reachableGoal = new Vector3(36f, 0f, 36f);
        var disconnectedGoal = new Vector3(12f, 10f, 12f);

        // 1. Low budget on connected mesh -> IterationBudgetExhausted + CorridorPartial, fits in buffer
        query.MaxSearchNodes = 4;
        var lowBudget = query.PlanPath(start, reachableGoal, path, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.Partial, lowBudget.Status);
        Assert.True(lowBudget.HasPath);
        Assert.True(lowBudget.IsCorridorPartial);
        Assert.True(lowBudget.IterationBudgetExhausted);
        Assert.False(lowBudget.ReachedGoalPolygon);
        Assert.True(lowBudget.ContainsTerminalPoint);
        Assert.False(lowBudget.DestinationBufferTooSmall);
        Assert.True(lowBudget.VisitedNodes > 0);
        Assert.Equal(lowBudget.VisitedNodes, query.LastVisitedNodes);

        // 2. Combined condition: Low budget AND destination buffer too small (cap=1)
        var combined = query.PlanPath(start, reachableGoal, path[..1], DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.Partial, combined.Status);
        Assert.Equal(1, combined.Count);
        Assert.True(combined.IsCorridorPartial);
        Assert.True(combined.IterationBudgetExhausted);
        Assert.True(combined.DestinationBufferTooSmall);
        Assert.False(combined.ReachedGoalPolygon);
        Assert.False(combined.ContainsTerminalPoint);

        // 3. Adequate budget on connected mesh -> Complete
        query.MaxSearchNodes = 2048;
        var complete = query.PlanPath(start, reachableGoal, path, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.Complete, complete.Status);
        Assert.True(complete.ReachedGoalPolygon);
        Assert.True(complete.ContainsTerminalPoint);
        Assert.False(complete.IterationBudgetExhausted);
        Assert.False(complete.IsCorridorPartial);
        Assert.True(Vector3.Distance(path[complete.Count - 1], complete.ProjectedGoal!.Value) < 1e-3f);

        // 4. Unbounded search (MaxSearchNodes = 0) on connected mesh -> Complete
        query.MaxSearchNodes = 0;
        var unbounded = query.PlanPath(start, reachableGoal, path, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.Complete, unbounded.Status);
        Assert.False(unbounded.IterationBudgetExhausted);

        // 5. Disconnected island with ample budget -> CorridorPartial WITHOUT IterationBudgetExhausted
        query.MaxSearchNodes = 2048;
        var disconnected = query.PlanPath(start, disconnectedGoal, path, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.Partial, disconnected.Status);
        Assert.True(disconnected.HasPath);
        Assert.True(disconnected.IsCorridorPartial);
        Assert.False(disconnected.IterationBudgetExhausted);
        Assert.False(disconnected.ReachedGoalPolygon);
        Assert.True(disconnected.ContainsTerminalPoint);
        Assert.False(disconnected.DestinationBufferTooSmall);
    }

    [Fact]
    public void LongCorridorExceedingInternalPolygonLimitReportsCorridorTruncated()
    {
        // Build a compact winding serpentine corridor with smaller tiles (6m) so the polygon corridor
        // exceeds MaxCorridorPolys (256) deterministically while staying fast to bake.
        var geometry = new NavMeshGeometryBuilder();
        const int lanes = 28;
        const float laneWidth = 3.2f;
        const float laneLength = 66f;
        var totalWidth = lanes * laneWidth;

        geometry.AddBox(new Vector3(totalWidth * 0.5f, -0.5f, laneLength * 0.5f), new Vector3(totalWidth, 1f, laneLength), Quaternion.Identity);
        for (var i = 1; i < lanes; i++)
        {
            var wallX = i * laneWidth;
            // Alternate gap at Z = [laneLength-3.5, laneLength] and Z = [0, 3.5], sealing the opposite end flush with the floor.
            var wallLen = laneLength - 3.5f;
            var wallCenterZ = (i % 2 == 1) ? wallLen * 0.5f : 3.5f + wallLen * 0.5f;
            geometry.AddBox(new Vector3(wallX, 1.4f, wallCenterZ), new Vector3(0.6f, 2.8f, wallLen), Quaternion.Identity);
        }

        var settings = NavMeshBuildSettings.HumanoidDefault with { TileSize = 24 };
        var world = NavMeshWorld.BuildTiled(geometry, settings);
        var query = world.CreateQuery();
        query.DetourMarginMeters = float.PositiveInfinity;
        query.MaxSearchNodes = 0; // Unbounded so A* completes and exercises the 256-polygon corridor buffer limit.

        var path = new Vector3[300];
        var start = new Vector3(1.6f, 0f, 1.6f);
        var goal = new Vector3((lanes - 1) * laneWidth + 1.6f, 0f, (lanes % 2 == 0) ? 1.6f : laneLength - 1.6f);

        var result = query.PlanPath(start, goal, path, DefaultHalfExtents);

        Assert.Equal(NavMeshPathStatus.Partial, result.Status);
        Assert.True(result.HasPath);
        Assert.True(result.CorridorTruncated, $"Expected CorridorTruncated on long serpentine path (flags={result.Flags}, count={result.Count}, visited={result.VisitedNodes}).");
        Assert.True(result.IsCorridorPartial);
        Assert.False(result.IterationBudgetExhausted);
        Assert.False(result.ReachedGoalPolygon);
        Assert.True(result.ContainsTerminalPoint, "Truncated corridor still has a valid clamped terminal point on its last polygon.");
        Assert.False(result.InternalBufferTooSmall);
        Assert.True(Vector3.Distance(path[result.Count - 1], result.ProjectedGoal!.Value) > 10f);
    }

    [Fact]
    public void ReusingQueryNeverLeaksStaleStateAndCopiedResultsStayImmutable()
    {
        var world = BuildDoorwayRoom();
        var reused = world.CreateQuery();
        var start = new Vector3(-3f, 0f, -5f);
        var goal = new Vector3(-3f, 0f, 5f);
        var invalidGoal = new Vector3(500f, 0f, 500f);
        Span<Vector3> a = stackalloc Vector3[32];
        Span<Vector3> b = stackalloc Vector3[32];

        var first = reused.PlanPath(start, goal, a, DefaultHalfExtents);
        var firstSnapshot = first;
        Assert.Equal(NavMeshPathStatus.Complete, first.Status);

        // Alternate through failure modes, raycast, restrictive filter, and low budget
        var invalid = reused.PlanPath(start, invalidGoal, a, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.GoalProjectionFailed, invalid.Status);
        Assert.Equal(0, reused.LastVisitedNodes);

        var empty = reused.PlanPath(start, goal, Span<Vector3>.Empty, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.DestinationEmpty, empty.Status);

        var noWalk = new NavMeshFilterConfig(NavMeshFlags.All, NavMeshFlags.Walk);
        var filtered = reused.PlanPath(start, goal, a, DefaultHalfExtents, noWalk);
        Assert.Equal(NavMeshPathStatus.StartProjectionFailed, filtered.Status);

        _ = reused.TryRaycast(start, goal, DefaultHalfExtents, out _, out _);

        reused.MaxSearchNodes = 1;
        var lowBudget = reused.PlanPath(start, goal, a, DefaultHalfExtents);
        Assert.True(lowBudget.IterationBudgetExhausted);

        // Copied result value must remain completely unaffected by subsequent calls on the same query
        Assert.Equal(firstSnapshot, first);

        // Restore defaults and verify exact equivalence against a brand-new query
        reused.MaxSearchNodes = NavMeshQuery.DefaultMaxSearchNodes;
        var fresh = world.CreateQuery();
        var rReused = reused.PlanPath(start, goal, a, DefaultHalfExtents);
        var rFresh = fresh.PlanPath(start, goal, b, DefaultHalfExtents);

        Assert.Equal(rFresh, rReused);
        Assert.Equal(fresh.LastVisitedNodes, reused.LastVisitedNodes);
        for (var i = 0; i < rFresh.Count; i++)
            Assert.Equal(b[i], a[i]);
    }

    [Fact]
    public void EndToEndAgentDecisionDemoHandlesBufferResizeCrossingBlockAndRecovery()
    {
        // Synthetic scene: 24m x 24m tiled floor with two walls:
        // - Wall 1 at Z = -2 has a single 3.0m doorway at X = 0 (can be blocked by a dynamic obstacle)
        // - Wall 2 at Z = +4 spans the full width, bridged only by an off-mesh link at X = 4 (Z: 3.1 -> 4.9)
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(24f, 1f, 24f), Quaternion.Identity);

        // Wall 1 (Z = -2) with doorway X in [-1.5, 1.5]
        geometry.AddBox(new Vector3(-6.75f, 1.4f, -2f), new Vector3(10.5f, 2.8f, 0.6f), Quaternion.Identity);
        geometry.AddBox(new Vector3(6.75f, 1.4f, -2f), new Vector3(10.5f, 2.8f, 0.6f), Quaternion.Identity);

        // Wall 2 (Z = +4) solid across floor, bridged by an off-mesh link at X = 4
        geometry.AddBox(new Vector3(0f, 1.4f, 4f), new Vector3(24f, 2.8f, 0.6f), Quaternion.Identity);
        var linkStart = new Vector3(4f, 0f, 3.1f);
        var linkEnd = new Vector3(4f, 0f, 4.9f);
        geometry.AddOffMeshLink(linkStart, linkEnd, 0.5f, bidirectional: true);

        var world = NavMeshWorld.BuildTiled(geometry, NavMeshBuildSettings.HumanoidDefault, maxObstacles: 16);
        var query = world.CreateQuery();
        var start = new Vector3(-5f, 0f, -8f);
        var goal = new Vector3(4f, 0f, 9f);

        // Step 1: Agent plans with a small buffer (cap=2) -> gets usable prefix but sees DestinationBufferTooSmall
        Span<Vector3> smallBuffer = stackalloc Vector3[2];
        var smallResult = query.PlanPath(start, goal, smallBuffer, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.Partial, smallResult.Status);
        Assert.True(smallResult.HasPath);
        Assert.True(smallResult.ReachedGoalPolygon);
        Assert.False(smallResult.ContainsTerminalPoint);
        Assert.True(smallResult.DestinationBufferTooSmall);

        // Step 2: Agent retries with adequate buffer -> gets Complete path reaching projected goal
        Span<Vector3> fullBuffer = stackalloc Vector3[32];
        var fullResult = query.PlanPath(start, goal, fullBuffer, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.Complete, fullResult.Status);
        Assert.True(fullResult.Count >= 4);
        Assert.True(Vector3.Distance(fullBuffer[fullResult.Count - 1], fullResult.ProjectedGoal!.Value) < 1e-3f);

        // Step 3: Agent approaches Wall 2 and queries next step -> distinguishes approach point from link exit
        var beforeLink = new Vector3(4f, 0f, 0.5f);
        Assert.True(query.TryFindNextStep(beforeLink, goal, DefaultHalfExtents, out var crossing));
        Assert.True(crossing.IsOffMeshLink);
        Assert.True(Vector3.Distance(crossing.Position, linkStart) < 0.6f, $"Expected approach near {linkStart}, got {crossing.Position}.");
        Assert.True(Vector3.Distance(crossing.LinkEnd, linkEnd) < 0.6f, $"Expected exit near {linkEnd}, got {crossing.LinkEnd}.");
        Assert.True(Vector3.Distance(crossing.Position, crossing.LinkEnd) > 1.0f);

        // Step 4: Doorway in Wall 1 is blocked dynamically -> agent detects partial corridor (cannot reach goal)
        var blocker = world.AddBoxObstacle(new Vector3(0f, 1.2f, -2f), new Vector3(2.2f, 1.5f, 0.9f));
        Assert.True(blocker.IsValid);
        Assert.True(PumpObstacles(world, maxIterations: 32));

        var blockedResult = query.PlanPath(start, goal, fullBuffer, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.Partial, blockedResult.Status);
        Assert.True(blockedResult.IsCorridorPartial);
        Assert.False(blockedResult.ReachedGoalPolygon);
        Assert.False(blockedResult.IterationBudgetExhausted);
        Assert.True(blockedResult.ContainsTerminalPoint);
        Assert.True(fullBuffer[blockedResult.Count - 1].Z < -1.5f, "Clamped endpoint must stay on the start side of the blocked doorway.");

        // Step 5: Doorway is reopened -> reusing the same query restores a Complete route
        world.RemoveObstacle(blocker);
        Assert.True(PumpObstacles(world, maxIterations: 32));

        var recoveredResult = query.PlanPath(start, goal, fullBuffer, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.Complete, recoveredResult.Status);
        Assert.True(recoveredResult.ReachedGoalPolygon);
        Assert.True(recoveredResult.ContainsTerminalPoint);
        Assert.True(Vector3.Distance(fullBuffer[recoveredResult.Count - 1], recoveredResult.ProjectedGoal!.Value) < 1e-3f);
    }

    [Fact]
    public void SinglePassRouteValidatorConsumerDistinguishesAllFailureReasons()
    {
        var world = BuildDoorwayRoom();
        var query = world.CreateQuery();
        var start = new Vector3(-3f, 0f, -5f);
        var goal = new Vector3(-3f, 0f, 5f);

        Assert.Equal("ok", ValidateRouteSinglePass(query, start, goal, tolerance: 1f, bufferCapacity: 16));
        Assert.Equal("buffer_too_small", ValidateRouteSinglePass(query, start, goal, tolerance: 1f, bufferCapacity: 2));
        Assert.Equal("goal_projection", ValidateRouteSinglePass(query, start, new Vector3(100f, 0f, 0f), tolerance: 1f, bufferCapacity: 16));
        Assert.Equal("start_projection", ValidateRouteSinglePass(query, new Vector3(100f, 0f, 0f), goal, tolerance: 1f, bufferCapacity: 16));

        query.MaxSearchNodes = 1;
        Assert.Equal("budget_exhausted", ValidateRouteSinglePass(query, start, goal, tolerance: 1f, bufferCapacity: 16));
    }

    private static string ValidateRouteSinglePass(NavMeshQuery query, Vector3 start, Vector3 goal, float tolerance, int bufferCapacity)
    {
        Span<Vector3> path = stackalloc Vector3[bufferCapacity];
        var result = query.PlanPath(start, goal, path, new Vector3(tolerance));
        if (result.Status == NavMeshPathStatus.EmptyWorld) return "empty_world";
        if (result.Status == NavMeshPathStatus.StartProjectionFailed ||
            result.ProjectedStart is not { } from || Vector3.Distance(start, from) > tolerance)
            return "start_projection";
        if (result.Status == NavMeshPathStatus.GoalProjectionFailed ||
            result.ProjectedGoal is not { } to || Vector3.Distance(goal, to) > tolerance)
            return "goal_projection";
        if (result.IterationBudgetExhausted) return "budget_exhausted";
        if (result.DestinationBufferTooSmall || result.InternalBufferTooSmall) return "buffer_too_small";
        if (result.Status == NavMeshPathStatus.NoPath) return "no_path";
        if (!result.IsComplete) return "partial_corridor";
        return Vector3.Distance(path[result.Count - 1], to) <= tolerance ? "ok" : "incomplete";
    }

    private static bool PumpObstacles(NavMeshWorld world, int maxIterations)
    {
        for (var i = 0; i < maxIterations; i++)
        {
            if (world.UpdateDynamicObstacles(maxUpdates: 4))
                return true;
        }
        return false;
    }
}
