using System.Numerics;
using Xunit;

namespace Smoke.Navigation.Tests;

public sealed class NavMeshDynamicAndPropertyTests
{
    private static readonly Vector3 DefaultHalfExtents = new(2f, 4f, 2f);
    private static readonly NavMeshBuildSettings Settings = NavMeshBuildSettings.HumanoidDefault;

    [Fact]
    public void FilterAlternationAndExclusionNeverLeakAcrossQueries()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(24f, 1f, 24f), Quaternion.Identity);
        // Hazard strip across the entire Z width at X in [-2, 2]: impassable if Hazard flag is excluded.
        geometry.AddAreaVolume(new Vector3(0f, 0f, 0f), new Vector3(4f, 2f, 24f), 0f, NavMeshArea.Hazard);

        var world = NavMeshWorld.BuildTiled(geometry, Settings);
        var query = world.CreateQuery();
        Span<Vector3> path = stackalloc Vector3[32];
        var start = new Vector3(-8f, 0f, 0f);
        var goal = new Vector3(8f, 0f, 0f);

        var excludeHazard = new NavMeshFilterConfig(NavMeshFlags.All, NavMeshFlags.Hazard);

        // 1. Exclude hazard -> blocked (Partial corridor)
        var blocked1 = query.PlanPath(start, goal, path, DefaultHalfExtents, excludeHazard);
        Assert.Equal(NavMeshPathStatus.Partial, blocked1.Status);
        Assert.True(blocked1.IsCorridorPartial);
        Assert.True(path[blocked1.Count - 1].X < -1.5f);

        // 2. Ignore hazard -> Complete direct path (exclusion from previous call must not leak)
        var direct = query.PlanPath(start, goal, path, DefaultHalfExtents, NavMeshFilterConfig.IgnoreHazards);
        Assert.Equal(NavMeshPathStatus.Complete, direct.Status);
        Assert.True(Vector3.Distance(path[direct.Count - 1], direct.ProjectedGoal!.Value) < 1e-3f);

        // 3. Exclude hazard again -> blocked again
        var blocked2 = query.PlanPath(start, goal, path, DefaultHalfExtents, excludeHazard);
        Assert.Equal(NavMeshPathStatus.Partial, blocked2.Status);
        Assert.True(blocked2.IsCorridorPartial);

        // 4. Default filter (null -> AvoidHazards) -> Complete (costly, not excluded)
        var fallback = query.PlanPath(start, goal, path, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.Complete, fallback.Status);
    }

    [Fact]
    public void MultiLevelRampResolvesStackedXZGoalWith3DContinuity()
    {
        var geometry = new NavMeshGeometryBuilder();
        // Lower floor at Y = 0: [-10, 10] x [-10, 10]
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 1f, 20f), Quaternion.Identity);
        // Upper floor at Y = 3.5 (bottom at Y = 3.0 -> 3.0m headroom) overlapping in XZ: [-8, 8] x [2, 10]
        geometry.AddBox(new Vector3(0f, 3.25f, 6f), new Vector3(16f, 0.5f, 8f), Quaternion.Identity);

        // Ramp from X in [3, 7], Z = -5.5 (Y = 0) up to Z = 2.2 (Y = 3.5)
        ReadOnlySpan<Vector3> rampVerts =
        [
            new Vector3(3f, 0f, -5.5f),
            new Vector3(7f, 0f, -5.5f),
            new Vector3(7f, 3.5f, 2.2f),
            new Vector3(3f, 3.5f, 2.2f),
        ];
        ReadOnlySpan<int> rampIndices = [0, 2, 1, 0, 3, 2];
        geometry.AddTriangles(rampVerts, rampIndices);

        var world = NavMeshWorld.BuildSolo(geometry, Settings);
        var query = world.CreateQuery();
        var extents = new Vector3(1.5f, 1.0f, 1.5f);
        Span<Vector3> path = stackalloc Vector3[64];

        // Start and goal share almost identical XZ (-4, 6) but sit on different floors (Y=0 vs Y=3.5).
        var start = new Vector3(-4f, 0f, 6f);
        var goal = new Vector3(-4f, 3.5f, 6f);

        var result = query.PlanPath(start, goal, path, extents);
        Assert.Equal(NavMeshPathStatus.Complete, result.Status);
        Assert.True(result.Count >= 4, $"Expected ramp path between stacked floors, got {result.Count} points.");
        Assert.InRange(result.ProjectedStart!.Value.Y, -0.4f, 0.6f);
        Assert.InRange(result.ProjectedGoal!.Value.Y, 3.1f, 3.9f);
        Assert.True(Vector3.Distance(path[result.Count - 1], result.ProjectedGoal.Value) < 1e-3f);

        // Verify 3D continuity: finite points and total 3D path length exceeds vertical separation.
        var totalLength = 0f;
        for (var i = 0; i < result.Count; i++)
        {
            Assert.True(float.IsFinite(path[i].X) && float.IsFinite(path[i].Y) && float.IsFinite(path[i].Z));
            if (i > 0)
                totalLength += Vector3.Distance(path[i - 1], path[i]);
        }
        Assert.True(totalLength > 10f, $"Expected detour via ramp (>10m), got {totalLength:F2}m.");
    }

    [Fact]
    public void StreamingResidencyTransitionsReportObservableProjectionAndCompletion()
    {
        const float chunkSize = 25f;
        var origin = new Vector2(100f, 200f);

        static NavMeshTileSet BakeChunk(Vector2 gridOrigin, int cx, int cz)
        {
            var min = gridOrigin + new Vector2(cx * chunkSize, cz * chunkSize);
            var geo = new NavMeshGeometryBuilder();
            geo.AddBox(new Vector3(min.X + chunkSize * 0.5f, -0.5f, min.Y + chunkSize * 0.5f),
                new Vector3(chunkSize + 4f, 1f, chunkSize + 4f), Quaternion.Identity);
            return NavMeshWorld.BakeTiles(geo, Settings, gridOrigin, min, new Vector2(chunkSize, chunkSize));
        }

        var west = BakeChunk(origin, 0, 0);
        var east = BakeChunk(origin, 1, 0);
        var world = NavMeshWorld.CreateStreaming(origin, Settings, maxResidentTiles: 64);
        var query = world.CreateQuery();

        var start = new Vector3(origin.X + 5f, 0f, origin.Y + 12f);
        var goal = new Vector3(origin.X + chunkSize + 15f, 0f, origin.Y + 12f);
        Span<Vector3> path = stackalloc Vector3[16];

        // 1. No tiles resident -> StartProjectionFailed (world is streaming, not flagged IsEmpty, so projection fails cleanly)
        var beforeAny = query.PlanPath(start, goal, path, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.StartProjectionFailed, beforeAny.Status);
        Assert.Null(beforeAny.ProjectedStart);

        // 2. Only west chunk published -> start projects, goal fails projection
        var westHandle = world.AddTiles(west);
        for (var i = 0; i < 32 && world.PumpTileBuilds(4) > 0; i++) { }
        Assert.Equal(0, world.PendingTileBuilds);

        var westOnly = query.PlanPath(start, goal, path, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.GoalProjectionFailed, westOnly.Status);
        Assert.NotNull(westOnly.ProjectedStart);
        Assert.Null(westOnly.ProjectedGoal);

        // 3. East chunk published -> Complete across seam
        var eastHandle = world.AddTiles(east);
        for (var i = 0; i < 32 && world.PumpTileBuilds(4) > 0; i++) { }
        Assert.Equal(0, world.PendingTileBuilds);

        var bothResident = query.PlanPath(start, goal, path, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.Complete, bothResident.Status);
        Assert.True(bothResident.ReachedGoalPolygon && bothResident.ContainsTerminalPoint);
        Assert.True(Vector3.Distance(path[bothResident.Count - 1], bothResident.ProjectedGoal!.Value) < 1e-3f);

        // 4. Unload east chunk -> GoalProjectionFailed again on the same query
        world.RemoveTiles(eastHandle);
        var afterUnload = query.PlanPath(start, goal, path, DefaultHalfExtents);
        Assert.Equal(NavMeshPathStatus.GoalProjectionFailed, afterUnload.Status);
        Assert.NotNull(afterUnload.ProjectedStart);
        Assert.Null(afterUnload.ProjectedGoal);

        world.RemoveTiles(westHandle);
    }

    [Fact]
    public void SaveTiledAndLoadTiledPreservePathAndOffMeshDecisions()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(24f, 1f, 24f), Quaternion.Identity);
        geometry.AddBox(new Vector3(0f, 1.4f, 0f), new Vector3(24f, 2.8f, 0.6f), Quaternion.Identity);
        var linkStart = new Vector3(0f, 0f, -0.9f);
        var linkEnd = new Vector3(0f, 0f, 0.9f);
        geometry.AddOffMeshLink(linkStart, linkEnd, 0.5f, bidirectional: true);

        var original = NavMeshWorld.BuildTiled(geometry, Settings, maxObstacles: 16);
        var bytes = original.SaveTiledToBytes();
        var loaded = NavMeshWorld.LoadTiled(bytes);

        var qOrig = original.CreateQuery();
        var qLoad = loaded.CreateQuery();
        Span<Vector3> pOrig = stackalloc Vector3[32];
        Span<Vector3> pLoad = stackalloc Vector3[32];

        var start = new Vector3(0f, 0f, -6f);
        var goal = new Vector3(0f, 0f, 6f);

        var rOrig = qOrig.PlanPath(start, goal, pOrig, DefaultHalfExtents);
        var rLoad = qLoad.PlanPath(start, goal, pLoad, DefaultHalfExtents);

        Assert.Equal(NavMeshPathStatus.Complete, rOrig.Status);
        Assert.Equal(rOrig.Status, rLoad.Status);
        Assert.Equal(rOrig.Flags, rLoad.Flags);
        Assert.Equal(rOrig.Count, rLoad.Count);
        Assert.True(Vector3.Distance(rOrig.ProjectedStart!.Value, rLoad.ProjectedStart!.Value) < 0.05f);
        Assert.True(Vector3.Distance(rOrig.ProjectedGoal!.Value, rLoad.ProjectedGoal!.Value) < 0.05f);
        for (var i = 0; i < rOrig.Count; i++)
            Assert.True(Vector3.Distance(pOrig[i], pLoad[i]) < 0.05f, $"Waypoint {i} diverged after round-trip.");

        Assert.True(qOrig.TryFindNextStep(start, goal, DefaultHalfExtents, out var sOrig));
        Assert.True(qLoad.TryFindNextStep(start, goal, DefaultHalfExtents, out var sLoad));
        Assert.True(sOrig.IsOffMeshLink && sLoad.IsOffMeshLink);
        Assert.True(Vector3.Distance(sOrig.Position, sLoad.Position) < 0.05f);
        Assert.True(Vector3.Distance(sOrig.LinkEnd, sLoad.LinkEnd) < 0.05f);
    }

    [Fact]
    public void SeededDifferentialPropertiesHoldDeterministicallyAcrossRepeatedRuns()
    {
        const int seed = 20260301;
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 1f, 20f), Quaternion.Identity);
        geometry.AddBox(new Vector3(-3.6f, 1.4f, 0f), new Vector3(12.8f, 2.8f, 0.6f), Quaternion.Identity);
        geometry.AddBox(new Vector3(7.6f, 1.4f, 0f), new Vector3(4.8f, 2.8f, 0.6f), Quaternion.Identity);
        // Isolated unreachable ledge
        geometry.AddBox(new Vector3(0f, 8.5f, 0f), new Vector3(4f, 1f, 4f), Quaternion.Identity);

        var world = NavMeshWorld.BuildSolo(geometry, Settings);
        var query = world.CreateQuery();

        var rng = new Random(seed);
        var pairs = new (Vector3 Start, Vector3 Goal, bool ExpectReachable)[16];
        for (var i = 0; i < pairs.Length; i++)
        {
            var sx = -8f + (float)rng.NextDouble() * 16f;
            var sz = -8f + (float)rng.NextDouble() * 5.5f; // south of wall (Z in [-8, -2.5])
            if (i % 4 == 0)
            {
                pairs[i] = (new Vector3(sx, 0f, sz), new Vector3(0f, 9f, 0f), false);
            }
            else
            {
                var gx = -8f + (float)rng.NextDouble() * 16f;
                var gz = 2.5f + (float)rng.NextDouble() * 5.5f; // north of wall (Z in [2.5, 8])
                pairs[i] = (new Vector3(sx, 0f, sz), new Vector3(gx, 0f, gz), true);
            }
        }

        var sentinel = new Vector3(float.NaN, -1234f, 5678f);
        var firstRunResults = new NavMeshPathResult[pairs.Length];
        var firstRunLastPoints = new Vector3[pairs.Length];

        for (var run = 0; run < 2; run++)
        {
            for (var p = 0; p < pairs.Length; p++)
            {
                var (start, goal, expectReachable) = pairs[p];
                var refBuf = new Vector3[32];
                var refRes = query.PlanPath(start, goal, refBuf, DefaultHalfExtents);

                var ctx = $"seed={seed} run={run} pair={p} start={start} goal={goal} budget={query.MaxSearchNodes}";
                Assert.True(refRes.HasPath, $"{ctx}: expected usable path, got {refRes.Status}.");

                if (expectReachable)
                {
                    Assert.True(refRes.IsComplete, $"{ctx}: expected Complete, got {refRes.Status} ({refRes.Flags}).");
                    Assert.True(Vector3.Distance(refBuf[refRes.Count - 1], refRes.ProjectedGoal!.Value) < 1e-3f,
                        $"{ctx}: terminal point did not reach projected goal.");

                    // Differential prefix check at cap = 1 and cap = N - 1 (when N > 1) and cap = N
                    int[] caps = refRes.Count > 1 ? [1, refRes.Count - 1, refRes.Count] : [1];
                    foreach (var cap in caps)
                    {
                        var backing = new Vector3[cap + 2];
                        Array.Fill(backing, sentinel);
                        var slice = backing.AsSpan(1, cap);
                        var subRes = query.PlanPath(start, goal, slice, DefaultHalfExtents);

                        Assert.True(float.IsNaN(backing[0].X), $"{ctx} cap={cap}: leading sentinel clobbered.");
                        Assert.True(float.IsNaN(backing[cap + 1].X), $"{ctx} cap={cap}: trailing sentinel clobbered.");
                        for (var k = 0; k < subRes.Count; k++)
                        {
                            Assert.True(float.IsFinite(slice[k].X) && float.IsFinite(slice[k].Y) && float.IsFinite(slice[k].Z));
                            Assert.True(Vector3.Distance(slice[k], refBuf[k]) < 1e-4f, $"{ctx} cap={cap}: prefix mismatch at {k}.");
                        }

                        if (cap < refRes.Count)
                        {
                            Assert.True(subRes.IsPartial && subRes.DestinationBufferTooSmall && !subRes.ContainsTerminalPoint,
                                $"{ctx} cap={cap}: expected truncated partial.");
                        }
                        else
                        {
                            Assert.True(subRes.IsComplete && subRes.ContainsTerminalPoint && !subRes.DestinationBufferTooSmall,
                                $"{ctx} cap={cap}: expected exact-fit Complete.");
                        }
                    }
                }
                else
                {
                    Assert.True(refRes.IsPartial && refRes.IsCorridorPartial && !refRes.ReachedGoalPolygon,
                        $"{ctx}: expected Partial corridor to isolated ledge, got {refRes.Status} ({refRes.Flags}).");
                }

                if (run == 0)
                {
                    firstRunResults[p] = refRes;
                    firstRunLastPoints[p] = refBuf[refRes.Count - 1];
                }
                else
                {
                    Assert.Equal(firstRunResults[p], refRes);
                    Assert.True(Vector3.Distance(firstRunLastPoints[p], refBuf[refRes.Count - 1]) < 1e-4f,
                        $"{ctx}: repeat run diverged.");
                }
            }
        }
    }

    [Fact]
    public void PlanPathAndOffMeshStepAllocateZeroBytesAfterPrewarmAcrossAllOutcomes()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(24f, 1f, 24f), Quaternion.Identity);
        geometry.AddBox(new Vector3(-6.75f, 1.4f, -2f), new Vector3(10.5f, 2.8f, 0.6f), Quaternion.Identity);
        geometry.AddBox(new Vector3(6.75f, 1.4f, -2f), new Vector3(10.5f, 2.8f, 0.6f), Quaternion.Identity);
        geometry.AddBox(new Vector3(0f, 1.4f, 4f), new Vector3(24f, 2.8f, 0.6f), Quaternion.Identity);
        geometry.AddOffMeshLink(new Vector3(4f, 0f, 3.1f), new Vector3(4f, 0f, 4.9f), 0.5f, bidirectional: true);

        var world = NavMeshWorld.BuildTiled(geometry, Settings, maxObstacles: 16);
        var query = world.CreateQuery();

        // Carve and settle an obstacle, then prewarm so steady-state queries allocate 0 bytes.
        var obs = world.AddBoxObstacle(new Vector3(-4f, 1f, 1f), new Vector3(1f, 1f, 1f));
        Assert.True(world.UpdateDynamicObstacles(maxUpdates: 32));
        Assert.True(query.Prewarm() > 0);

        Span<Vector3> full = stackalloc Vector3[32];
        Span<Vector3> small = stackalloc Vector3[2];
        var start = new Vector3(-5f, 0f, -8f);
        var goal = new Vector3(4f, 0f, 9f);
        var offMeshGoal = new Vector3(400f, 0f, 400f);

        // Warmup all paths
        _ = query.PlanPath(start, goal, full, DefaultHalfExtents);
        _ = query.PlanPath(start, goal, small, DefaultHalfExtents);
        query.MaxSearchNodes = 2;
        _ = query.PlanPath(start, goal, full, DefaultHalfExtents);
        query.MaxSearchNodes = NavMeshQuery.DefaultMaxSearchNodes;
        _ = query.PlanPath(start, offMeshGoal, full, DefaultHalfExtents);
        _ = query.TryFindNextStep(new Vector3(4f, 0f, 0.5f), goal, DefaultHalfExtents, out _);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++)
        {
            var rComplete = query.PlanPath(start, goal, full, DefaultHalfExtents);
            var rTrunc = query.PlanPath(start, goal, small, DefaultHalfExtents);
            query.MaxSearchNodes = 2;
            var rBudget = query.PlanPath(start, goal, full, DefaultHalfExtents);
            query.MaxSearchNodes = NavMeshQuery.DefaultMaxSearchNodes;
            var rProjFail = query.PlanPath(start, offMeshGoal, full, DefaultHalfExtents);
            var hasStep = query.TryFindNextStep(new Vector3(4f, 0f, 0.5f), goal, DefaultHalfExtents, out var step);

            if (!rComplete.IsComplete || !rTrunc.DestinationBufferTooSmall || !rBudget.IterationBudgetExhausted ||
                rProjFail.Status != NavMeshPathStatus.GoalProjectionFailed || !hasStep || !step.IsOffMeshLink)
                Assert.Fail($"Unexpected steady-state outcome at iteration {i}.");
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);

        world.RemoveObstacle(obs);
    }
}
