using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Physics;
using Smoke.World;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class SurfaceWetnessTests
{
    [Fact]
    public void RainOcclusionLayoutSupportsPowerOfTwoResolutionsAndPreservesDefault128()
    {
        Assert.Equal(128, RainOcclusionLayout.Resolution);
        Assert.Equal(128 * 128, RainOcclusionLayout.CellCount);
        Assert.Equal(256, RainOcclusionLayout.HighResolution);

        Assert.True(RainOcclusionLayout.IsValidResolution(16));
        Assert.True(RainOcclusionLayout.IsValidResolution(128));
        Assert.True(RainOcclusionLayout.IsValidResolution(256));
        Assert.True(RainOcclusionLayout.IsValidResolution(1024));
        Assert.False(RainOcclusionLayout.IsValidResolution(0));
        Assert.False(RainOcclusionLayout.IsValidResolution(12));
        Assert.False(RainOcclusionLayout.IsValidResolution(192));
        Assert.False(RainOcclusionLayout.IsValidResolution(2048));

        Assert.Equal(128, RainOcclusionLayout.ResolutionForCellCount(128 * 128));
        Assert.Equal(256, RainOcclusionLayout.ResolutionForCellCount(256 * 256));
        Assert.Equal(0, RainOcclusionLayout.ResolutionForCellCount(128 * 256));
        Assert.Equal(0, RainOcclusionLayout.ResolutionForCellCount(100 * 100));
        Assert.Equal(0, RainOcclusionLayout.ResolutionForCellCount(0));

        Assert.Equal(RainOcclusionLayout.IndexOf(5, -3), RainOcclusionLayout.IndexOf(5, -3, 128));
        Assert.Equal(RainOcclusionLayout.WindowOrigin(new Vector3(12f, 0f, -8f)),
            RainOcclusionLayout.WindowOrigin(new Vector3(12f, 0f, -8f), 128));
        var origin256 = RainOcclusionLayout.WindowOrigin(Vector3.Zero, 256);
        Assert.Equal((-128, -128), origin256);
    }

    [Fact]
    public void VerticalTeleportRestartsPartiallyMeasuredWindow()
    {
        using var world = new PhysicsWorld(Vector3.Zero);
        var grid = new RainOcclusionGrid(16);
        grid.Update(world, Vector3.Zero, rayBudget: 64);
        grid.Update(world, new Vector3(0f, 80f, 0f), rayBudget: 16);
        Assert.Equal(16 * 16 - 16, grid.PendingCells);
    }

    [Theory]
    [InlineData(128)]
    [InlineData(256)]
    public void OcclusionGridSkipsCompletedWindowAllocatesZeroAndHandlesMovesAndInvalidation(int resolution)
    {
        using var world = new PhysicsWorld(Vector3.Zero);
        world.AddStaticBox(new Vector3(400f, 1f, 400f), new Vector3(0f, -0.5f, 0f));
        world.AddStaticBox(new Vector3(4f, 0.2f, 4f), new Vector3(4f, 3.1f, 4f));

        var grid = resolution == 128 ? new RainOcclusionGrid() : new RainOcclusionGrid(resolution);
        Assert.Equal(resolution, grid.Resolution);
        Assert.Equal(resolution * resolution, grid.Heights.Length);
        var eye = new Vector3(0.1f, 1.7f, 0.1f);

        Assert.Equal(64, grid.Update(world, eye, rayBudget: 64));
        Assert.Equal(0f, Height(grid, 0.2f, 0.2f), 3);
        Assert.Equal(RainOcclusionLayout.Unknown, Height(grid, resolution * 0.4f, resolution * 0.4f));

        grid.Update(world, eye, rayBudget: resolution * resolution);
        Assert.Equal(0, grid.PendingCells);
        Assert.Equal(3.2f, Height(grid, 4f, 4f), 3);
        Assert.Equal(0f, Height(grid, -4f, -4f), 3);

        // Steady state hits the completion latch with 0 rays and 0 managed allocations.
        Assert.Equal(0, grid.Update(world, eye, rayBudget: 1000));
        var steadyRays = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 16; i++)
            steadyRays += grid.Update(world, eye, rayBudget: 1000);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, steadyRays);
        Assert.Equal(0L, allocated);

        // Moving by one cell uncovers exactly one column of cells.
        Assert.Equal(resolution, grid.Update(world, eye + new Vector3(RainOcclusionLayout.CellSize, 0f, 0f), rayBudget: 2048));
        Assert.Equal(0, grid.Update(world, eye + new Vector3(RainOcclusionLayout.CellSize, 0f, 0f), rayBudget: 2048));

        // Partial invalidation keeps the previous height until re-measured (no one-frame flash).
        grid.InvalidateBounds(new Vector3(3.5f, 0f, 3.5f), new Vector3(4.5f, 4f, 4.5f));
        Assert.Equal(3.2f, Height(grid, 4f, 4f), 3);
        Assert.True(grid.Update(world, eye + new Vector3(RainOcclusionLayout.CellSize, 0f, 0f), rayBudget: 2048) > 0);

        // Vertical teleport beyond 64 m keeps existing heights and re-measures from the new altitude.
        Assert.True(grid.Update(world, eye + new Vector3(RainOcclusionLayout.CellSize, 80f, 0f), rayBudget: 2048) > 0);
        Assert.Equal(3.2f, Height(grid, 4f, 4f), 3);
        // Full invalidation clears heights back to Unknown and restarts pending count.
        grid.InvalidateAll();
        Assert.Equal(resolution * resolution, grid.PendingCells);
        Assert.Equal(RainOcclusionLayout.Unknown, Height(grid, 4f, 4f));
    }

    [Fact]
    public void RendererAccepts128And256OcclusionMapsRejectsInvalidSizesAndUsesSoftDefaultSkyLight()
    {
        using var renderer = new VulkanViewportRenderer(0, 0);
        Assert.False(renderer.HasRainOcclusionAllocation);
        Assert.Equal(0.85f, renderer.CoveredSkyLight, 3);

        renderer.SetRainOcclusion(new float[128 * 128], Vector3.Zero);
        Assert.True(renderer.HasRainOcclusionAllocation);

        renderer.SetRainOcclusion(new float[256 * 256], new Vector3(10f, 0f, -10f));
        Assert.True(renderer.HasRainOcclusionAllocation);

        Assert.Throws<ArgumentOutOfRangeException>(() => renderer.SetRainOcclusion(new float[128 * 256], Vector3.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => renderer.SetRainOcclusion(new float[100 * 100], Vector3.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RainOcclusionGrid(192));
    }

    private static float Height(RainOcclusionGrid grid, float x, float z)
    {
        var (cellX, cellZ) = RainOcclusionLayout.CellOf(x, z);
        return grid.Heights[RainOcclusionLayout.IndexOf(cellX, cellZ, grid.Resolution)];
    }
}
