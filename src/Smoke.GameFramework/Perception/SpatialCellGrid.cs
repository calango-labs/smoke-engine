using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Perception;

/// <summary>
/// Fixed-capacity, zero-allocation 2D XZ spatial hash grid for accelerating sensory radius queries.
/// </summary>
public sealed class SpatialCellGrid
{
    private readonly float _invCellSize;
    private readonly int _bucketMask;
    private readonly int[] _bucketHead;
    private readonly int[] _nextEntry;
    private readonly int[] _entryIds;
    private readonly Vector3[] _entryPositions;
    private int _count;

    public SpatialCellGrid(int maxEntries, float cellSizeMeters = 16f, int bucketCount = 256)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(cellSizeMeters);
        if (bucketCount <= 0 || (bucketCount & (bucketCount - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(bucketCount), "Bucket count must be a positive power of two.");

        _invCellSize = 1f / cellSizeMeters;
        _bucketMask = bucketCount - 1;
        _bucketHead = new int[bucketCount];
        _nextEntry = new int[maxEntries];
        _entryIds = new int[maxEntries];
        _entryPositions = new Vector3[maxEntries];
        Array.Fill(_bucketHead, -1);
    }

    public int Capacity => _entryIds.Length;
    public int Count => _count;

    /// <summary>Clears all entries in O(buckets) without allocating.</summary>
    public void Clear()
    {
        Array.Fill(_bucketHead, -1);
        _count = 0;
    }

    /// <summary>Inserts an item identifier and world position into the grid; returns false if full.</summary>
    public bool TryAdd(int id, Vector3 position)
    {
        if (_count >= _entryIds.Length)
            return false;

        var cellX = (int)MathF.Floor(position.X * _invCellSize);
        var cellZ = (int)MathF.Floor(position.Z * _invCellSize);
        var bucket = HashCell(cellX, cellZ, _bucketMask);

        var slot = _count++;
        _entryIds[slot] = id;
        _entryPositions[slot] = position;
        _nextEntry[slot] = _bucketHead[bucket];
        _bucketHead[bucket] = slot;
        return true;
    }

    /// <summary>
    /// Writes IDs of all entries within <paramref name="radiusMeters"/> in XZ to <paramref name="results"/>,
    /// returning the count written. Allocates zero heap bytes.
    /// </summary>
    public int QueryRadius(Vector3 center, float radiusMeters, Span<int> results)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(radiusMeters);
        if (_count == 0 || results.IsEmpty)
            return 0;

        var radiusSq = radiusMeters * radiusMeters;
        var minCellX = (int)MathF.Floor((center.X - radiusMeters) * _invCellSize);
        var maxCellX = (int)MathF.Floor((center.X + radiusMeters) * _invCellSize);
        var minCellZ = (int)MathF.Floor((center.Z - radiusMeters) * _invCellSize);
        var maxCellZ = (int)MathF.Floor((center.Z + radiusMeters) * _invCellSize);

        // If the query spans more cells than hash buckets, fall back to a flat linear scan over live entries
        // to avoid visiting the same hash bucket repeatedly.
        var spanX = (long)maxCellX - minCellX + 1;
        var spanZ = (long)maxCellZ - minCellZ + 1;
        var written = 0;

        if (spanX * spanZ > _bucketHead.Length)
        {
            for (var i = 0; i < _count; i++)
            {
                var pos = _entryPositions[i];
                var dx = pos.X - center.X;
                var dz = pos.Z - center.Z;
                if (dx * dx + dz * dz <= radiusSq)
                {
                    results[written++] = _entryIds[i];
                    if (written == results.Length)
                        return written;
                }
            }
            return written;
        }

        // Track visited buckets with a stackalloc bitmask so distinct cells colliding on the same hash
        // bucket are never scanned twice in one query.
        var wordCount = (_bucketHead.Length + 63) >> 6;
        Span<ulong> visitedBuckets = wordCount <= 16 ? stackalloc ulong[wordCount] : new ulong[wordCount];
        visitedBuckets.Clear();

        for (var cz = minCellZ; cz <= maxCellZ; cz++)
        {
            for (var cx = minCellX; cx <= maxCellX; cx++)
            {
                var bucket = HashCell(cx, cz, _bucketMask);
                var word = bucket >> 6;
                var bit = 1UL << (bucket & 63);
                if ((visitedBuckets[word] & bit) != 0)
                    continue;
                visitedBuckets[word] |= bit;

                for (var entry = _bucketHead[bucket]; entry >= 0; entry = _nextEntry[entry])
                {
                    var pos = _entryPositions[entry];
                    var dx = pos.X - center.X;
                    var dz = pos.Z - center.Z;
                    if (dx * dx + dz * dz <= radiusSq)
                    {
                        results[written++] = _entryIds[entry];
                        if (written == results.Length)
                            return written;
                    }
                }
            }
        }

        return written;
    }

    private static int HashCell(int x, int z, int mask)
    {
        unchecked
        {
            var h = (uint)x * 73856093u ^ (uint)z * 19349663u;
            h ^= h >> 16;
            return (int)(h & (uint)mask);
        }
    }
}
