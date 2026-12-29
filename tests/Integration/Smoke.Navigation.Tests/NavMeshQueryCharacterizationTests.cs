using System.Numerics;
using Xunit;

namespace Smoke.Navigation.Tests;

public sealed class NavMeshQueryCharacterizationTests(ITestOutputHelper output)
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
    public void CaseA_DestinationCapacitySweepCharacterizesCurrentBehavior()
    {
        var world = BuildDoorwayRoom();
        var query = world.CreateQuery();
        var start = new Vector3(-3f, 0f, -5f);
        var goal = new Vector3(-3f, 0f, 5f);

        Assert.True(query.TryFindNearestPoint(goal, DefaultHalfExtents, out var projectedGoal));

        var reference = new Vector3[64];
        var refCount = query.FindPath(start, goal, reference, DefaultHalfExtents, out var refPartial);
        Assert.False(refPartial);
        Assert.True(refCount >= 3, $"Expected >= 3 waypoints, got {refCount}.");
        Assert.True(Vector3.Distance(reference[refCount - 1], projectedGoal) < 0.05f);

        output.WriteLine($"Reference: N={refCount}, partial={refPartial}, visited={query.LastVisitedNodes}, projectedGoal={projectedGoal}");
        for (var i = 0; i < refCount; i++)
            output.WriteLine($"  ref[{i}] = {reference[i]}");

        int[] capacities = [0, 1, 2, refCount - 1, refCount, refCount + 1, 300];
        var sentinel = new Vector3(float.NaN, -9999f, 9999f);

        foreach (var cap in capacities)
        {
            var backing = new Vector3[cap + 2];
            Array.Fill(backing, sentinel);
            var slice = backing.AsSpan(1, cap);

            var count = query.FindPath(start, goal, slice, DefaultHalfExtents, out var isPartial);
            Assert.True(float.IsNaN(backing[0].X), "Leading sentinel was overwritten.");
            Assert.True(float.IsNaN(backing[cap + 1].X), "Trailing sentinel was overwritten.");
            Assert.InRange(count, 0, cap);

            for (var i = 0; i < count; i++)
                Assert.True(Vector3.Distance(slice[i], reference[i]) < 1e-4f, $"Prefix mismatch at index {i} for cap={cap}.");

            var last = count > 0 ? slice[count - 1] : default;
            var distToGoal = count > 0 ? Vector3.Distance(last, projectedGoal) : float.PositiveInfinity;
            output.WriteLine($"cap={cap}: count={count}, isPartial={isPartial}, visited={query.LastVisitedNodes}, distToGoal={distToGoal:F4}, last={last}");
        }
    }

    [Fact]
    public void CaseB_BoundedSearchVsDisconnectedVsProjectionFailure()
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
        var offMeshGoal = new Vector3(500f, 0f, 500f);

        query.MaxSearchNodes = 4;
        var lowCount = query.FindPath(start, reachableGoal, path, DefaultHalfExtents, out var lowPartial);
        output.WriteLine($"Connected low budget (4): count={lowCount}, partial={lowPartial}, visited={query.LastVisitedNodes}");

        query.MaxSearchNodes = 2048;
        var highCount = query.FindPath(start, reachableGoal, path, DefaultHalfExtents, out var highPartial);
        output.WriteLine($"Connected high budget (2048): count={highCount}, partial={highPartial}, visited={query.LastVisitedNodes}");

        var discCount = query.FindPath(start, disconnectedGoal, path, DefaultHalfExtents, out var discPartial);
        output.WriteLine($"Disconnected (2048): count={discCount}, partial={discPartial}, visited={query.LastVisitedNodes}");

        var projCount = query.FindPath(start, offMeshGoal, path, DefaultHalfExtents, out var projPartial);
        output.WriteLine($"Off-mesh goal: count={projCount}, partial={projPartial}, visited={query.LastVisitedNodes}");

        Assert.True(lowPartial, "Low budget should stop before goal.");
        Assert.False(highPartial, "High budget should reach connected goal.");
        Assert.True(discPartial, "Disconnected island should be partial.");
        Assert.Equal(0, projCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CaseC_OffMeshLinksSingleReverseAndChained(bool tiled)
    {
        // Scene 1: Single wall with bidirectional link, plus a goal far behind it
        var geo1 = new NavMeshGeometryBuilder();
        geo1.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(24f, 1f, 24f), Quaternion.Identity);
        geo1.AddBox(new Vector3(0f, 1.4f, 0f), new Vector3(24f, 2.8f, 0.6f), Quaternion.Identity);
        var linkA = new Vector3(0f, 0f, -0.9f);
        var linkB = new Vector3(0f, 0f, 0.9f);
        geo1.AddOffMeshLink(linkA, linkB, 0.5f, bidirectional: true);

        var world1 = tiled
            ? NavMeshWorld.BuildTiled(geo1, NavMeshBuildSettings.HumanoidDefault)
            : NavMeshWorld.BuildSolo(geo1, NavMeshBuildSettings.HumanoidDefault);
        var q1 = world1.CreateQuery();

        Span<Vector3> buf = stackalloc Vector3[32];
        var farStart = new Vector3(0f, 0f, -6f);
        var farGoal = new Vector3(0f, 0f, 8f);
        var c1 = q1.FindPath(farStart, farGoal, buf, DefaultHalfExtents, out var p1);
        output.WriteLine($"[tiled={tiled}] Single wall FindPath: count={c1}, partial={p1}");
        for (var i = 0; i < c1; i++)
            output.WriteLine($"  wp[{i}] = {buf[i]}");

        Assert.True(q1.TryFindNextStep(farStart, farGoal, DefaultHalfExtents, out var stepFar));
        output.WriteLine($"[tiled={tiled}] Step far: pos={stepFar.Position}, isLink={stepFar.IsOffMeshLink}, end={stepFar.LinkEnd}");

        Assert.True(q1.TryFindNextStep(linkA, farGoal, DefaultHalfExtents, out var stepAtStart));
        output.WriteLine($"[tiled={tiled}] Step at linkA: pos={stepAtStart.Position}, isLink={stepAtStart.IsOffMeshLink}, end={stepAtStart.LinkEnd}");

        Assert.True(q1.TryFindNextStep(farGoal, farStart, DefaultHalfExtents, out var stepRevFar));
        output.WriteLine($"[tiled={tiled}] Reverse far: pos={stepRevFar.Position}, isLink={stepRevFar.IsOffMeshLink}, end={stepRevFar.LinkEnd}");

        Assert.True(q1.TryFindNextStep(linkB, farStart, DefaultHalfExtents, out var stepRevAtStart));
        output.WriteLine($"[tiled={tiled}] Reverse at linkB: pos={stepRevAtStart.Position}, isLink={stepRevAtStart.IsOffMeshLink}, end={stepRevAtStart.LinkEnd}");

        // Scene 2: Two successive walls with two links + lateral turn after first exit
        var geo2 = new NavMeshGeometryBuilder();
        geo2.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(30f, 1f, 30f), Quaternion.Identity);
        geo2.AddBox(new Vector3(0f, 1.4f, -3f), new Vector3(30f, 2.8f, 0.6f), Quaternion.Identity);
        geo2.AddBox(new Vector3(0f, 1.4f, 3f), new Vector3(30f, 2.8f, 0.6f), Quaternion.Identity);
        var l1Start = new Vector3(0f, 0f, -3.9f);
        var l1End = new Vector3(0f, 0f, -2.1f);
        var l2Start = new Vector3(6f, 0f, 2.1f);
        var l2End = new Vector3(6f, 0f, 3.9f);
        geo2.AddOffMeshLink(l1Start, l1End, 0.5f, bidirectional: false);
        geo2.AddOffMeshLink(l2Start, l2End, 0.5f, bidirectional: false);

        var world2 = tiled
            ? NavMeshWorld.BuildTiled(geo2, NavMeshBuildSettings.HumanoidDefault)
            : NavMeshWorld.BuildSolo(geo2, NavMeshBuildSettings.HumanoidDefault);
        var q2 = world2.CreateQuery();

        var s2 = new Vector3(0f, 0f, -9f);
        var g2 = new Vector3(6f, 0f, 9f);
        var c2 = q2.FindPath(s2, g2, buf, DefaultHalfExtents, out var p2);
        output.WriteLine($"[tiled={tiled}] Two walls FindPath: count={c2}, partial={p2}");
        for (var i = 0; i < c2; i++)
            output.WriteLine($"  wp[{i}] = {buf[i]}");

        Assert.True(q2.TryFindNextStep(s2, g2, DefaultHalfExtents, out var step2Far));
        output.WriteLine($"[tiled={tiled}] Two walls far: pos={step2Far.Position}, isLink={step2Far.IsOffMeshLink}, end={step2Far.LinkEnd}");

        Assert.True(q2.TryFindNextStep(l1Start, g2, DefaultHalfExtents, out var step2AtL1));
        output.WriteLine($"[tiled={tiled}] Two walls at l1Start: pos={step2AtL1.Position}, isLink={step2AtL1.IsOffMeshLink}, end={step2AtL1.LinkEnd}");

        // Reverse on unidirectional links must NOT traverse them
        var c2Rev = q2.FindPath(g2, s2, buf, DefaultHalfExtents, out var p2Rev);
        output.WriteLine($"[tiled={tiled}] Two walls reverse (unidirectional): count={c2Rev}, partial={p2Rev}");
        Assert.True(p2Rev, "Unidirectional links must not be traversable in reverse.");
    }

    [Fact]
    public void CaseD_ReuseAlternatingQueriesMatchesFreshQuery()
    {
        var world = BuildDoorwayRoom();
        var reused = world.CreateQuery();
        var start = new Vector3(-3f, 0f, -5f);
        var goal = new Vector3(-3f, 0f, 5f);
        var invalidGoal = new Vector3(500f, 0f, 500f);
        Span<Vector3> a = stackalloc Vector3[32];
        Span<Vector3> b = stackalloc Vector3[32];

        // 1. Success
        var c1 = reused.FindPath(start, goal, a, DefaultHalfExtents, out var p1);
        Assert.True(c1 >= 3 && !p1);

        // 2. Invalid projection
        Assert.Equal(0, reused.FindPath(start, invalidGoal, a, DefaultHalfExtents, out var p2));
        Assert.False(p2);
        Assert.Equal(0, reused.LastVisitedNodes);

        // 3. Empty buffer
        Assert.Equal(0, reused.FindPath(start, goal, Span<Vector3>.Empty, DefaultHalfExtents, out var p3));
        Assert.False(p3);
        Assert.Equal(0, reused.LastVisitedNodes);

        // 4. Filter excluding Walk
        var noWalk = new NavMeshFilterConfig(NavMeshFlags.All, NavMeshFlags.Walk);
        Assert.Equal(0, reused.FindPath(start, goal, a, DefaultHalfExtents, out var p4, noWalk));

        // 5. Low budget
        reused.MaxSearchNodes = 1;
        _ = reused.FindPath(start, goal, a, DefaultHalfExtents, out _);

        // 6. Restore budget and verify equivalence with fresh query
        reused.MaxSearchNodes = NavMeshQuery.DefaultMaxSearchNodes;
        var fresh = world.CreateQuery();
        var cr = reused.FindPath(start, goal, a, DefaultHalfExtents, out var pr);
        var cf = fresh.FindPath(start, goal, b, DefaultHalfExtents, out var pf);
        Assert.Equal(cf, cr);
        Assert.Equal(pf, pr);
        Assert.Equal(fresh.LastVisitedNodes, reused.LastVisitedNodes);
        for (var i = 0; i < cf; i++)
            Assert.Equal(b[i], a[i]);
    }
}
