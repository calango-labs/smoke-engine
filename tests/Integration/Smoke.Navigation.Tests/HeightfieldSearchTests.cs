using System.Numerics;
using Xunit;

namespace Smoke.Navigation.Tests;

public sealed class HeightfieldSearchTests
{
    private static ulong[] OpenGround(out byte[] heights)
    {
        var walkable = new ulong[HeightfieldLayout.MaskWords];
        heights = new byte[HeightfieldLayout.CellCount];
        for (var y = 0; y < HeightfieldLayout.Size; y++)
            for (var x = 0; x < HeightfieldLayout.Size; x++)
                HeightfieldLayout.SetBit(walkable, HeightfieldLayout.Index(x, y, 0));
        return walkable;
    }

    [Fact]
    public void HeightfieldSearchFindsPath()
    {
        var walkable = OpenGround(out var heights);
        var scratch = new HeightfieldScratch();
        var cost = HeightfieldSearch.FindPath(walkable, heights, new NavigationCell(0, 0), new NavigationCell(3, 4), scratch, scratch.Path);
        Assert.Equal(7, cost);
        Assert.Equal(8, scratch.Path.Count);
    }

    [Fact]
    public void MovesCostOnePlusTheHeightDifferenceAndCliffsAreClosed()
    {
        Assert.Equal(1, HeightfieldSearch.StepCost(4, 4));
        Assert.Equal(3, HeightfieldSearch.StepCost(4, 6));
        Assert.Equal(3, HeightfieldSearch.StepCost(6, 4));
        Assert.Equal(-1, HeightfieldSearch.StepCost(4, 7));

        var walkable = OpenGround(out var heights);
        // A cliff column across the whole tile cannot be crossed.
        for (var y = 0; y < HeightfieldLayout.Size; y++)
            heights[HeightfieldLayout.Index(5, y)] = HeightfieldLayout.MaxStep + 1;
        var scratch = new HeightfieldScratch();
        Assert.Equal(-1, HeightfieldSearch.FindPath(walkable, heights, new NavigationCell(0, 0), new NavigationCell(9, 0), scratch, path: null));
        Assert.Equal(4, HeightfieldSearch.FindPath(walkable, heights, new NavigationCell(0, 0), new NavigationCell(4, 0), scratch, path: null));
    }

    [Fact]
    public void EqualInputsProduceEqualPathsAndDistancesMatchSearchCosts()
    {
        var walkable = OpenGround(out var heights);
        for (var x = 3; x < 12; x++)
            heights[HeightfieldLayout.Index(x, 5)] = (byte)(x % 3);
        var first = new HeightfieldScratch();
        var second = new HeightfieldScratch();
        var start = new NavigationCell(1, 1);
        var goal = new NavigationCell(14, 9);
        var firstCost = HeightfieldSearch.FindPath(walkable, heights, start, goal, first, first.Path);
        var secondCost = HeightfieldSearch.FindPath(walkable, heights, start, goal, second, second.Path);
        Assert.Equal(firstCost, secondCost);
        Assert.Equal(first.Path, second.Path);

        var distances = new int[HeightfieldLayout.CellCount];
        HeightfieldSearch.Distances(walkable, heights, start, distances, first);
        Assert.Equal(firstCost, distances[HeightfieldLayout.Index(goal)]);
        Assert.Equal(-1, distances[HeightfieldLayout.Index(4, 4, 1)]);
    }

    [Fact]
    public void SearchWithReusedScratchDoesNotAllocate()
    {
        var walkable = OpenGround(out var heights);
        var scratch = new HeightfieldScratch();
        var start = new NavigationCell(0, 0);
        var goal = new NavigationCell(15, 15);
        HeightfieldSearch.FindPath(walkable, heights, start, goal, scratch, path: null);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var run = 0; run < 20; run++)
            HeightfieldSearch.FindPath(walkable, heights, start, goal, scratch, path: null);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void RouteReplansOnlyWhenTheGoalOrRevisionChangesAndFollowsWaypoints()
    {
        var walkable = OpenGround(out var heights);
        var blocked = new ulong[HeightfieldLayout.MaskWords];
        var scratch = new HeightfieldScratch();
        var route = new HeightfieldRoute();
        var start = new NavigationCell(0, 0);
        var goal = new NavigationCell(4, 0);
        Assert.True(route.Replan(start, goal, revision: 1, walkable, blocked, heights, scratch));
        Assert.False(route.Replan(start, goal, revision: 1, walkable, blocked, heights, scratch));
        Assert.True(route.IsReachable);
        Assert.Equal(new NavigationCell(0, 0), route.NextWaypoint(new Vector2(10, 10), 0.5f));
        Assert.Equal(new NavigationCell(1, 0), route.NextWaypoint(new Vector2(0, 0), 0.5f));

        // A blocked goal makes the route unreachable at the new revision.
        HeightfieldLayout.SetBit(blocked, HeightfieldLayout.Index(goal));
        Assert.True(route.Replan(start, goal, revision: 2, walkable, blocked, heights, scratch));
        Assert.False(route.IsReachable);
    }

    [Fact]
    public void OverlayChecksumsDependOnOpenSurfacesAndHeightsAndKeepTheStartOpen()
    {
        var walkable = OpenGround(out var heights);
        var blocked = new ulong[HeightfieldLayout.MaskWords];
        var open = HeightfieldLayout.ComputeChecksum(3, walkable, heights, blocked);
        Assert.Equal(open, HeightfieldLayout.ComputeChecksum(3, walkable, heights, default));
        Assert.NotEqual(open, HeightfieldLayout.ComputeChecksum(4, walkable, heights, blocked));

        var cell = HeightfieldLayout.Index(2, 2);
        HeightfieldLayout.SetBit(blocked, cell);
        Assert.NotEqual(open, HeightfieldLayout.ComputeChecksum(3, walkable, heights, blocked));

        var effective = new ulong[HeightfieldLayout.MaskWords];
        HeightfieldLayout.Combine(walkable, blocked, effective);
        Assert.False(HeightfieldLayout.IsSet(effective, cell));
        HeightfieldLayout.CombineKeepingStart(walkable, blocked, new NavigationCell(2, 2), effective);
        Assert.True(HeightfieldLayout.IsSet(effective, cell));
    }
}

public sealed class HeightfieldDdaTests
{
    private struct Recorder : HeightfieldDda.IColumnVisitor
    {
        public List<(int X, int Z)> Columns;
        public int StopAfter;

        public bool Visit(int x, int z, float minY, float maxY)
        {
            Columns.Add((x, z));
            return Columns.Count < StopAfter;
        }
    }

    [Fact]
    public void TraversalVisitsEachColumnOfTheSegmentInOrder()
    {
        var recorder = new Recorder { Columns = [], StopAfter = int.MaxValue };
        Assert.True(HeightfieldDda.Traverse(new Vector3(0, 0, 0), new Vector3(3, 0, 0), ref recorder));
        Assert.Equal([(0, 0), (1, 0), (2, 0), (3, 0)], recorder.Columns);
    }

    [Fact]
    public void TraversalStopsWhenTheVisitorRefuses()
    {
        var recorder = new Recorder { Columns = [], StopAfter = 2 };
        Assert.False(HeightfieldDda.Traverse(new Vector3(0, 0, 0), new Vector3(0, 0, 5), ref recorder));
        Assert.Equal([(0, 0), (0, 1)], recorder.Columns);
    }

    [Fact]
    public void ColumnsAreCenteredOnTheirCoordinate()
    {
        Assert.Equal(0, HeightfieldDda.Column(0.49f));
        Assert.Equal(1, HeightfieldDda.Column(0.5f));
        Assert.Equal(-1, HeightfieldDda.Column(-0.6f));
    }
}

public sealed class GraphRouteSearchTests
{
    [Fact]
    public void FindsTheCheapestRouteSkipsClosedEdgesAndBreaksTiesByNodeOrder()
    {
        // 0 -> 1 -> 3 and 0 -> 2 -> 3 cost the same; node order prefers the route through 1.
        var search = new GraphRouteSearch([0, 2, 3, 4, 4], [1, 2, 3, 3]);
        search.AddStart(0);
        var route = search.Find(3, [1, 1, 1, 1], out var initial);
        Assert.Equal([0, 1, 3], route!);
        Assert.Equal(0, initial);

        search.Reset();
        search.AddStart(0, cost: 5);
        Assert.Equal([0, 2, 3], search.Find(3, [-1, 1, 1, 1], out initial)!);
        Assert.Equal(5, initial);

        search.Reset();
        search.AddStart(0);
        Assert.Null(search.Find(3, [-1, -1, 1, 1], out initial));
        Assert.Equal(-1, initial);
    }

    [Fact]
    public void RejectsMalformedGraphs()
    {
        Assert.Throws<ArgumentException>(() => new GraphRouteSearch([0, 2], [0]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GraphRouteSearch([0, 1], [1]));
    }
}
