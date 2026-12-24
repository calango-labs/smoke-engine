using System.Numerics;
using Xunit;

namespace Smoke.Mathematics.Tests;

public sealed class SpatialHashGridTests
{
    [Fact]
    public void InsertAndQuerySphereReturnsExpectedUniqueIdsAcrossNegativeAndMultiCellBounds()
    {
        var grid = new SpatialHashGrid(cellSize: 4f, bucketCount: 256, maxEntries: 512);
        Assert.True(grid.TryInsert(10, new Vector3(-3.5f, 1.0f, -2.5f)));
        Assert.True(grid.TryInsert(20, new Vector3(0.5f, 0.5f, 0.5f), radius: 5f));
        Assert.True(grid.TryInsertBounds(30, new BoundingBox3(new Vector3(10f, 0f, 10f), new Vector3(18f, 3f, 18f))));
        Assert.True(grid.TryInsert(40, new Vector3(100f, 0f, 100f), radius: 1f));

        Span<int> hits = stackalloc int[16];
        var count = grid.QuerySphere(new Vector3(-1f, 0.5f, -1f), radius: 4f, hits);
        var found = hits[..count].ToArray();

        Assert.Contains(10, found);
        Assert.Contains(20, found);
        Assert.DoesNotContain(30, found);
        Assert.DoesNotContain(40, found);
        Assert.Equal(found.Distinct().Count(), found.Length);

        var boxCount = grid.QueryBox(new BoundingBox3(new Vector3(9f, -1f, 9f), new Vector3(12f, 4f, 12f)), hits);
        Assert.Equal(1, boxCount);
        Assert.Equal(30, hits[0]);
    }

    [Fact]
    public void CapacityLimitReturnsFalseWithoutCorruptingExistingEntries()
    {
        var grid = new SpatialHashGrid(cellSize: 2f, bucketCount: 16, maxEntries: 4);
        Assert.True(grid.TryInsert(1, Vector3.Zero));
        Assert.True(grid.TryInsert(2, new Vector3(3f, 0f, 0f)));
        // Spans 2x2x2 = 8 cells, exceeds remaining 2 slots.
        Assert.False(grid.TryInsert(3, new Vector3(1f, 1f, 1f), radius: 1.5f));
        Assert.Equal(2, grid.EntryCount);

        Span<int> hits = stackalloc int[4];
        var count = grid.QuerySphere(Vector3.Zero, radius: 5f, hits);
        Assert.Equal(2, count);
    }

    [Fact]
    public void InvalidArgumentsThrowArgumentOutOfRange()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialHashGrid(0f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialHashGrid(-2f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialHashGrid(2f, bucketCount: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialHashGrid(2f, bucketCount: 8, maxEntries: 0));

        var grid = new SpatialHashGrid(2f);
        Assert.Throws<ArgumentOutOfRangeException>(() => grid.TryInsert(1, new Vector3(float.NaN, 0f, 0f)));
        Assert.Throws<ArgumentOutOfRangeException>(() => grid.TryInsert(1, Vector3.Zero, -0.1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => grid.QuerySphere(Vector3.Zero, float.PositiveInfinity, Span<int>.Empty));
    }

    [Fact]
    public void SteadyStateInsertClearAndQueryAllocatesZeroBytes()
    {
        var grid = new SpatialHashGrid(cellSize: 4f, bucketCount: 512, maxEntries: 1024);
        Span<int> results = stackalloc int[32];

        static void RunIteration(SpatialHashGrid grid, Span<int> results, int seed)
        {
            grid.Clear();
            for (var i = 0; i < 64; i++)
            {
                var p = new Vector3((i * 1.7f + seed) % 40f - 20f, 0f, (i * 2.3f) % 40f - 20f);
                grid.TryInsert(i, p, radius: 1.25f);
            }
            _ = grid.QuerySphere(new Vector3(0f, 0f, 0f), 8f, results);
            _ = grid.QueryBox(new BoundingBox3(new Vector3(-5f, -2f, -5f), new Vector3(5f, 2f, 5f)), results);
        }

        // Warmup
        for (var i = 0; i < 10; i++)
            RunIteration(grid, results, i);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 500; i++)
            RunIteration(grid, results, i);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0L, allocated);
    }
}
