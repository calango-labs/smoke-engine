using System.Numerics;
using Xunit;

namespace Smoke.Navigation.Tests;

public sealed class TiledNavigationTests
{
    private static readonly NavigationCell EastPortal = new(15, 1);

    private static TiledNavigation Bake(int width, int height, TestLayout? layout = null) =>
        TiledNavigation.Bake(new NavigationGrid(width, height), layout ?? new TestLayout());

    [Fact]
    public void BakingTheSameGridTwiceProducesTheSameGraph()
    {
        var first = Bake(3, 2);
        var second = Bake(3, 2);
        Assert.Equal(first.NodeCount, second.NodeCount);
        Assert.Equal(first.EdgeCount, second.EdgeCount);
        for (var region = 0; region < first.RegionCount; region++)
        {
            Assert.Equal(first.GetChecksum(region), second.GetChecksum(region));
            Assert.Equal(first.GetChecksum(region), first.GetLayoutChecksum(region));
        }

        for (var node = 0; node < first.NodeCount; node++)
        {
            Assert.Equal(first.GetEdgeTargets(node).ToArray(), second.GetEdgeTargets(node).ToArray());
            Assert.Equal(first.GetEdgeCosts(node).ToArray(), second.GetEdgeCosts(node).ToArray());
        }
    }

    [Fact]
    public void EveryInteriorBoundaryHasAPortalPerOpenColumnAndExteriorSidesAreClosed()
    {
        var navigation = Bake(2, 1);
        // One landmark and the 14 interior boundary columns per region; the other sides are exterior.
        Assert.Equal(2 * (1 + 14), navigation.NodeCount);
        foreach (var node in Enumerable.Range(0, navigation.NodeCount))
        {
            var (region, cell) = navigation.GetNode(node);
            if (node == navigation.GetLandmark(region))
                continue;
            Assert.Equal(region == 0 ? 15 : 0, cell.X);
        }
    }

    [Fact]
    public void RoutesCostOnePlusTheHeightDifferencePerMove()
    {
        var flat = Bake(2, 1);
        Assert.NotNull(flat.FindRoute(flat.GetLandmark(0), flat.GetLandmark(1)));
        Assert.Equal(16, new NavigationAgent(flat, 0, flat.GetLandmark(0), flat.GetLandmark(1)).TotalCost);

        // The ground rises one unit per two columns: 14 moves cost 14 + 7, the crossing climbs one unit, then one move.
        var ramp = Bake(2, 1, new TestLayout(ramp: true));
        Assert.Equal(24, new NavigationAgent(ramp, 0, ramp.GetLandmark(0), ramp.GetLandmark(1)).TotalCost);
    }

    private static int FindNode(TiledNavigation navigation, int region, NavigationCell cell)
    {
        var (start, end) = navigation.GetRegionNodes(region);
        for (var node = start; node < end; node++)
        {
            if (navigation.GetNode(node).Cell == cell)
                return node;
        }

        throw new InvalidOperationException("No such portal.");
    }

    [Fact]
    public void AgentsWalkOneCostUnitPerTickAndArrive()
    {
        var navigation = Bake(2, 1);
        var agent = new NavigationAgent(navigation, 7, navigation.GetLandmark(0), navigation.GetLandmark(1));
        Assert.Equal(NavigationAgentStatus.Moving, agent.Status);
        for (var tick = 0; tick < agent.TotalCost; tick++)
        {
            Assert.False(agent.HasArrived);
            agent.Advance();
        }

        Assert.True(agent.HasArrived);
        Assert.Equal(1, agent.RegionId);
        agent.Advance();
        Assert.True(agent.HasArrived);
    }

    [Fact]
    public void AgentsStepWithoutAllocatingWhileTheOverlayIsUnchanged()
    {
        var navigation = Bake(3, 1);
        var agent = new NavigationAgent(navigation, 0, navigation.GetLandmark(0), navigation.GetLandmark(2));
        agent.Advance();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var tick = 0; tick < 20; tick++)
            agent.Advance();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void ObstaclesRebakeTheirRegionAndAgentsReplanLazily()
    {
        var navigation = Bake(2, 1);
        var agent = new NavigationAgent(navigation, 0, navigation.GetLandmark(0), navigation.GetLandmark(1));
        var planned = agent.TotalCost;
        var revision = navigation.Revision;

        Assert.True(navigation.SetBlocked(0, EastPortal, blocked: true));
        Assert.False(navigation.SetBlocked(0, EastPortal, blocked: true));
        Assert.Equal(1, navigation.ObstacleCount);
        Assert.Equal(revision + 1, navigation.Revision);
        Assert.Equal(1, navigation.GetRegionRevision(0));
        Assert.Equal(0, navigation.GetRegionRevision(1));
        Assert.True(navigation.IsBlocked(0, EastPortal));
        Assert.False(navigation.IsWalkable(0, EastPortal));
        Assert.Equal(TiledNavigation.Unreachable, navigation.GetEdgeCost(FindNode(navigation, 0, EastPortal), FindNode(navigation, 1, new NavigationCell(0, 1))));

        Assert.Equal(0, agent.Replans);
        agent.Advance();
        Assert.Equal(1, agent.Replans);
        Assert.Equal(planned + 2, agent.TotalCost);

        navigation.SetBlocked(0, EastPortal, blocked: false);
        Assert.Equal(0, navigation.ObstacleCount);
    }

    [Fact]
    public void BlockingEveryPortalMakesTheGoalUnreachableUntilReopened()
    {
        var navigation = Bake(2, 1);
        var agent = new NavigationAgent(navigation, 0, navigation.GetLandmark(0), navigation.GetLandmark(1));
        for (var row = 1; row < 15; row++)
            navigation.SetBlocked(0, new NavigationCell(15, row), blocked: true);
        Assert.Null(navigation.FindRoute(navigation.GetLandmark(0), navigation.GetLandmark(1)));
        agent.Refresh();
        Assert.Equal(NavigationAgentStatus.Unreachable, agent.Status);

        navigation.SetBlocked(0, new NavigationCell(15, 5), blocked: false);
        agent.Refresh();
        Assert.Equal(NavigationAgentStatus.Moving, agent.Status);
    }

    [Fact]
    public void CapturedObstaclesAndAgentsRestoreOnAFreshBake()
    {
        var navigation = Bake(2, 1);
        navigation.SetBlocked(0, EastPortal, blocked: true);
        navigation.SetBlocked(1, new NavigationCell(5, 5), blocked: true);
        var agent = new NavigationAgent(navigation, 3, navigation.GetLandmark(0), navigation.GetLandmark(1));
        for (var tick = 0; tick < 6; tick++)
            agent.Advance();

        var obstacles = navigation.CaptureObstacles();
        var state = agent.Capture();
        Assert.Equal([new NavigationObstacle(0, EastPortal), new NavigationObstacle(1, new NavigationCell(5, 5))], obstacles);

        var restored = Bake(2, 1);
        restored.RestoreObstacles(obstacles);
        var copy = NavigationAgent.Restore(restored, state);
        Assert.Equal(obstacles, restored.CaptureObstacles());
        Assert.Equal(state.Route, copy.Capture().Route);
        Assert.Equal(state.Leg, copy.Leg);
        Assert.Equal(state.Progress, copy.Progress);
        for (var tick = 0; tick < 40; tick++)
        {
            agent.Advance();
            copy.Advance();
        }

        Assert.True(agent.HasArrived);
        Assert.True(copy.HasArrived);
        Assert.Equal(agent.Capture().Route, copy.Capture().Route);
    }

    [Fact]
    public void MalformedAgentStatesAreRejected()
    {
        var navigation = Bake(2, 1);
        var agent = new NavigationAgent(navigation, 0, navigation.GetLandmark(0), navigation.GetLandmark(1));
        var state = agent.Capture();
        NavigationAgent.Validate(navigation, state);
        Assert.Throws<ArgumentException>(() => NavigationAgent.Validate(navigation, state with { Progress = -1 }));
        Assert.Throws<ArgumentException>(() => NavigationAgent.Validate(navigation, state with { Route = [navigation.NodeCount] }));
        Assert.Throws<ArgumentException>(() => NavigationAgent.Validate(navigation, state with { Leg = state.Route.Length }));
    }

    [Fact]
    public void TilesMustMatchTheirRegionLayoutKindAndChecksum()
    {
        var layout = new TestLayout(layoutKind: 4);
        var navigation = Bake(2, 1, layout);
        Assert.Equal(4, navigation.LayoutKind);
        var grid = navigation.Grid;
        using var tile = TestLayout.CreateTile(grid, 0, layout);
        navigation.ValidateTile(tile, 0);
        Assert.Equal(navigation.GetChecksum(0), tile.Checksum);
        Assert.Equal(navigation.GetLayoutChecksum(0), tile.GetLayoutChecksum(navigation.Blocked(0)));

        Assert.Throws<ArgumentException>(() => navigation.ValidateTile(tile, 1));
        using var otherKind = TestLayout.CreateTile(grid, 0, new TestLayout(layoutKind: 5));
        Assert.Throws<InvalidOperationException>(() => navigation.ValidateTile(otherKind, 0));
        using var otherHeights = TestLayout.CreateTile(grid, 0, new TestLayout(layoutKind: 4, ramp: true));
        Assert.Throws<InvalidOperationException>(() => navigation.ValidateTile(otherHeights, 0));

        var released = TestLayout.CreateTile(grid, 0, layout);
        released.Dispose();
        Assert.Throws<ObjectDisposedException>(() => navigation.ValidateTile(released, 0));
    }

    [Fact]
    public void DetailedCellsFollowTheCanonicalRouteOnTheResidentTile()
    {
        var layout = new TestLayout();
        var navigation = Bake(2, 1, layout);
        using var tile = TestLayout.CreateTile(navigation.Grid, 0, layout);
        var agent = new NavigationAgent(navigation, 0, navigation.GetLandmark(0), navigation.GetLandmark(1));
        Assert.Equal(new NavigationCell(1, 1), agent.GetDetailedCell(tile));
        agent.Advance();
        agent.Advance();
        var cell = agent.GetDetailedCell(tile);
        Assert.Equal(cell, agent.GetCanonicalCell());
        Assert.Equal(1, Math.Abs(cell.X - 1) + Math.Abs(cell.Y - 1) - 1);
        Assert.Equal(tile.GetWorldPosition(navigation.Grid, cell), agent.GetDetailedPosition(tile));
    }

    [Fact]
    public void LocalAndWorldPositionsPlaceSurfacesInTheGrid()
    {
        var layout = new TestLayout(deck: true);
        var grid = new NavigationGrid(2, 2);
        using var tile = TestLayout.CreateTile(grid, 3, layout);
        var deck = new NavigationCell(TestLayout.DeckColumn, TestLayout.DeckColumn, 1);
        Assert.Equal(TestLayout.DeckRise, tile.GetSurfaceHeight(deck));
        Assert.Equal(new Vector3(8, 2f, 8), tile.GetLocalPosition(deck));
        Assert.Equal(new Vector3(24, 2f, 24), tile.GetWorldPosition(grid, deck));
        Assert.Throws<ArgumentException>(() => tile.GetSurfaceHeight(new NavigationCell(0, 0, 1)));
        Assert.Equal(3, grid.GetRegionAt(new Vector3(20, 0, 19.2f)));
        Assert.Equal(-1, grid.GetRegionAt(new Vector3(-1, 0, 3)));
        Assert.Equal(-1, grid.GetRegionAt(new Vector3(3, 0, 32)));
    }

    [Fact]
    public void ColumnsMustFillFromTheGroundWithClearanceBetweenSurfaces()
    {
        var walkable = new bool[HeightfieldLayout.CellCount];
        var heights = new byte[HeightfieldLayout.CellCount];
        walkable[HeightfieldLayout.Index(0, 0, 1)] = true;
        Assert.Throws<InvalidOperationException>(() => NavigationTile.FromLayout(0, 0, walkable, heights));

        walkable[HeightfieldLayout.Index(0, 0, 0)] = true;
        heights[HeightfieldLayout.Index(0, 0, 1)] = HeightfieldLayout.Clearance - 1;
        Assert.Throws<InvalidOperationException>(() => NavigationTile.FromLayout(0, 0, walkable, heights));

        heights[HeightfieldLayout.Index(0, 0, 1)] = HeightfieldLayout.Clearance;
        using var tile = NavigationTile.FromLayout(0, 0, walkable, heights);
        Assert.True(tile.IsWalkable(new NavigationCell(0, 0, 1)));
        Assert.Throws<ArgumentException>(() => NavigationTile.FromLayout(0, 0, new bool[3], new byte[3]));
    }
}

public sealed class NavigationOcclusionTests
{
    private static readonly NavigationOcclusionProfile Profile = new(ObstacleHeight: 1.75f, DeckThickness: 1);

    [Fact]
    public void OpenGroundIsClearAboveItAndTheWorldEdgeBlocks()
    {
        var navigation = TiledNavigation.Bake(new NavigationGrid(1, 1), new TestLayout());
        Assert.True(NavigationOcclusion.HasClearSegment(navigation, new Vector3(3, 1, 3), new Vector3(12, 1, 3), Profile));
        Assert.False(NavigationOcclusion.HasClearSegment(navigation, new Vector3(3, 0, 3), new Vector3(12, 0, 3), Profile));
        Assert.False(NavigationOcclusion.HasClearSegment(navigation, new Vector3(3, 1, 3), new Vector3(20, 1, 3), Profile));
        Assert.True(NavigationOcclusion.Occludes(navigation, -1, 0, 5f, 6f, Profile));
    }

    [Fact]
    public void ClosedColumnsBlockAtAnyHeightAndObstaclesOnlyBelowTheirHeight()
    {
        var walled = TiledNavigation.Bake(new NavigationGrid(1, 1), new TestLayout(wall: true));
        Assert.False(NavigationOcclusion.HasClearSegment(walled, new Vector3(3, 50, 3), new Vector3(12, 50, 3), Profile));

        var navigation = TiledNavigation.Bake(new NavigationGrid(1, 1), new TestLayout());
        navigation.SetBlocked(0, new NavigationCell(8, 3), blocked: true);
        Assert.False(NavigationOcclusion.HasClearSegment(navigation, new Vector3(3, 1, 3), new Vector3(12, 1, 3), Profile));
        Assert.True(NavigationOcclusion.HasClearSegment(navigation, new Vector3(3, 2, 3), new Vector3(12, 2, 3), Profile));
    }

    [Fact]
    public void DecksBlockOnlyWithinTheirThickness()
    {
        var navigation = TiledNavigation.Bake(new NavigationGrid(1, 1), new TestLayout(deck: true));
        var column = TestLayout.DeckColumn;
        // The deck top is at 2.0 and one unit (0.25) thick.
        Assert.True(NavigationOcclusion.HasClearSegment(navigation, new Vector3(column, 1f, 3), new Vector3(column, 1f, 12), Profile));
        Assert.False(NavigationOcclusion.HasClearSegment(navigation, new Vector3(column, 1.9f, 3), new Vector3(column, 1.9f, 12), Profile));
        Assert.True(NavigationOcclusion.HasClearSegment(navigation, new Vector3(column, 2.5f, 3), new Vector3(column, 2.5f, 12), Profile));
    }

    [Fact]
    public void FindsTheFractionWhereAForeignColumnFirstBlocksTheSegment()
    {
        var navigation = TiledNavigation.Bake(new NavigationGrid(2, 1), new TestLayout());
        navigation.SetBlocked(1, new NavigationCell(4, 3), blocked: true);
        var start = new Vector3(3, 1, 3);
        var end = new Vector3(28, 1, 3);
        Assert.True(NavigationOcclusion.TryFindOcclusion(navigation, start, end, ignoredRegion: 0, Profile, out var fraction));
        Assert.Equal(16.5f / 25f, fraction, 1e-4f);
        Assert.False(NavigationOcclusion.TryFindOcclusion(navigation, start, end, ignoredRegion: 1, Profile, out fraction));
        Assert.Equal(0f, fraction);
    }

    [Fact]
    public void SegmentQueriesDoNotAllocate()
    {
        var navigation = TiledNavigation.Bake(new NavigationGrid(2, 1), new TestLayout());
        var start = new Vector3(3, 1, 3);
        var end = new Vector3(28, 1, 6);
        NavigationOcclusion.HasClearSegment(navigation, start, end, Profile);
        NavigationOcclusion.TryFindOcclusion(navigation, start, end, 0, Profile, out _);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var run = 0; run < 50; run++)
        {
            NavigationOcclusion.HasClearSegment(navigation, start, end, Profile);
            NavigationOcclusion.TryFindOcclusion(navigation, start, end, 0, Profile, out _);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
