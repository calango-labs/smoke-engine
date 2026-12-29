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

    [Theory]
    [InlineData(1f)]
    [InlineData(16f)]
    public void ElongatedBoundsDoesNotMatchDisjointQueriesAcrossCellSizes(float cellSize)
    {
        var grid = new SpatialHashGrid(cellSize: cellSize, bucketCount: 64, maxEntries: 128);
        var wall = new BoundingBox3(new Vector3(1f, 1f, 1f), new Vector3(9f, 1.2f, 1.2f));
        Assert.True(grid.TryInsertBounds(7, wall));

        Span<int> hits = stackalloc int[8];

        var sphereCount = grid.QuerySphere(new Vector3(5f, 3f, 1.1f), radius: 0.1f, hits);
        Assert.Equal(0, sphereCount);

        var queryBox = new BoundingBox3(new Vector3(4.9f, 2.9f, 1f), new Vector3(5.1f, 3.1f, 1.2f));
        var boxCount = grid.QueryBox(queryBox, hits);
        Assert.Equal(0, boxCount);

        var controlSphereCount = grid.QuerySphere(new Vector3(5f, 1.1f, 1.1f), radius: 0.1f, hits);
        Assert.Equal(1, controlSphereCount);
        Assert.Equal(7, hits[0]);

        var controlBox = new BoundingBox3(new Vector3(4.9f, 1.0f, 1.0f), new Vector3(5.1f, 1.2f, 1.2f));
        var controlBoxCount = grid.QueryBox(controlBox, hits);
        Assert.Equal(1, controlBoxCount);
        Assert.Equal(7, hits[0]);
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(4f)]
    [InlineData(16f)]
    public void ShapePairGeometryHandlesContainmentSeparationTangencyAndDegenerates(float cellSize)
    {
        var grid = new SpatialHashGrid(cellSize: cellSize, bucketCount: 32, maxEntries: 512);

        // Inserted spheres: normal, zero-radius point
        Assert.True(grid.TryInsert(1, new Vector3(0f, 0f, 0f), radius: 2f));
        Assert.True(grid.TryInsert(2, new Vector3(10f, 0f, 0f), radius: 0f));

        // Inserted boxes: normal, degenerate point, degenerate plane
        Assert.True(grid.TryInsertBounds(3, new BoundingBox3(new Vector3(20f, 0f, 0f), new Vector3(24f, 4f, 4f))));
        Assert.True(grid.TryInsertBounds(4, new BoundingBox3(new Vector3(30f, 2f, 2f), new Vector3(30f, 2f, 2f))));
        Assert.True(grid.TryInsertBounds(5, new BoundingBox3(new Vector3(40f, 0f, 0f), new Vector3(40f, 4f, 4f))));

        Span<int> hits = stackalloc int[16];

        // 1. Sphere vs Sphere: containment, tangency (exact 3-4-5), separation
        AssertHits(new[] { 1 }, grid.QuerySphere(new Vector3(0.5f, 0f, 0f), radius: 0.5f, hits), hits);
        AssertHits(new[] { 1 }, grid.QuerySphere(new Vector3(3f, 4f, 0f), radius: 3f, hits), hits); // distance 5 == 2 + 3
        AssertHits(Array.Empty<int>(), grid.QuerySphere(new Vector3(3f, 4f, 0f), radius: 2.75f, hits), hits);
        AssertHits(new[] { 2 }, grid.QuerySphere(new Vector3(10f, 0f, 0f), radius: 0f, hits), hits);
        AssertHits(new[] { 2 }, grid.QuerySphere(new Vector3(11.5f, 0f, 0f), radius: 1.5f, hits), hits);
        AssertHits(Array.Empty<int>(), grid.QuerySphere(new Vector3(11.5f, 0f, 0f), radius: 1.25f, hits), hits);

        // 2. Sphere vs Box (inserted sphere, query box): containment, face tangency, corner tangency, separation
        AssertHits(new[] { 1 }, grid.QueryBox(new BoundingBox3(new Vector3(-1f, -1f, -1f), new Vector3(1f, 1f, 1f)), hits), hits);
        AssertHits(new[] { 1 }, grid.QueryBox(new BoundingBox3(new Vector3(2f, -1f, -1f), new Vector3(4f, 1f, 1f)), hits), hits);
        AssertHits(Array.Empty<int>(), grid.QueryBox(new BoundingBox3(new Vector3(2.25f, -1f, -1f), new Vector3(4f, 1f, 1f)), hits), hits);
        AssertHits(new[] { 2 }, grid.QueryBox(new BoundingBox3(new Vector3(10f, 0f, 0f), new Vector3(10f, 0f, 0f)), hits), hits);

        // 3. Box vs Sphere (inserted box, query sphere): containment, face tangency, corner tangency (3-4-5), separation, degenerate box
        AssertHits(new[] { 3 }, grid.QuerySphere(new Vector3(22f, 2f, 2f), radius: 0.5f, hits), hits);
        AssertHits(new[] { 3 }, grid.QuerySphere(new Vector3(26f, 2f, 2f), radius: 2f, hits), hits);
        AssertHits(new[] { 3 }, grid.QuerySphere(new Vector3(27f, 8f, 4f), radius: 5f, hits), hits); // corner (24,4,4) dist sqrt(3^2+4^2)=5
        AssertHits(Array.Empty<int>(), grid.QuerySphere(new Vector3(27f, 8f, 4f), radius: 4.75f, hits), hits);
        AssertHits(new[] { 4 }, grid.QuerySphere(new Vector3(30f, 2f, 2f), radius: 0f, hits), hits);
        AssertHits(new[] { 5 }, grid.QuerySphere(new Vector3(41f, 2f, 2f), radius: 1f, hits), hits);
        AssertHits(Array.Empty<int>(), grid.QuerySphere(new Vector3(41f, 2f, 2f), radius: 0.75f, hits), hits);

        // 4. Box vs Box: containment, face tangency, edge tangency, separation, degenerate boxes
        AssertHits(new[] { 3 }, grid.QueryBox(new BoundingBox3(new Vector3(21f, 1f, 1f), new Vector3(23f, 3f, 3f)), hits), hits);
        AssertHits(new[] { 3 }, grid.QueryBox(new BoundingBox3(new Vector3(24f, 0f, 0f), new Vector3(26f, 4f, 4f)), hits), hits);
        AssertHits(new[] { 3 }, grid.QueryBox(new BoundingBox3(new Vector3(24f, 4f, 4f), new Vector3(25f, 5f, 5f)), hits), hits);
        AssertHits(Array.Empty<int>(), grid.QueryBox(new BoundingBox3(new Vector3(24.25f, 0f, 0f), new Vector3(26f, 4f, 4f)), hits), hits);
        AssertHits(new[] { 4 }, grid.QueryBox(new BoundingBox3(new Vector3(30f, 2f, 2f), new Vector3(30f, 2f, 2f)), hits), hits);
        AssertHits(new[] { 5 }, grid.QueryBox(new BoundingBox3(new Vector3(39f, 1f, 1f), new Vector3(40f, 3f, 3f)), hits), hits);
    }

    [Fact]
    public void HashCollisionsNegativeCellsCellBoundariesAndDuplicateIdsReturnUniqueMatches()
    {
        // bucketCount = 1 forces all cells into bucket 0.
        var grid = new SpatialHashGrid(cellSize: 2f, bucketCount: 1, maxEntries: 512);

        // Negative cells, origin crossing, faces directly on cell boundaries (-4, -2, 0, 2, 4).
        Assert.True(grid.TryInsertBounds(100, new BoundingBox3(new Vector3(-4f, -4f, -4f), new Vector3(0f, 0f, 0f))));
        Assert.True(grid.TryInsertBounds(101, new BoundingBox3(new Vector3(0f, 0f, 0f), new Vector3(4f, 4f, 4f))));
        Assert.True(grid.TryInsert(102, new Vector3(-2f, -2f, -2f), radius: 2f));

        // Repeated ID: one disjoint, one overlapping, plus multi-cell span.
        Assert.True(grid.TryInsert(200, new Vector3(50f, 50f, 50f), radius: 1f));
        Assert.True(grid.TryInsertBounds(200, new BoundingBox3(new Vector3(-3f, -1f, -1f), new Vector3(3f, 1f, 1f))));
        Assert.True(grid.TryInsert(200, new Vector3(0f, 0f, 0f), radius: 0.5f));

        Span<int> hits = stackalloc int[16];

        // Query at the origin touches all four IDs (100, 101, 102 via tangency at 0? Wait: dist((-2,-2,-2),(0,0,0)) = sqrt(12) > 2).
        var originSphereCount = grid.QuerySphere(new Vector3(-0f, 0f, 0f), radius: 0f, hits);
        AssertHits(new[] { 100, 101, 200 }, originSphereCount, hits);

        var originBoxCount = grid.QueryBox(new BoundingBox3(new Vector3(-0.5f, -0.5f, -0.5f), new Vector3(0.5f, 0.5f, 0.5f)), hits);
        AssertHits(new[] { 100, 101, 200 }, originBoxCount, hits);

        // Query touching sphere 102 on cell boundary (-2, -2, 0)
        var boundaryBoxCount = grid.QueryBox(new BoundingBox3(new Vector3(-2f, -2f, 0f), new Vector3(-2f, -2f, 0f)), hits);
        AssertHits(new[] { 100, 102 }, boundaryBoxCount, hits);
    }

    [Fact]
    public void ResultBufferHandlesEmptyShortExactAndOversizedSpansWithoutOverwritingGuards()
    {
        var grid = new SpatialHashGrid(cellSize: 4f, bucketCount: 16, maxEntries: 64);
        Assert.True(grid.TryInsert(11, new Vector3(0f, 0f, 0f), radius: 2f));
        Assert.True(grid.TryInsertBounds(22, new BoundingBox3(new Vector3(-1f, -1f, -1f), new Vector3(1f, 1f, 1f))));
        Assert.True(grid.TryInsert(33, new Vector3(1f, 0f, 0f), radius: 2f));
        Assert.True(grid.TryInsertBounds(44, new BoundingBox3(new Vector3(-2f, -2f, -2f), new Vector3(2f, 2f, 2f))));
        var expected = new HashSet<int> { 11, 22, 33, 44 };
        var queryBox = new BoundingBox3(new Vector3(-1f, -1f, -1f), new Vector3(1f, 1f, 1f));

        // Empty span
        Assert.Equal(0, grid.QuerySphere(Vector3.Zero, 3f, Span<int>.Empty));
        Assert.Equal(0, grid.QueryBox(queryBox, Span<int>.Empty));

        // Short span with sentinel guards before and after the slice
        const int Sentinel = -999999;
        var backing = new int[8];
        Array.Fill(backing, Sentinel);
        var shortSlice = backing.AsSpan(2, 2);

        var shortSphereCount = grid.QuerySphere(Vector3.Zero, 3f, shortSlice);
        Assert.Equal(2, shortSphereCount);
        Assert.Equal(Sentinel, backing[0]);
        Assert.Equal(Sentinel, backing[1]);
        Assert.Equal(Sentinel, backing[4]);
        Assert.Equal(Sentinel, backing[5]);
        Assert.Equal(2, shortSlice.ToArray().Distinct().Count());
        Assert.All(shortSlice.ToArray(), id => Assert.Contains(id, expected));

        Array.Fill(backing, Sentinel);
        var shortBoxCount = grid.QueryBox(queryBox, shortSlice);
        Assert.Equal(2, shortBoxCount);
        Assert.Equal(Sentinel, backing[1]);
        Assert.Equal(Sentinel, backing[4]);
        Assert.Equal(2, shortSlice.ToArray().Distinct().Count());
        Assert.All(shortSlice.ToArray(), id => Assert.Contains(id, expected));

        // Exact span
        Span<int> exact = stackalloc int[4];
        AssertHits(expected, grid.QuerySphere(Vector3.Zero, 3f, exact), exact);
        AssertHits(expected, grid.QueryBox(queryBox, exact), exact);

        // Oversized span preserves untouched tail
        var oversized = new int[8];
        Array.Fill(oversized, Sentinel);
        var oversizedCount = grid.QuerySphere(Vector3.Zero, 3f, oversized);
        AssertHits(expected, oversizedCount, oversized);
        for (var i = oversizedCount; i < oversized.Length; i++)
            Assert.Equal(Sentinel, oversized[i]);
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
    public void CapacityExactOneOverExtremeFailureRecoveryAndClearReusePreserveGridIntegrity()
    {
        var grid = new SpatialHashGrid(cellSize: 2f, bucketCount: 8, maxEntries: 4);

        // Insert 1 sphere (1 cell) and 1 box (2 cells: x in [0..2.5] -> cells 0, 1) => 3 entries
        Assert.True(grid.TryInsert(10, new Vector3(0.5f, 0.5f, 0.5f), radius: 0.25f));
        Assert.True(grid.TryInsertBounds(20, new BoundingBox3(new Vector3(0.5f, 0.5f, 0.5f), new Vector3(2.5f, 0.5f, 0.5f))));
        Assert.Equal(3, grid.EntryCount);

        // Failing by 1 extra slot (needs 2 cells, only 1 remains)
        Assert.False(grid.TryInsertBounds(30, new BoundingBox3(new Vector3(0.5f, 0.5f, 0.5f), new Vector3(2.5f, 0.5f, 0.5f))));
        Assert.Equal(3, grid.EntryCount);

        // Failing with an extreme volume whose cell span would overflow long multiplication if unchecked
        Assert.False(grid.TryInsertBounds(31, new BoundingBox3(new Vector3(-2e38f, -2e38f, -2e38f), new Vector3(2e38f, 2e38f, 2e38f))));
        Assert.False(grid.TryInsert(32, new Vector3(float.MaxValue, 0f, 0f), radius: float.MaxValue));
        Assert.False(grid.TryInsert(33, new Vector3(1e20f, 0f, 0f), radius: 0f));
        Assert.Equal(3, grid.EntryCount);

        // Previous content remains intact
        Span<int> hits = stackalloc int[8];
        AssertHits(new[] { 10, 20 }, grid.QuerySphere(new Vector3(1f, 0.5f, 0.5f), radius: 2f, hits), hits);
        AssertHits(new[] { 10, 20 }, grid.QueryBox(new BoundingBox3(Vector3.Zero, new Vector3(3f, 1f, 1f)), hits), hits);

        // Fill exact remaining 1 slot
        Assert.True(grid.TryInsertBounds(40, new BoundingBox3(new Vector3(4.5f, 0.5f, 0.5f), new Vector3(5.5f, 0.5f, 0.5f))));
        Assert.Equal(4, grid.EntryCount);
        Assert.Equal(grid.MaxEntries, grid.EntryCount);

        // Any further insertion fails without changing contents
        Assert.False(grid.TryInsert(50, new Vector3(0.5f, 0.5f, 0.5f), radius: 0f));
        Assert.False(grid.TryInsertBounds(51, new BoundingBox3(Vector3.Zero, Vector3.Zero)));
        Assert.Equal(4, grid.EntryCount);
        AssertHits(new[] { 10, 20, 40 }, grid.QueryBox(new BoundingBox3(Vector3.Zero, new Vector3(6f, 1f, 1f)), hits), hits);

        // Clear and reuse
        grid.Clear();
        Assert.Equal(0, grid.EntryCount);
        Assert.Equal(0, grid.QuerySphere(Vector3.Zero, radius: 100f, hits));
        Assert.Equal(0, grid.QueryBox(new BoundingBox3(new Vector3(-100f), new Vector3(100f)), hits));

        Assert.True(grid.TryInsertBounds(99, new BoundingBox3(new Vector3(-1f, -1f, -1f), new Vector3(-0.5f, -0.5f, -0.5f))));
        Assert.Equal(1, grid.EntryCount);
        AssertHits(new[] { 99 }, grid.QuerySphere(new Vector3(-0.75f, -0.75f, -0.75f), radius: 0.1f, hits), hits);
    }

    [Fact]
    public void LargeQueriesOnSparseGridAndExtremeRepresentableCoordinatesCompleteAccurately()
    {
        var grid = new SpatialHashGrid(cellSize: 1f, bucketCount: 64, maxEntries: 1024);
        Assert.True(grid.TryInsert(1, new Vector3(-50f, 10f, 20f), radius: 2f));
        Assert.True(grid.TryInsertBounds(2, new BoundingBox3(new Vector3(100f, -5f, -5f), new Vector3(104f, 5f, 5f))));
        Assert.True(grid.TryInsert(3, new Vector3(1000f, 0f, 0f), radius: 1f));

        Span<int> hits = stackalloc int[16];

        // Huge sphere and huge box queries spanning billions of cells must take the linear path and finish immediately.
        AssertHits(new[] { 1, 2, 3 }, grid.QuerySphere(Vector3.Zero, radius: 1_000_000f, hits), hits);
        AssertHits(new[] { 1, 2, 3 }, grid.QueryBox(new BoundingBox3(new Vector3(-1_000_000f), new Vector3(1_000_000f)), hits), hits);

        // Query exceeding int cell range completely still matches inserted items accurately.
        AssertHits(new[] { 1, 2, 3 }, grid.QuerySphere(Vector3.Zero, radius: 1e30f, hits), hits);
        AssertHits(new[] { 1, 2, 3 }, grid.QueryBox(new BoundingBox3(new Vector3(-1e30f), new Vector3(1e30f)), hits), hits);

        // Query at float.MaxValue distance from origin does not overflow squared distance to Infinity.
        AssertHits(Array.Empty<int>(), grid.QuerySphere(new Vector3(1e25f, 0f, 0f), radius: 1e20f, hits), hits);
    }

    [Fact]
    public void LargeDistancePrecisionAvoidsFloatSquaredOverflow()
    {
        // Cell size 1e19 keeps cell indices small while world-space squared distances exceed float.MaxValue (~3.4e38).
        var grid = new SpatialHashGrid(cellSize: 1e19f, bucketCount: 16, maxEntries: 128);
        Assert.True(grid.TryInsert(1, new Vector3(0f, 0f, 0f), radius: 1e19f));
        Assert.True(grid.TryInsertBounds(2, new BoundingBox3(new Vector3(0f, 0f, 0f), new Vector3(1e19f, 1e19f, 1e19f))));

        Span<int> hits = stackalloc int[8];

        // Distance 3e19 > sum of radii 2e19. In float, (3e19)^2 and (2e19)^2 both overflow to +Infinity (Inf <= Inf would be true!).
        AssertHits(Array.Empty<int>(), grid.QuerySphere(new Vector3(3e19f, 0f, 0f), radius: 1e19f, hits), hits);
        // Distance 1.5e19 <= sum of radii 2e19.
        AssertHits(new[] { 1, 2 }, grid.QuerySphere(new Vector3(1.5e19f, 0f, 0f), radius: 1e19f, hits), hits);
        // Box query separated by 2e19 from sphere 1 (radius 1e19).
        AssertHits(Array.Empty<int>(), grid.QueryBox(new BoundingBox3(new Vector3(2e19f, 0f, 0f), new Vector3(3e19f, 1e19f, 1e19f)), hits), hits);
    }

    [Fact]
    public void ExtremeIntCellIndexBoundariesDoNotWrapAroundOrClamp()
    {
        var grid = new SpatialHashGrid(cellSize: 1f, bucketCount: 16, maxEntries: 16);

        // int.MinValue (-2^31) is exactly representable in float.
        Assert.True(grid.TryInsert(71, new Vector3(int.MinValue, 0f, 0f), radius: 0f));
        // Largest float <= int.MaxValue is 2^31 - 128 = 2147483520f.
        const float MaxFloatCell = 2147483520f;
        Assert.True(grid.TryInsert(72, new Vector3(MaxFloatCell, 0f, 0f), radius: 0f));

        // Coordinates outside [int.MinValue, int.MaxValue] cells must fail insertion without clamping.
        Assert.False(grid.TryInsert(73, new Vector3(2147483648f, 0f, 0f), radius: 0f));
        Assert.False(grid.TryInsert(74, new Vector3(-2147483904f, 0f, 0f), radius: 0f));
        Assert.Equal(2, grid.EntryCount);

        Span<int> hits = stackalloc int[4];
        AssertHits(new[] { 71 }, grid.QuerySphere(new Vector3(int.MinValue, 0f, 0f), radius: 0f, hits), hits);
        AssertHits(new[] { 72 }, grid.QuerySphere(new Vector3(MaxFloatCell, 0f, 0f), radius: 0f, hits), hits);
        // Query sphere whose maxX reaches exact int.MaxValue (2147483520 + 127 == int.MaxValue).
        AssertHits(new[] { 72 }, grid.QuerySphere(new Vector3(MaxFloatCell, 0f, 0f), radius: 127f, hits), hits);
    }

    [Fact]
    public void InvalidArgumentsThrowArgumentOutOfRange()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialHashGrid(0f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialHashGrid(-2f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialHashGrid(float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialHashGrid(float.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialHashGrid(float.Epsilon));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialHashGrid(1e-40f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialHashGrid(2f, bucketCount: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialHashGrid(2f, bucketCount: -4));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialHashGrid(2f, bucketCount: (1 << 30) + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialHashGrid(2f, bucketCount: int.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialHashGrid(2f, bucketCount: 8, maxEntries: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialHashGrid(2f, bucketCount: 8, maxEntries: -1));

        var grid = new SpatialHashGrid(2f);
        Assert.Throws<ArgumentOutOfRangeException>(() => grid.TryInsert(1, new Vector3(float.NaN, 0f, 0f)));
        Assert.Throws<ArgumentOutOfRangeException>(() => grid.TryInsert(1, new Vector3(0f, float.PositiveInfinity, 0f)));
        Assert.Throws<ArgumentOutOfRangeException>(() => grid.TryInsert(1, new Vector3(0f, 0f, float.NegativeInfinity)));
        Assert.Throws<ArgumentOutOfRangeException>(() => grid.TryInsert(1, Vector3.Zero, -0.1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => grid.TryInsert(1, Vector3.Zero, float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => grid.TryInsert(1, Vector3.Zero, float.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => grid.QuerySphere(new Vector3(float.NaN, 0f, 0f), 1f, Span<int>.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => grid.QuerySphere(Vector3.Zero, -1f, Span<int>.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => grid.QuerySphere(Vector3.Zero, float.PositiveInfinity, Span<int>.Empty));
    }

    [Theory]
    [InlineData(1337)]
    [InlineData(424242)]
    [InlineData(9876543)]
    public void DifferentialComparisonAgainstDoublePrecisionOracleMatchesAcrossCellSizesAndBucketCounts(int seed)
    {
        var rng = new Random(seed);
        var items = new List<OracleItem>(80);

        static float NextQuarter(Random r, int minQuarter, int maxQuarter) =>
            r.Next(minQuarter, maxQuarter + 1) * 0.25f;

        for (var i = 0; i < 80; i++)
        {
            // Intentionally reuse some IDs to verify deduplication across multiple insertions.
            var id = i % 10 == 0 ? i / 10 : i + 100;
            if (i % 2 == 0)
            {
                var pos = new Vector3(NextQuarter(rng, -120, 120), NextQuarter(rng, -80, 80), NextQuarter(rng, -120, 120));
                var radius = NextQuarter(rng, 0, 24);
                items.Add(OracleItem.FromSphere(id, pos, radius));
            }
            else
            {
                var min = new Vector3(NextQuarter(rng, -120, 100), NextQuarter(rng, -80, 60), NextQuarter(rng, -120, 100));
                var size = new Vector3(NextQuarter(rng, 0, 40), NextQuarter(rng, 0, 24), NextQuarter(rng, 0, 40));
                items.Add(OracleItem.FromBox(id, new BoundingBox3(min, min + size)));
            }
        }

        // Build grids with varying cell sizes and bucket counts (including bucketCount = 1).
        (float CellSize, int BucketCount)[] configs =
        [
            (2f, 64),
            (7f, 16),
            (32f, 1),
        ];

        var grids = new SpatialHashGrid[configs.Length];
        var acceptedPerGrid = new List<OracleItem>[configs.Length];
        for (var c = 0; c < configs.Length; c++)
        {
            grids[c] = new SpatialHashGrid(configs[c].CellSize, configs[c].BucketCount, maxEntries: 16384);
            acceptedPerGrid[c] = new List<OracleItem>(items.Count);
            foreach (var item in items)
            {
                var inserted = item.IsBox
                    ? grids[c].TryInsertBounds(item.Id, item.Box)
                    : grids[c].TryInsert(item.Id, item.Center, item.Radius);
                Assert.True(inserted, $"Seed={seed} Config=({configs[c].CellSize},{configs[c].BucketCount}) failed to insert item {item.Id}.");
                acceptedPerGrid[c].Add(item);
            }
        }

        var buffer = new int[items.Count + 16];
        var expectedSet = new HashSet<int>();
        var actualSet = new HashSet<int>();

        for (var q = 0; q < 200; q++)
        {
            if (q % 2 == 0)
            {
                var center = new Vector3(NextQuarter(rng, -140, 140), NextQuarter(rng, -100, 100), NextQuarter(rng, -140, 140));
                var radius = NextQuarter(rng, 0, 36);

                expectedSet.Clear();
                foreach (var item in items)
                {
                    if (OracleIntersectsSphere(item, center, radius))
                        expectedSet.Add(item.Id);
                }

                for (var c = 0; c < grids.Length; c++)
                {
                    var count = grids[c].QuerySphere(center, radius, buffer);
                    actualSet.Clear();
                    for (var i = 0; i < count; i++)
                    {
                        Assert.True(
                            actualSet.Add(buffer[i]),
                            $"Duplicate ID {buffer[i]} for Seed={seed}, Query={q} (Sphere center={center}, r={radius}), CellSize={configs[c].CellSize}, BucketCount={configs[c].BucketCount}");
                    }

                    Assert.True(
                        expectedSet.SetEquals(actualSet),
                        $"Mismatch for Seed={seed}, Query={q} (Sphere center={center}, r={radius}), CellSize={configs[c].CellSize}, BucketCount={configs[c].BucketCount}. " +
                        $"Expected=[{string.Join(',', expectedSet.OrderBy(x => x))}], Actual=[{string.Join(',', actualSet.OrderBy(x => x))}]");
                }
            }
            else
            {
                var min = new Vector3(NextQuarter(rng, -140, 100), NextQuarter(rng, -100, 60), NextQuarter(rng, -140, 100));
                var size = new Vector3(NextQuarter(rng, 0, 48), NextQuarter(rng, 0, 32), NextQuarter(rng, 0, 48));
                var box = new BoundingBox3(min, min + size);

                expectedSet.Clear();
                foreach (var item in items)
                {
                    if (OracleIntersectsBox(item, box))
                        expectedSet.Add(item.Id);
                }

                for (var c = 0; c < grids.Length; c++)
                {
                    var count = grids[c].QueryBox(box, buffer);
                    actualSet.Clear();
                    for (var i = 0; i < count; i++)
                    {
                        Assert.True(
                            actualSet.Add(buffer[i]),
                            $"Duplicate ID {buffer[i]} for Seed={seed}, Query={q} (Box min={box.Min}, max={box.Max}), CellSize={configs[c].CellSize}, BucketCount={configs[c].BucketCount}");
                    }

                    Assert.True(
                        expectedSet.SetEquals(actualSet),
                        $"Mismatch for Seed={seed}, Query={q} (Box min={box.Min}, max={box.Max}), CellSize={configs[c].CellSize}, BucketCount={configs[c].BucketCount}. " +
                        $"Expected=[{string.Join(',', expectedSet.OrderBy(x => x))}], Actual=[{string.Join(',', actualSet.OrderBy(x => x))}]");
                }
            }
        }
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

    [Fact]
    public void SteadyStateMixedSphereAndBoundsInsertClearAndQueryAllocatesZeroBytes()
    {
        var grid = new SpatialHashGrid(cellSize: 4f, bucketCount: 512, maxEntries: 2048);
        var spheres = new (int Id, Vector3 Pos, float Radius)[32];
        var boxes = new (int Id, BoundingBox3 Box)[32];
        for (var i = 0; i < 32; i++)
        {
            spheres[i] = (i, new Vector3((i * 1.7f) % 40f - 20f, 0f, (i * 2.3f) % 40f - 20f), 1.25f);
            var min = new Vector3((i * 2.1f) % 40f - 20f, -1f, (i * 1.9f) % 40f - 20f);
            boxes[i] = (100 + i, new BoundingBox3(min, min + new Vector3(3f, 2f, 1.5f)));
        }

        var queryBox = new BoundingBox3(new Vector3(-5f, -2f, -5f), new Vector3(5f, 2f, 5f));
        var results = new int[64];

        static int RunMixed(
            SpatialHashGrid grid,
            (int Id, Vector3 Pos, float Radius)[] spheres,
            (int Id, BoundingBox3 Box)[] boxes,
            BoundingBox3 queryBox,
            Span<int> results)
        {
            grid.Clear();
            for (var i = 0; i < spheres.Length; i++)
                grid.TryInsert(spheres[i].Id, spheres[i].Pos, spheres[i].Radius);
            for (var i = 0; i < boxes.Length; i++)
                grid.TryInsertBounds(boxes[i].Id, boxes[i].Box);

            var total = grid.QuerySphere(Vector3.Zero, 8f, results);
            total += grid.QueryBox(queryBox, results);
            return total;
        }

        // Minimal warmup (allocates fixed _boxes storage on first TryInsertBounds and JITs hot path)
        var warmupHits = 0;
        for (var i = 0; i < 2; i++)
            warmupHits += RunMixed(grid, spheres, boxes, queryBox, results);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var measuredHits = 0;
        for (var i = 0; i < 500; i++)
            measuredHits += RunMixed(grid, spheres, boxes, queryBox, results);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(warmupHits > 0);
        Assert.True(measuredHits > 0);
        Assert.Equal(0L, allocated);
    }

    private static void AssertHits(IEnumerable<int> expected, int count, ReadOnlySpan<int> buffer)
    {
        var expectedSet = new HashSet<int>(expected);
        var actual = buffer[..count].ToArray();
        Assert.Equal(actual.Distinct().Count(), actual.Length);
        Assert.Equal(expectedSet, new HashSet<int>(actual));
    }

    private readonly record struct OracleItem(int Id, bool IsBox, Vector3 Center, float Radius, BoundingBox3 Box)
    {
        public static OracleItem FromSphere(int id, Vector3 center, float radius) =>
            new(id, false, center, radius, default);

        public static OracleItem FromBox(int id, BoundingBox3 box) =>
            new(id, true, default, 0f, box);
    }

    private static bool OracleIntersectsSphere(OracleItem item, Vector3 center, float radius)
    {
        if (!item.IsBox)
        {
            var dx = (double)item.Center.X - center.X;
            var dy = (double)item.Center.Y - center.Y;
            var dz = (double)item.Center.Z - center.Z;
            var sum = (double)item.Radius + radius;
            return dx * dx + dy * dy + dz * dz <= sum * sum;
        }

        return OracleSphereIntersectsBox(center, radius, item.Box);
    }

    private static bool OracleIntersectsBox(OracleItem item, BoundingBox3 queryBox)
    {
        if (!item.IsBox)
            return OracleSphereIntersectsBox(item.Center, item.Radius, queryBox);

        return (double)item.Box.Min.X <= queryBox.Max.X && (double)queryBox.Min.X <= item.Box.Max.X &&
               (double)item.Box.Min.Y <= queryBox.Max.Y && (double)queryBox.Min.Y <= item.Box.Max.Y &&
               (double)item.Box.Min.Z <= queryBox.Max.Z && (double)queryBox.Min.Z <= item.Box.Max.Z;
    }

    private static bool OracleSphereIntersectsBox(Vector3 center, float radius, BoundingBox3 box)
    {
        var cx = (double)center.X;
        var cy = (double)center.Y;
        var cz = (double)center.Z;

        var closestX = Math.Clamp(cx, (double)box.Min.X, (double)box.Max.X);
        var closestY = Math.Clamp(cy, (double)box.Min.Y, (double)box.Max.Y);
        var closestZ = Math.Clamp(cz, (double)box.Min.Z, (double)box.Max.Z);

        var dx = cx - closestX;
        var dy = cy - closestY;
        var dz = cz - closestZ;
        var r = (double)radius;
        return dx * dx + dy * dy + dz * dz <= r * r;
    }
}
