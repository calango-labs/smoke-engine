using Smoke.Extensions;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Mathematics;

/// <summary>
/// Fixed-capacity, zero-allocation 3D spatial hash grid for fast sphere and AABB proximity queries.
/// </summary>
public sealed class SpatialHashGrid
{
    private struct Entry
    {
        public int Id;
        public int CellX;
        public int CellY;
        public int CellZ;
        public int Next;
        public Vector3 Position;
        public float Radius;
    }

    private readonly int[] _bucketHeads;
    private readonly Entry[] _entries;
    private readonly int _bucketMask;
    private readonly float _invCellSize;
    private int _entryCount;

    /// <summary>Creates a spatial hash grid with pre-allocated bucket and entry storage.</summary>
    public SpatialHashGrid(float cellSize, int bucketCount = 4096, int maxEntries = 8192)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(cellSize);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(bucketCount, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxEntries, 0);

        var powerOfTwoBuckets = (int)BitOperations.RoundUpToPowerOf2((uint)bucketCount);
        CellSize = cellSize;
        _invCellSize = 1f / cellSize;
        _bucketMask = powerOfTwoBuckets - 1;
        _bucketHeads = new int[powerOfTwoBuckets];
        _entries = new Entry[maxEntries];
        Array.Fill(_bucketHeads, -1);
    }

    /// <summary>Edge length of a single cubic grid cell in world units.</summary>
    public float CellSize { get; }

    /// <summary>Number of cell-entry slots currently occupied (multi-cell items count once per overlapped cell).</summary>
    public int EntryCount => _entryCount;

    /// <summary>Maximum number of cell-entry slots available in the pre-allocated buffer.</summary>
    public int MaxEntries => _entries.Length;

    /// <summary>Clears all entries in O(bucketCount) without allocating.</summary>
    public void Clear()
    {
        Array.Fill(_bucketHeads, -1);
        _entryCount = 0;
    }

    /// <summary>Inserts an item represented by a center position and bounding radius into all overlapped cells.</summary>
    public bool TryInsert(int id, Vector3 position, float radius = 0f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(radius);

        var extent = new Vector3(radius);
        return TryInsertRange(id, position - extent, position + extent, position, radius);
    }

    /// <summary>Inserts an item represented by an axis-aligned bounding box into all overlapped cells.</summary>
    public bool TryInsertBounds(int id, BoundingBox3 bounds)
    {
        return TryInsertRange(id, bounds.Min, bounds.Max, bounds.Center, bounds.Extents.Length());
    }

    /// <summary>Finds unique item IDs whose stored sphere overlaps the query sphere, returning the count written.</summary>
    public int QuerySphere(Vector3 center, float radius, Span<int> results)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(center);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(radius);

        if (results.IsEmpty || _entryCount == 0)
            return 0;

        var extent = new Vector3(radius);
        var min = center - extent;
        var max = center + extent;
        GetCellRange(min, max, out var minX, out var minY, out var minZ, out var maxX, out var maxY, out var maxZ);

        var count = 0;
        for (var cz = minZ; cz <= maxZ; cz++)
        {
            for (var cy = minY; cy <= maxY; cy++)
            {
                for (var cx = minX; cx <= maxX; cx++)
                {
                    var bucket = HashCell(cx, cy, cz) & _bucketMask;
                    var index = _bucketHeads[bucket];
                    while (index >= 0)
                    {
                        ref readonly var entry = ref _entries[index];
                        if (entry.CellX == cx && entry.CellY == cy && entry.CellZ == cz)
                        {
                            var combinedRadius = radius + entry.Radius;
                            if (Vector3.DistanceSquared(entry.Position, center) <= combinedRadius * combinedRadius &&
                                !ContainsId(results[..count], entry.Id))
                            {
                                results[count++] = entry.Id;
                                if (count == results.Length)
                                    return count;
                            }
                        }

                        index = entry.Next;
                    }
                }
            }
        }

        return count;
    }

    /// <summary>Finds unique item IDs whose stored sphere overlaps <paramref name="bounds"/>, returning the count written.</summary>
    public int QueryBox(BoundingBox3 bounds, Span<int> results)
    {
        if (results.IsEmpty || _entryCount == 0)
            return 0;

        GetCellRange(bounds.Min, bounds.Max, out var minX, out var minY, out var minZ, out var maxX, out var maxY, out var maxZ);

        var count = 0;
        for (var cz = minZ; cz <= maxZ; cz++)
        {
            for (var cy = minY; cy <= maxY; cy++)
            {
                for (var cx = minX; cx <= maxX; cx++)
                {
                    var bucket = HashCell(cx, cy, cz) & _bucketMask;
                    var index = _bucketHeads[bucket];
                    while (index >= 0)
                    {
                        ref readonly var entry = ref _entries[index];
                        if (entry.CellX == cx && entry.CellY == cy && entry.CellZ == cz &&
                            bounds.DistanceSquared(entry.Position) <= entry.Radius * entry.Radius &&
                            !ContainsId(results[..count], entry.Id))
                        {
                            results[count++] = entry.Id;
                            if (count == results.Length)
                                return count;
                        }

                        index = entry.Next;
                    }
                }
            }
        }

        return count;
    }

    private bool TryInsertRange(int id, Vector3 min, Vector3 max, Vector3 position, float radius)
    {
        GetCellRange(min, max, out var minX, out var minY, out var minZ, out var maxX, out var maxY, out var maxZ);

        var spanX = (long)maxX - minX + 1;
        var spanY = (long)maxY - minY + 1;
        var spanZ = (long)maxZ - minZ + 1;
        var remaining = (long)(_entries.Length - _entryCount);
        if (spanX * spanY > remaining / Math.Max(1L, spanZ))
            return false;

        var needed = spanX * spanY * spanZ;
        if (needed > remaining)
            return false;

        for (var cz = minZ; cz <= maxZ; cz++)
        {
            for (var cy = minY; cy <= maxY; cy++)
            {
                for (var cx = minX; cx <= maxX; cx++)
                {
                    var bucket = HashCell(cx, cy, cz) & _bucketMask;
                    var entryIndex = _entryCount++;
                    _entries[entryIndex] = new Entry
                    {
                        Id = id,
                        CellX = cx,
                        CellY = cy,
                        CellZ = cz,
                        Next = _bucketHeads[bucket],
                        Position = position,
                        Radius = radius
                    };
                    _bucketHeads[bucket] = entryIndex;
                }
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void GetCellRange(
        Vector3 min,
        Vector3 max,
        out int minX,
        out int minY,
        out int minZ,
        out int maxX,
        out int maxY,
        out int maxZ)
    {
        minX = (int)MathF.Floor(min.X * _invCellSize);
        minY = (int)MathF.Floor(min.Y * _invCellSize);
        minZ = (int)MathF.Floor(min.Z * _invCellSize);
        maxX = (int)MathF.Floor(max.X * _invCellSize);
        maxY = (int)MathF.Floor(max.Y * _invCellSize);
        maxZ = (int)MathF.Floor(max.Z * _invCellSize);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HashCell(int x, int y, int z)
    {
        unchecked
        {
            var h = ((uint)x * 73856093u) ^ ((uint)y * 19349663u) ^ ((uint)z * 83492791u);
            h ^= h >> 16;
            return (int)h;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ContainsId(ReadOnlySpan<int> existing, int id)
    {
        for (var i = 0; i < existing.Length; i++)
        {
            if (existing[i] == id)
                return true;
        }
        return false;
    }
}
