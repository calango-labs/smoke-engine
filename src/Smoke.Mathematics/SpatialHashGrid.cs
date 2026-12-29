using Smoke.Extensions;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Smoke.Mathematics;

/// <summary>
/// Fixed-capacity, zero-allocation 3D spatial hash grid for exact sphere and axis-aligned box proximity queries.
/// </summary>
/// <remarks>
/// Items inserted via <see cref="TryInsert"/> are tested as closed spheres, and items inserted via
/// <see cref="TryInsertBounds"/> are tested as closed axis-aligned bounding boxes.
/// Grid indexing supports items whose cell coordinates fit within <see cref="int.MinValue"/> to <see cref="int.MaxValue"/>;
/// items outside that range or requiring more cell slots than remain fail insertion without mutating the grid.
/// </remarks>
public sealed class SpatialHashGrid
{
    private const int MaxBucketCount = 1 << 30;

    [StructLayout(LayoutKind.Explicit)]
    private struct ShapePayload
    {
        [FieldOffset(0)] public Vector3 Position;
        [FieldOffset(12)] public float Radius;
        [FieldOffset(0)] public int BoxIndex;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ShapePayload(Vector3 position, float radius)
        {
            BoxIndex = 0;
            Position = position;
            Radius = radius;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ShapePayload(int boxIndex)
        {
            Position = default;
            BoxIndex = boxIndex;
            Radius = -1f;
        }
    }

    private struct Entry
    {
        public int Id;
        public int CellX;
        public int CellY;
        public int CellZ;
        public int Next;
        public ShapePayload Payload;
    }

    private readonly int[] _bucketHeads;
    private readonly Entry[] _entries;
    private readonly int _bucketMask;
    private readonly double _cellSizeDouble;
    private BoundingBox3[]? _boxes;
    private int _entryCount;
    private int _boxCount;

    /// <summary>Creates a spatial hash grid with pre-allocated bucket and entry storage.</summary>
    public SpatialHashGrid(float cellSize, int bucketCount = 4096, int maxEntries = 8192)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(cellSize);
        if (!float.IsFinite(1f / cellSize))
            throw new ArgumentOutOfRangeException(nameof(cellSize), "Cell size must have a finite reciprocal.");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(bucketCount, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bucketCount, MaxBucketCount);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxEntries, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxEntries, Array.MaxLength);

        var powerOfTwoBuckets = (int)BitOperations.RoundUpToPowerOf2((uint)bucketCount);
        CellSize = cellSize;
        _cellSizeDouble = cellSize;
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
        _boxCount = 0;
    }

    /// <summary>Inserts an item represented by a closed sphere into all overlapped cells.</summary>
    public bool TryInsert(int id, Vector3 position, float radius = 0f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(radius);

        double r = radius;
        if (!TryGetCellRange(
                position.X - r, position.Y - r, position.Z - r,
                position.X + r, position.Y + r, position.Z + r,
                out var minX, out var minY, out var minZ,
                out var maxX, out var maxY, out var maxZ))
        {
            return false;
        }

        var remaining = _entries.Length - _entryCount;
        if (!IsCellCountWithinLimit(minX, minY, minZ, maxX, maxY, maxZ, remaining))
            return false;

        InsertCells(id, minX, minY, minZ, maxX, maxY, maxZ, new ShapePayload(position, radius));
        return true;
    }

    /// <summary>Inserts an item represented by a closed axis-aligned bounding box into all overlapped cells.</summary>
    public bool TryInsertBounds(int id, BoundingBox3 bounds)
    {
        ValidateBounds(bounds);

        if (!TryGetCellRange(
                bounds.Min.X, bounds.Min.Y, bounds.Min.Z,
                bounds.Max.X, bounds.Max.Y, bounds.Max.Z,
                out var minX, out var minY, out var minZ,
                out var maxX, out var maxY, out var maxZ))
        {
            return false;
        }

        var remaining = _entries.Length - _entryCount;
        if (!IsCellCountWithinLimit(minX, minY, minZ, maxX, maxY, maxZ, remaining))
            return false;

        var boxes = _boxes ??= new BoundingBox3[_entries.Length];
        var boxIndex = _boxCount++;
        boxes[boxIndex] = bounds;

        InsertCells(id, minX, minY, minZ, maxX, maxY, maxZ, new ShapePayload(boxIndex));
        return true;
    }

    /// <summary>Finds unique item IDs whose stored shape overlaps the query sphere, returning the count written.</summary>
    public int QuerySphere(Vector3 center, float radius, Span<int> results)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(center);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(radius);

        if (results.IsEmpty || _entryCount == 0)
            return 0;

        double r = radius;
        if (!TryGetCellRange(
                center.X - r, center.Y - r, center.Z - r,
                center.X + r, center.Y + r, center.Z + r,
                out var minX, out var minY, out var minZ,
                out var maxX, out var maxY, out var maxZ) ||
            !IsCellCountWithinLimit(minX, minY, minZ, maxX, maxY, maxZ, _entryCount))
        {
            return QuerySphereLinear(center, radius, results);
        }

        var count = 0;
        for (var cz = (long)minZ; cz <= maxZ; cz++)
        {
            var icZ = (int)cz;
            for (var cy = (long)minY; cy <= maxY; cy++)
            {
                var icY = (int)cy;
                for (var cx = (long)minX; cx <= maxX; cx++)
                {
                    var icX = (int)cx;
                    var bucket = HashCell(icX, icY, icZ) & _bucketMask;
                    var index = _bucketHeads[bucket];
                    while (index >= 0)
                    {
                        ref readonly var entry = ref _entries[index];
                        if (entry.CellX == icX && entry.CellY == icY && entry.CellZ == icZ &&
                            EntryIntersectsSphere(in entry, center, radius) &&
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

    /// <summary>Finds unique item IDs whose stored shape overlaps <paramref name="bounds"/>, returning the count written.</summary>
    public int QueryBox(BoundingBox3 bounds, Span<int> results)
    {
        ValidateBounds(bounds);

        if (results.IsEmpty || _entryCount == 0)
            return 0;

        if (!TryGetCellRange(
                bounds.Min.X, bounds.Min.Y, bounds.Min.Z,
                bounds.Max.X, bounds.Max.Y, bounds.Max.Z,
                out var minX, out var minY, out var minZ,
                out var maxX, out var maxY, out var maxZ) ||
            !IsCellCountWithinLimit(minX, minY, minZ, maxX, maxY, maxZ, _entryCount))
        {
            return QueryBoxLinear(in bounds, results);
        }

        var count = 0;
        for (var cz = (long)minZ; cz <= maxZ; cz++)
        {
            var icZ = (int)cz;
            for (var cy = (long)minY; cy <= maxY; cy++)
            {
                var icY = (int)cy;
                for (var cx = (long)minX; cx <= maxX; cx++)
                {
                    var icX = (int)cx;
                    var bucket = HashCell(icX, icY, icZ) & _bucketMask;
                    var index = _bucketHeads[bucket];
                    while (index >= 0)
                    {
                        ref readonly var entry = ref _entries[index];
                        if (entry.CellX == icX && entry.CellY == icY && entry.CellZ == icZ &&
                            EntryIntersectsBox(in entry, in bounds) &&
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

    private void InsertCells(
        int id,
        int minX, int minY, int minZ,
        int maxX, int maxY, int maxZ,
        ShapePayload payload)
    {
        for (var cz = (long)minZ; cz <= maxZ; cz++)
        {
            var icZ = (int)cz;
            for (var cy = (long)minY; cy <= maxY; cy++)
            {
                var icY = (int)cy;
                for (var cx = (long)minX; cx <= maxX; cx++)
                {
                    var icX = (int)cx;
                    var bucket = HashCell(icX, icY, icZ) & _bucketMask;
                    var entryIndex = _entryCount++;
                    _entries[entryIndex] = new Entry
                    {
                        Id = id,
                        CellX = icX,
                        CellY = icY,
                        CellZ = icZ,
                        Next = _bucketHeads[bucket],
                        Payload = payload
                    };
                    _bucketHeads[bucket] = entryIndex;
                }
            }
        }
    }

    private int QuerySphereLinear(Vector3 center, float radius, Span<int> results)
    {
        var count = 0;
        var entryCount = _entryCount;
        for (var i = 0; i < entryCount; i++)
        {
            ref readonly var entry = ref _entries[i];
            if (EntryIntersectsSphere(in entry, center, radius) &&
                !ContainsId(results[..count], entry.Id))
            {
                results[count++] = entry.Id;
                if (count == results.Length)
                    return count;
            }
        }

        return count;
    }

    private int QueryBoxLinear(in BoundingBox3 bounds, Span<int> results)
    {
        var count = 0;
        var entryCount = _entryCount;
        for (var i = 0; i < entryCount; i++)
        {
            ref readonly var entry = ref _entries[i];
            if (EntryIntersectsBox(in entry, in bounds) &&
                !ContainsId(results[..count], entry.Id))
            {
                results[count++] = entry.Id;
                if (count == results.Length)
                    return count;
            }
        }

        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool EntryIntersectsSphere(in Entry entry, Vector3 center, float radius)
    {
        if (entry.Payload.Radius >= 0f)
            return SphereIntersectsSphere(entry.Payload.Position, entry.Payload.Radius, center, radius);

        return SphereIntersectsBox(center, radius, in _boxes![entry.Payload.BoxIndex]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool EntryIntersectsBox(in Entry entry, in BoundingBox3 bounds)
    {
        if (entry.Payload.Radius >= 0f)
            return SphereIntersectsBox(entry.Payload.Position, entry.Payload.Radius, in bounds);

        return BoxIntersectsBox(in _boxes![entry.Payload.BoxIndex], in bounds);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SphereIntersectsSphere(Vector3 centerA, float radiusA, Vector3 centerB, float radiusB)
    {
        var dx = (double)centerA.X - centerB.X;
        var dy = (double)centerA.Y - centerB.Y;
        var dz = (double)centerA.Z - centerB.Z;
        var sum = (double)radiusA + radiusB;
        return dx * dx + dy * dy + dz * dz <= sum * sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SphereIntersectsBox(Vector3 center, float radius, in BoundingBox3 box)
    {
        double cx = center.X;
        double cy = center.Y;
        double cz = center.Z;
        var dx = cx < box.Min.X ? box.Min.X - cx : (cx > box.Max.X ? cx - box.Max.X : 0d);
        var dy = cy < box.Min.Y ? box.Min.Y - cy : (cy > box.Max.Y ? cy - box.Max.Y : 0d);
        var dz = cz < box.Min.Z ? box.Min.Z - cz : (cz > box.Max.Z ? cz - box.Max.Z : 0d);
        double r = radius;
        return dx * dx + dy * dy + dz * dz <= r * r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool BoxIntersectsBox(in BoundingBox3 a, in BoundingBox3 b) =>
        a.Min.X <= b.Max.X && b.Min.X <= a.Max.X &&
        a.Min.Y <= b.Max.Y && b.Min.Y <= a.Max.Y &&
        a.Min.Z <= b.Max.Z && b.Min.Z <= a.Max.Z;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetCellRange(
        double minX, double minY, double minZ,
        double maxX, double maxY, double maxZ,
        out int cellMinX, out int cellMinY, out int cellMinZ,
        out int cellMaxX, out int cellMaxY, out int cellMaxZ)
    {
        var fMinX = Math.Floor(minX / _cellSizeDouble);
        var fMinY = Math.Floor(minY / _cellSizeDouble);
        var fMinZ = Math.Floor(minZ / _cellSizeDouble);
        var fMaxX = Math.Floor(maxX / _cellSizeDouble);
        var fMaxY = Math.Floor(maxY / _cellSizeDouble);
        var fMaxZ = Math.Floor(maxZ / _cellSizeDouble);

        if (fMinX < int.MinValue || fMaxX > int.MaxValue ||
            fMinY < int.MinValue || fMaxY > int.MaxValue ||
            fMinZ < int.MinValue || fMaxZ > int.MaxValue)
        {
            cellMinX = cellMinY = cellMinZ = 0;
            cellMaxX = cellMaxY = cellMaxZ = 0;
            return false;
        }

        cellMinX = (int)fMinX;
        cellMinY = (int)fMinY;
        cellMinZ = (int)fMinZ;
        cellMaxX = (int)fMaxX;
        cellMaxY = (int)fMaxY;
        cellMaxZ = (int)fMaxZ;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsCellCountWithinLimit(
        int minX, int minY, int minZ,
        int maxX, int maxY, int maxZ,
        int limit)
    {
        if (limit <= 0)
            return false;

        var spanX = (long)maxX - minX + 1L;
        if (spanX > limit)
            return false;

        var remainingAfterX = limit / spanX;
        var spanY = (long)maxY - minY + 1L;
        if (spanY > remainingAfterX)
            return false;

        var remainingAfterXY = remainingAfterX / spanY;
        var spanZ = (long)maxZ - minZ + 1L;
        return spanZ <= remainingAfterXY;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ValidateBounds(BoundingBox3 bounds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(bounds.Min, nameof(bounds));
        ArgumentOutOfRangeException.ThrowIfNotFinite(bounds.Max, nameof(bounds));
        if (bounds.Min.X > bounds.Max.X || bounds.Min.Y > bounds.Max.Y || bounds.Min.Z > bounds.Max.Z)
            throw new ArgumentOutOfRangeException(nameof(bounds), "The maximum corner must be at or above the minimum on each axis.");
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
