using System.Numerics;
using Xunit;

namespace Smoke.Navigation.Tests;

public sealed class NavMeshPolygonTests
{
    private sealed class Outline : INavMeshPolygonVisitor
    {
        public int Count;
        public int OtherAreas;
        public Vector3 Min = new(float.PositiveInfinity);
        public Vector3 Max = new(float.NegativeInfinity);
        public float BorderLength;

        public void Polygon(ReadOnlySpan<Vector3> vertices, NavMeshArea area, uint borders)
        {
            Count++;
            OtherAreas += area == NavMeshArea.Walkable ? 0 : 1;
            for (var i = 0; i < vertices.Length; i++)
            {
                Min = Vector3.Min(Min, vertices[i]);
                Max = Vector3.Max(Max, vertices[i]);
                if ((borders & (1u << i)) != 0)
                    BorderLength += Vector3.Distance(vertices[i], vertices[(i + 1) % vertices.Length]);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PolygonsCoverTheWalkableGroundInTheAskedRegion(bool tiled)
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new(0f, -0.5f, 0f), new(40f, 1f, 40f), Quaternion.Identity);
        var settings = new NavMeshBuildSettings();
        var world = tiled ? NavMeshWorld.BuildTiled(geometry, settings) : NavMeshWorld.BuildSolo(geometry, settings);

        var all = Visit(world, 100f);
        Assert.Equal(0, all.OtherAreas);
        Assert.InRange(all.Min.X, -20f, -19f);
        Assert.InRange(all.Max.Z, 19f, 20f);
        // Only the outline is a border, also where tiles meet.
        Assert.InRange(all.BorderLength, 4f * 38f, 4f * 40f);

        var outside = new Outline();
        world.VisitPolygons(new(30f, -1f, 30f), new(40f, 1f, 40f), outside);
        Assert.Equal(0, outside.Count);

        var outline = all.BorderLength;
        var before = GC.GetAllocatedBytesForCurrentThread();
        world.VisitPolygons(new(-100f), new(100f), all);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
        if (!tiled)
            return;

        Assert.InRange(Visit(world, 3f).Count, 1, all.Count / 2 - 1);
        // An obstacle opens a hole, and its edges are borders.
        world.AddBoxObstacle(new(0f, 0f, 0f), new(2f, 1f, 2f));
        while (!world.UpdateDynamicObstacles()) { }
        Assert.True(Visit(world, 100f).BorderLength > outline + 12f);
    }

    private static Outline Visit(NavMeshWorld world, float reach)
    {
        var outline = new Outline();
        world.VisitPolygons(new(-reach), new(reach), outline);
        return outline;
    }
}
