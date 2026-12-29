using System.Numerics;
using Xunit;

namespace Smoke.Navigation.Tests;

public sealed class NavMeshSemanticTests
{
    private static readonly Vector3 HalfExtents = new(2f, 4f, 2f);

    private static NavMeshGeometryBuilder HazardStripWorld()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(24f, 1f, 24f), Quaternion.Identity);
        // Hazard strip across the straight line from west to east, open at both ends.
        geometry.AddAreaVolume(new Vector3(0f, 0f, 0f), new Vector3(4f, 2f, 10f), 0f, NavMeshArea.Hazard);
        return geometry;
    }

    private static float MaxAbsZ(ReadOnlySpan<Vector3> waypoints, int count)
    {
        var max = 0f;
        for (var i = 0; i < count; i++)
            max = MathF.Max(max, MathF.Abs(waypoints[i].Z));
        return max;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HazardCostDeterminesWhetherAgentsDetour(bool tiled)
    {
        var geometry = HazardStripWorld();
        var world = tiled
            ? NavMeshWorld.BuildTiled(geometry, NavMeshBuildSettings.HumanoidDefault)
            : NavMeshWorld.BuildSolo(geometry, NavMeshBuildSettings.HumanoidDefault);
        Assert.False(world.IsEmpty);

        var query = world.CreateQuery();
        Span<Vector3> detour = stackalloc Vector3[32];
        Span<Vector3> direct = stackalloc Vector3[32];
        var start = new Vector3(-8f, 0f, 0f);
        var goal = new Vector3(8f, 0f, 0f);

        var detourCount = query.FindPath(start, goal, detour, HalfExtents, NavMeshFilterConfig.AvoidHazards);
        var directCount = query.FindPath(start, goal, direct, HalfExtents, NavMeshFilterConfig.IgnoreHazards);

        Assert.True(detourCount >= 3, $"Cautious agent should detour around the hazard, got {detourCount} waypoints.");
        Assert.True(MaxAbsZ(detour, detourCount) > 4f, "Cautious agent path should skirt the hazard strip end.");
        Assert.True(MaxAbsZ(direct, directCount) < 1.5f, "Agents with neutral costs ignore hazard cost and cross it directly.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OffMeshLinkBridgesAWallAndIsReportedAsAStep(bool tiled)
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(24f, 1f, 24f), Quaternion.Identity);
        // Wall spanning the whole floor: no ground route exists.
        geometry.AddBox(new Vector3(0f, 1.4f, 0f), new Vector3(24f, 2.8f, 0.6f), Quaternion.Identity);

        var start = new Vector3(0f, 0f, -4f);
        var goal = new Vector3(0f, 0f, 4f);

        var sealedWorld = tiled
            ? NavMeshWorld.BuildTiled(geometry, NavMeshBuildSettings.HumanoidDefault)
            : NavMeshWorld.BuildSolo(geometry, NavMeshBuildSettings.HumanoidDefault);
        var sealedQuery = sealedWorld.CreateQuery();
        Span<Vector3> waypoints = stackalloc Vector3[32];
        _ = sealedQuery.FindPath(start, goal, waypoints, HalfExtents, out var sealedPartial);
        Assert.True(sealedPartial, "Without a link the wall must block the route.");

        var linkStart = new Vector3(0f, 0f, -0.9f);
        var linkEnd = new Vector3(0f, 0f, 0.9f);
        geometry.AddOffMeshLink(linkStart, linkEnd, 0.5f);
        var world = tiled
            ? NavMeshWorld.BuildTiled(geometry, NavMeshBuildSettings.HumanoidDefault)
            : NavMeshWorld.BuildSolo(geometry, NavMeshBuildSettings.HumanoidDefault);
        var query = world.CreateQuery();

        var count = query.FindPath(start, goal, waypoints, HalfExtents, out var isPartial);
        Assert.False(isPartial);
        Assert.True(count >= 2);

        Assert.True(query.TryFindNextStep(start, goal, HalfExtents, out var step));
        Assert.True(step.IsOffMeshLink, "Next leg should be the link crossing.");
        Assert.True(Vector3.Distance(step.Position, linkStart) < 0.6f, $"Link start {step.Position}.");
        Assert.True(Vector3.Distance(step.LinkEnd, linkEnd) < 0.6f, $"Link end {step.LinkEnd}.");

        // A plain walk on open ground is not a link.
        Assert.True(query.TryFindNextStep(start, start + new Vector3(3f, 0f, 0f), HalfExtents, out var ground));
        Assert.False(ground.IsOffMeshLink);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChainedOffMeshLinksPreserveFirstCrossingAndDirectionAndRespectFilters(bool tiled)
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(30f, 1f, 30f), Quaternion.Identity);
        // Two walls spanning the floor at Z = -3 and Z = +3
        geometry.AddBox(new Vector3(0f, 1.4f, -3f), new Vector3(30f, 2.8f, 0.6f), Quaternion.Identity);
        geometry.AddBox(new Vector3(0f, 1.4f, 3f), new Vector3(30f, 2.8f, 0.6f), Quaternion.Identity);

        var l1Start = new Vector3(0f, 0f, -3.9f);
        var l1End = new Vector3(0f, 0f, -2.1f);
        var l2Start = new Vector3(6f, 0f, 2.1f);
        var l2End = new Vector3(6f, 0f, 3.9f);
        geometry.AddOffMeshLink(l1Start, l1End, 0.5f, bidirectional: false);
        geometry.AddOffMeshLink(l2Start, l2End, 0.5f, bidirectional: true);

        var world = tiled
            ? NavMeshWorld.BuildTiled(geometry, NavMeshBuildSettings.HumanoidDefault)
            : NavMeshWorld.BuildSolo(geometry, NavMeshBuildSettings.HumanoidDefault);
        var query = world.CreateQuery();

        var start = new Vector3(0f, 0f, -9f);
        var goal = new Vector3(6f, 0f, 9f);

        // From far away, first crossing is Link 1 (not Link 2).
        Assert.True(query.TryFindNextStep(start, goal, HalfExtents, out var farStep));
        Assert.True(farStep.IsOffMeshLink);
        Assert.True(Vector3.Distance(farStep.Position, l1Start) < 0.6f, $"Expected l1Start {l1Start}, got {farStep.Position}.");
        Assert.True(Vector3.Distance(farStep.LinkEnd, l1End) < 0.6f, $"Expected l1End {l1End}, got {farStep.LinkEnd}.");

        // Standing directly on Link 1 start while Link 2 is still ahead must still report Link 1 (not walk through wall).
        Assert.True(query.TryFindNextStep(l1Start, goal, HalfExtents, out var atL1Step));
        Assert.True(atL1Step.IsOffMeshLink, "Standing on l1Start must still report Link 1 even with Link 2 ahead.");
        Assert.True(Vector3.Distance(atL1Step.Position, l1Start) < 0.6f);
        Assert.True(Vector3.Distance(atL1Step.LinkEnd, l1End) < 0.6f);

        // After crossing Link 1, next crossing is Link 2.
        Assert.True(query.TryFindNextStep(l1End, goal, HalfExtents, out var toL2Step));
        Assert.True(toL2Step.IsOffMeshLink);
        Assert.True(Vector3.Distance(toL2Step.Position, l2Start) < 0.6f);
        Assert.True(Vector3.Distance(toL2Step.LinkEnd, l2End) < 0.6f);

        // Bidirectional Link 2 in reverse flips Position and LinkEnd accurately.
        Assert.True(query.TryFindNextStep(l2End, l1End, HalfExtents, out var reverseL2));
        Assert.True(reverseL2.IsOffMeshLink);
        Assert.True(Vector3.Distance(reverseL2.Position, l2End) < 0.6f);
        Assert.True(Vector3.Distance(reverseL2.LinkEnd, l2Start) < 0.6f);

        // Unidirectional Link 1 cannot be traversed in reverse.
        Span<Vector3> buf = stackalloc Vector3[32];
        var revResult = query.PlanPath(l1End, start, buf, HalfExtents);
        Assert.Equal(NavMeshPathStatus.Partial, revResult.Status);
        Assert.True(revResult.IsCorridorPartial);

        // Excluding Jump flag blocks off-mesh link traversal.
        var noJump = new NavMeshFilterConfig(NavMeshFlags.All, NavMeshFlags.Jump);
        var noJumpResult = query.PlanPath(start, goal, buf, HalfExtents, noJump);
        Assert.Equal(NavMeshPathStatus.Partial, noJumpResult.Status);
        Assert.True(noJumpResult.IsCorridorPartial);
    }

    [Fact]
    public void ApproachCornerBeforeOffMeshLinkIsNotSkipped()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(24f, 1f, 24f), Quaternion.Identity);
        // Divider wall along Z = 2 spanning the floor, bridged by an off-mesh link at X = 6.
        geometry.AddBox(new Vector3(0f, 1.4f, 2f), new Vector3(24f, 2.8f, 0.6f), Quaternion.Identity);
        // Interior baffle wall blocking direct line-of-sight from (-6, 0, -6) to (6, 0, 1.1).
        geometry.AddBox(new Vector3(0f, 1.4f, -3f), new Vector3(0.6f, 2.8f, 10f), Quaternion.Identity);
        geometry.AddOffMeshLink(new Vector3(6f, 0f, 1.1f), new Vector3(6f, 0f, 2.9f), 0.5f, bidirectional: true);

        var world = NavMeshWorld.BuildSolo(geometry, NavMeshBuildSettings.HumanoidDefault);
        var query = world.CreateQuery();

        Assert.True(query.TryFindNextStep(new Vector3(-6f, 0f, -5f), new Vector3(6f, 0f, 7f), HalfExtents, out var step));
        Assert.False(step.IsOffMeshLink, "Agent must steer around the interior baffle corner before reaching the link.");
        Assert.True(step.Position.Z < -6f, $"Expected approach corner around baffle end (Z < -6), got {step.Position}.");
    }

    [Fact]
    public void VerticalOffMeshLinkAndStackedFloorsDistinguishElevationIn3D()
    {
        var geometry = new NavMeshGeometryBuilder();
        // Lower floor at Y = 0 covering [-10, 10] x [-10, 10]
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 1f, 20f), Quaternion.Identity);
        // Upper floor at Y = 4.0 (bottom at Y = 3.0 -> 3.0m clearance above Y = 0) overlapping in XZ: [-8, 8] x [0, 8]
        geometry.AddBox(new Vector3(0f, 3.5f, 4f), new Vector3(16f, 1f, 8f), Quaternion.Identity);

        // Vertical off-mesh link connecting lower floor (0, 0, -1) to upper floor (0, 4.0, 1.5)
        var lowerEntry = new Vector3(0f, 0f, -1f);
        var upperExit = new Vector3(0f, 4.0f, 1.5f);
        geometry.AddOffMeshLink(lowerEntry, upperExit, 0.6f, bidirectional: true);

        var world = NavMeshWorld.BuildSolo(geometry, NavMeshBuildSettings.HumanoidDefault);
        var query = world.CreateQuery();
        var tightExtents = new Vector3(1.5f, 1.0f, 1.5f);

        // Climbing up: lower -> upper via link
        Assert.True(query.TryFindNextStep(new Vector3(0f, 0f, -5f), new Vector3(0f, 4.0f, 5f), tightExtents, out var climb));
        Assert.True(climb.IsOffMeshLink);
        Assert.InRange(climb.Position.Y, -0.4f, 0.6f);
        Assert.InRange(climb.LinkEnd.Y, 3.6f, 4.6f);

        // Descending: upper -> lower via link
        Assert.True(query.TryFindNextStep(new Vector3(0f, 4.0f, 5f), new Vector3(0f, 0f, -5f), tightExtents, out var descend));
        Assert.True(descend.IsOffMeshLink);
        Assert.InRange(descend.Position.Y, 3.6f, 4.6f);
        Assert.InRange(descend.LinkEnd.Y, -0.4f, 0.6f);

        // Goal directly above start in XZ but on different Y floor resolves onto the upper floor in 3D.
        Span<Vector3> path = stackalloc Vector3[32];
        var verticalResult = query.PlanPath(new Vector3(0f, 0f, 4f), new Vector3(0f, 4.0f, 4f), path, tightExtents);
        Assert.Equal(NavMeshPathStatus.Complete, verticalResult.Status);
        Assert.InRange(verticalResult.ProjectedStart!.Value.Y, -0.4f, 0.6f);
        Assert.InRange(verticalResult.ProjectedGoal!.Value.Y, 3.6f, 4.6f);
        Assert.True(Vector3.Distance(path[verticalResult.Count - 1], verticalResult.ProjectedGoal.Value) < 1e-3f);
    }

    [Fact]
    public void ShortPrefixSteeringStillMakesProgressOnRoutesWithMoreThanEightTurns()
    {
        var geometry = new NavMeshGeometryBuilder();
        const int lanes = 8;
        const float laneWidth = 3.5f;
        const float laneLength = 16f;
        var totalWidth = lanes * laneWidth;

        geometry.AddBox(new Vector3(totalWidth * 0.5f, -0.5f, laneLength * 0.5f), new Vector3(totalWidth, 1f, laneLength), Quaternion.Identity);
        for (var i = 1; i < lanes; i++)
        {
            var wallX = i * laneWidth;
            var wallLen = laneLength - 3.5f;
            var wallCenterZ = (i % 2 == 1) ? wallLen * 0.5f : 3.5f + wallLen * 0.5f;
            geometry.AddBox(new Vector3(wallX, 1.4f, wallCenterZ), new Vector3(0.6f, 2.8f, wallLen), Quaternion.Identity);
        }

        var world = NavMeshWorld.BuildSolo(geometry, NavMeshBuildSettings.HumanoidDefault);
        var query = world.CreateQuery();
        var start = new Vector3(1.75f, 0f, 1.75f);
        var goal = new Vector3((lanes - 1) * laneWidth + 1.75f, 0f, 1.75f);

        Span<Vector3> full = stackalloc Vector3[64];
        var fullResult = query.PlanPath(start, goal, full, HalfExtents);
        Assert.Equal(NavMeshPathStatus.Complete, fullResult.Status);
        Assert.True(fullResult.Count > 8, $"Expected route with > 8 waypoints to exercise 8-point steering prefix, got {fullResult.Count}.");

        Assert.True(query.TryFindNextWaypoint(start, goal, HalfExtents, out var nextWp));
        Assert.True(Vector3.Distance(nextWp, start) > 0.25f);

        Assert.True(query.TryFindNextStep(start, goal, HalfExtents, out var nextStep));
        Assert.False(nextStep.IsOffMeshLink);
        Assert.True(Vector3.Distance(nextStep.Position, start) > 0.25f);
    }
}
