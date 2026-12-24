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
}
