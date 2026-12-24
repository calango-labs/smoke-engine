using Xunit;

namespace Smoke.Navigation.Tests;

public sealed class RegionFlowFieldTests
{
    [Fact]
    public void OverlappingDestinationsLeadToNearestThroughCardinalSteps()
    {
        var grid = new NavigationGrid(7, 6);
        var field = new RegionFlowField(grid);
        field.AddDestination(grid.GetRegion(0, 0), 2);
        field.AddDestination(grid.GetRegion(3, 2), 2);
        Assert.False(field.TryGetStep(grid.GetRegion(6, 5), out _));
        Assert.True(field.TryGetStep(grid.GetRegion(2, 2), out var next));
        Assert.Equal(grid.GetRegion(3, 2), next);
        Assert.False(field.TryGetStep(next, out _));
        Assert.True(field.TryGetStep(grid.GetRegion(1, 1), out var corner));
        Assert.Equal(grid.GetRegion(0, 1), corner);
        field.Clear();
        Assert.False(field.TryGetStep(corner, out _));
    }
}
