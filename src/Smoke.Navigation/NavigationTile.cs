using System.Numerics;

namespace Smoke.Navigation;

/// <summary>One region's streamed layered heightfield with exact shortest paths between surfaces.</summary>
/// <remarks>
/// <para>
/// Each of the 16 × 16 columns holds up to <see cref="MaxLevels"/> walkable surfaces, each with an integer height in
/// <see cref="HeightUnit"/> cells. Surfaces of one column are at least <see cref="Clearance"/> units apart. A move goes
/// to one of the four neighboring columns, onto the surface whose height differs by at most <see cref="MaxStep"/>
/// units, and costs <c>1 + |Δh|</c>. On a uniform grid the step limit is also the slope limit. Larger differences are
/// cliffs, so no move drops from a bridge or a plateau, and level changes use ramps and stairs.
/// </para>
/// <para>
/// A tile is a lease owned by one load request. The baked <see cref="TiledNavigation"/> graph keeps only portals,
/// landmarks, their costs and a copy of each base layout, so routes and canonical progress never depend on residency.
/// A tile never stores dynamic obstacles: callers pass the navigation's overlay when they search it.
/// </para>
/// </remarks>
public sealed class NavigationTile : IDisposable
{
    /// <summary>The number of columns along each side of a tile.</summary>
    public const int Size = HeightfieldLayout.Size;

    /// <summary>The number of walkable surfaces a column can hold.</summary>
    public const int MaxLevels = HeightfieldLayout.MaxLevels;

    /// <summary>The height of one height unit, in cells.</summary>
    public const float HeightUnit = HeightfieldLayout.HeightUnit;

    /// <summary>The largest height difference, in units, that one move can climb or descend.</summary>
    public const int MaxStep = HeightfieldLayout.MaxStep;

    /// <summary>The smallest height difference, in units, between two surfaces of a column.</summary>
    public const int Clearance = HeightfieldLayout.Clearance;

    private ulong[]? _walkable;
    private byte[]? _heights;

    private NavigationTile(int regionId, int layoutKind, ulong[] walkable, byte[] heights)
    {
        ValidateColumns(walkable, heights);
        RegionId = regionId;
        LayoutKind = layoutKind;
        _walkable = walkable;
        _heights = heights;
        Checksum = HeightfieldLayout.ComputeChecksum(regionId, walkable, heights, blocked: default);
    }

    /// <summary>The region whose layout this tile holds.</summary>
    public int RegionId { get; }

    /// <summary>The <see cref="INavigationLayoutSource.LayoutKind"/> of the layout family the tile was generated from.</summary>
    public int LayoutKind { get; }

    /// <summary>Identifies the base layout and heights that the baked graph was computed from, without obstacles.</summary>
    public ulong Checksum { get; }

    /// <summary>Whether the lease was released.</summary>
    public bool IsDisposed => _walkable is null;

    /// <summary>Creates a tile from a surface mask and one height per surface, indexed by <see cref="HeightfieldLayout.Index(int, int, int)"/>.</summary>
    /// <remarks>The mask and heights are copied. See <see cref="INavigationLayoutSource.GenerateLayout"/> for the column rules.</remarks>
    public static NavigationTile FromMasks(int regionId, int layoutKind, ReadOnlySpan<ulong> walkable, ReadOnlySpan<byte> heights)
    {
        if (walkable.Length != HeightfieldLayout.MaskWords || heights.Length != HeightfieldLayout.CellCount)
            throw new ArgumentException($"A navigation layout has {HeightfieldLayout.CellCount} surfaces.", nameof(walkable));
        return new NavigationTile(regionId, layoutKind, walkable.ToArray(), heights.ToArray());
    }

    /// <summary>Creates a tile from explicit surfaces and heights, indexed by <c>level * 256 + y * 16 + x</c>.</summary>
    public static NavigationTile FromLayout(int regionId, int layoutKind, ReadOnlySpan<bool> walkable, ReadOnlySpan<byte> heights)
    {
        if (walkable.Length != HeightfieldLayout.CellCount || heights.Length != HeightfieldLayout.CellCount)
            throw new ArgumentException($"A navigation layout has {HeightfieldLayout.CellCount} surfaces.", nameof(walkable));
        var mask = new ulong[HeightfieldLayout.MaskWords];
        for (var index = 0; index < HeightfieldLayout.CellCount; index++)
        {
            if (walkable[index])
                mask[index >> 6] |= 1ul << index;
        }

        return new NavigationTile(regionId, layoutKind, mask, heights.ToArray());
    }

    /// <summary>Whether a surface of the tile is walkable in its base layout.</summary>
    public bool IsWalkable(NavigationCell cell) => HeightfieldSearch.IsWalkable(GetWalkable(), cell);

    /// <summary>The height of a walkable surface, in <see cref="HeightUnit"/> cells.</summary>
    public int GetSurfaceHeight(NavigationCell cell)
    {
        if (!IsWalkable(cell))
            throw new ArgumentException($"Navigation cell {cell} is not a walkable surface of region {RegionId}.", nameof(cell));
        return GetHeights()[HeightfieldLayout.Index(cell)];
    }

    /// <summary>
    /// The point of a walkable surface in the region-local frame, in cell units: X grows east, Y is up and Z grows
    /// north. The column <c>(x, y)</c> maps to <c>(x, height × 0.25, y)</c>, the same horizontal coordinates as the
    /// two-dimensional world cell units.
    /// </summary>
    public Vector3 GetLocalPosition(NavigationCell cell) => new(cell.X, GetSurfaceHeight(cell) * HeightUnit, cell.Y);

    /// <summary>
    /// The point of a walkable surface in world cell units: region <c>(rx, ry)</c> adds <c>(16 rx, 0, 16 ry)</c> to
    /// <see cref="GetLocalPosition"/>.
    /// </summary>
    public Vector3 GetWorldPosition(NavigationGrid grid, NavigationCell cell) => ToWorld(grid, RegionId, GetLocalPosition(cell));

    /// <summary>Moves a region-local position, in cell units, into the world frame of a grid.</summary>
    public static Vector3 ToWorld(NavigationGrid grid, int regionId, Vector3 local)
    {
        var (x, y) = grid.GetCoordinates(regionId);
        return local + new Vector3(x * Size, 0, y * Size);
    }

    /// <summary>Returns the layout checksum after applying an obstacle overlay, matching <see cref="TiledNavigation.GetLayoutChecksum"/>.</summary>
    public ulong GetLayoutChecksum(ReadOnlySpan<ulong> blocked) =>
        HeightfieldLayout.ComputeChecksum(RegionId, GetWalkable(), GetHeights(), blocked);

    /// <summary>
    /// Returns the cost of a cheapest path that avoids blocked surfaces, or -1 when the goal is unreachable. The optional
    /// path receives every cell from start to goal inclusive, and the optional costs the cost to reach each of them.
    /// </summary>
    public int FindPath(NavigationCell start, NavigationCell goal, ReadOnlySpan<ulong> blocked, HeightfieldScratch scratch,
        List<NavigationCell>? path, List<int>? costs = null)
    {
        Span<ulong> effective = stackalloc ulong[HeightfieldLayout.MaskWords];
        HeightfieldLayout.Combine(GetWalkable(), blocked, effective);
        return HeightfieldSearch.FindPath(effective, GetHeights(), start, goal, scratch, path, costs);
    }

    /// <summary>Like <see cref="FindPath"/>, but the start cell stays open under the overlay.</summary>
    public int FindLegPath(NavigationCell start, NavigationCell goal, ReadOnlySpan<ulong> blocked, HeightfieldScratch scratch,
        List<NavigationCell>? path, List<int>? costs = null)
    {
        Span<ulong> effective = stackalloc ulong[HeightfieldLayout.MaskWords];
        HeightfieldLayout.CombineKeepingStart(GetWalkable(), blocked, start, effective);
        return HeightfieldSearch.FindPath(effective, GetHeights(), start, goal, scratch, path, costs);
    }

    internal int FindPath(NavigationCell start, NavigationCell goal, HeightfieldScratch scratch, List<NavigationCell>? path) =>
        FindPath(start, goal, blocked: default, scratch, path);

    /// <summary>Releases the layout. Later queries throw <see cref="ObjectDisposedException"/>.</summary>
    public void Dispose()
    {
        _walkable = null;
        _heights = null;
    }

    private ulong[] GetWalkable() => _walkable ?? throw new ObjectDisposedException(nameof(NavigationTile));

    private byte[] GetHeights() => _heights ?? throw new ObjectDisposedException(nameof(NavigationTile));

    /// <summary>
    /// Requires surfaces to fill each column from level 0 upward with at least <see cref="Clearance"/> units between
    /// them, and unused surfaces to have height zero. A move therefore always has at most one target surface.
    /// </summary>
    internal static void ValidateColumns(ReadOnlySpan<ulong> walkable, ReadOnlySpan<byte> heights)
    {
        for (var column = 0; column < HeightfieldLayout.ColumnCount; column++)
        {
            for (var level = 0; level < MaxLevels; level++)
            {
                var index = level * HeightfieldLayout.ColumnCount + column;
                if (!HeightfieldLayout.IsSet(walkable, index))
                {
                    if (heights[index] != 0 || level + 1 < MaxLevels && HeightfieldLayout.IsSet(walkable, index + HeightfieldLayout.ColumnCount))
                        throw new InvalidOperationException($"Navigation column {column} has a surface above an empty level.");
                    continue;
                }

                if (level > 0 && heights[index] - heights[index - HeightfieldLayout.ColumnCount] < Clearance)
                    throw new InvalidOperationException($"Navigation column {column} has surfaces closer than the clearance.");
            }
        }
    }
}
