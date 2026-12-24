using System.Numerics;

namespace Smoke.Navigation;

/// <summary>
/// A walkable surface in a layered heightfield tile: the column <c>(X, Y)</c> and the surface's level in that column.
/// X grows east and Y grows north toward the neighboring regions. Level 0 is the lowest surface of the column and
/// higher levels lie above it, such as a bridge deck over the ground below.
/// </summary>
public readonly record struct NavigationCell(int X, int Y, int Level = 0);

/// <summary>A width × height grid of navigation regions where <c>regionId = y * Width + x</c>.</summary>
public readonly record struct NavigationGrid
{
    /// <summary>Creates a grid of at least one region on each axis.</summary>
    public NavigationGrid(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        Width = width;
        Height = height;
    }

    /// <summary>The number of regions along X.</summary>
    public int Width { get; }

    /// <summary>The number of regions along Y.</summary>
    public int Height { get; }

    /// <summary>The number of regions in the grid.</summary>
    public int RegionCount => Width * Height;

    /// <summary>The id of the region at grid coordinates <paramref name="x"/>, <paramref name="y"/>.</summary>
    public int GetRegion(int x, int y)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height)
            throw new ArgumentOutOfRangeException(nameof(x), $"Region ({x}, {y}) is outside the {Width}x{Height} navigation grid.");
        return y * Width + x;
    }

    /// <summary>The grid coordinates of a region id.</summary>
    public (int X, int Y) GetCoordinates(int regionId)
    {
        ValidateRegion(regionId);
        return (regionId % Width, regionId / Width);
    }

    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> when the id is not a region of the grid.</summary>
    public void ValidateRegion(int regionId)
    {
        if ((uint)regionId >= (uint)RegionCount)
            throw new ArgumentOutOfRangeException(nameof(regionId));
    }

    /// <summary>
    /// The region whose tile contains a world position in world cell units, or -1 outside the grid. Region
    /// <c>(rx, ry)</c> covers the columns <c>16 rx</c> to <c>16 rx + 15</c> on X and <c>16 ry</c> to <c>16 ry + 15</c> on Z.
    /// </summary>
    public int GetRegionAt(Vector3 position)
    {
        var x = HeightfieldDda.Column(position.X);
        var z = HeightfieldDda.Column(position.Z);
        return (uint)x < (uint)(Width * HeightfieldLayout.Size) && (uint)z < (uint)(Height * HeightfieldLayout.Size)
            ? GetRegion(x / HeightfieldLayout.Size, z / HeightfieldLayout.Size)
            : -1;
    }
}

/// <summary>Shared geometry constants and bitmask indexing for 16×16 layered heightfield tiles.</summary>
public static class HeightfieldLayout
{
    /// <summary>The number of columns along each side of a tile.</summary>
    public const int Size = 16;

    /// <summary>The number of walkable surfaces a column can hold.</summary>
    public const int MaxLevels = 2;

    /// <summary>The height of one height unit, in cells.</summary>
    public const float HeightUnit = 0.25f;

    /// <summary>The largest height difference, in units, that one move can climb or descend.</summary>
    public const int MaxStep = 2;

    /// <summary>The smallest height difference, in units, between two surfaces of a column.</summary>
    public const int Clearance = 8;

    /// <summary>The number of columns of a tile.</summary>
    public const int ColumnCount = Size * Size;

    /// <summary>The number of surfaces of a tile, counting every level of every column.</summary>
    public const int CellCount = ColumnCount * MaxLevels;

    /// <summary>The number of 64-bit words of a surface mask.</summary>
    public const int MaskWords = CellCount / 64;

    /// <summary>Whether a cell names a surface inside a tile.</summary>
    public static bool InRange(NavigationCell cell) =>
        (uint)cell.X < Size && (uint)cell.Y < Size && (uint)cell.Level < MaxLevels;

    /// <summary>The surface index <c>(level * 16 + y) * 16 + x</c> used by masks and height arrays.</summary>
    public static int Index(int x, int y, int level = 0) => (level * Size + y) * Size + x;

    /// <summary>The surface index of a cell.</summary>
    public static int Index(NavigationCell cell) => Index(cell.X, cell.Y, cell.Level);

    /// <summary>The cell of a surface index.</summary>
    public static NavigationCell Cell(int index)
    {
        var level = index / ColumnCount;
        var column = index - level * ColumnCount;
        return new NavigationCell(column % Size, column / Size, level);
    }

    /// <summary>Whether one bit of a surface mask is set.</summary>
    public static bool IsSet(ReadOnlySpan<ulong> mask, int index) =>
        (mask[index >> 6] & (1UL << (index & 63))) != 0;

    /// <summary>Sets one bit of a surface mask.</summary>
    public static void SetBit(Span<ulong> mask, int index) =>
        mask[index >> 6] |= 1UL << (index & 63);

    /// <summary>Clears one bit of a surface mask.</summary>
    public static void ClearBit(Span<ulong> mask, int index) =>
        mask[index >> 6] &= ~(1UL << (index & 63));

    /// <summary>Sets or clears one bit of a surface mask.</summary>
    public static void Set(Span<ulong> mask, int index, bool value)
    {
        if (value)
            SetBit(mask, index);
        else
            ClearBit(mask, index);
    }

    /// <summary>Writes the walkable surfaces that are not blocked. An empty overlay blocks nothing.</summary>
    public static void Combine(ReadOnlySpan<ulong> walkable, ReadOnlySpan<ulong> blocked, Span<ulong> destination)
    {
        for (var word = 0; word < MaskWords; word++)
            destination[word] = walkable[word] & ~(blocked.IsEmpty ? 0 : blocked[word]);
    }

    /// <summary>Combines a layout and an overlay, then reopens the start cell if the base layout allows it.</summary>
    public static void CombineKeepingStart(ReadOnlySpan<ulong> baseMask, ReadOnlySpan<ulong> blocked, NavigationCell start, Span<ulong> destination)
    {
        Combine(baseMask, blocked, destination);
        if (InRange(start))
        {
            var startIndex = Index(start);
            if (IsSet(baseMask, startIndex))
                SetBit(destination, startIndex);
        }
    }

    /// <summary>
    /// An FNV-1a hash of the region id, of whether each surface is left open by <paramref name="blocked"/>, and of the
    /// height of every open surface. An empty overlay blocks nothing. Saved navigation compares it, so its value is part of the format.
    /// </summary>
    public static ulong ComputeChecksum(int regionId, ReadOnlySpan<ulong> walkable, ReadOnlySpan<byte> heights, ReadOnlySpan<ulong> blocked)
    {
        const ulong prime = 1099511628211;
        Span<ulong> effective = stackalloc ulong[MaskWords];
        Combine(walkable, blocked, effective);
        var hash = 14695981039346656037 ^ (ulong)(uint)regionId;
        for (var index = 0; index < CellCount; index++)
        {
            var bit = effective[index >> 6] >> index & 1;
            hash = (hash ^ bit) * prime;
            if (bit != 0)
                hash = (hash ^ heights[index]) * prime;
        }

        return hash;
    }
}
