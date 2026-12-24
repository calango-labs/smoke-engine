using System.Numerics;

namespace Smoke.Navigation;

/// <summary>
/// The vertical extents the baked terrain adds to line-of-sight tests: how far an obstacle on a surface reaches above it and
/// how thick a deck is below its top.
/// </summary>
/// <param name="ObstacleHeight">The height above a blocked surface, in world cell units, that the obstacle occupies.</param>
/// <param name="DeckThickness">The thickness, in <see cref="HeightfieldLayout.HeightUnit"/> units, of an upper-level surface below its top.</param>
public readonly record struct NavigationOcclusionProfile(float ObstacleHeight, int DeckThickness);

/// <summary>
/// Segment queries against the baked terrain and obstacle overlay of a <see cref="TiledNavigation"/>, without acquiring a tile.
/// Closed columns and the world outside the grid block at any height, as walls do.
/// </summary>
public static class NavigationOcclusion
{
    /// <summary>
    /// Whether the segment from <paramref name="start"/> to <paramref name="end"/>, in world cell units with Y up, crosses no column
    /// that occludes it. Returns <see langword="false"/> at the first occluding column.
    /// </summary>
    public static bool HasClearSegment(TiledNavigation navigation, Vector3 start, Vector3 end, in NavigationOcclusionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        var visitor = new ClearColumns(navigation, profile);
        return HeightfieldDda.Traverse(start, end, ref visitor);
    }

    /// <summary>
    /// Finds where the baked terrain of regions other than <paramref name="ignoredRegion"/> first blocks the segment from
    /// <paramref name="start"/> to <paramref name="end"/>, in world cell units. The column holding <paramref name="end"/> is
    /// not tested, so a target standing on the ground is not hidden by it. Returns the segment fraction at which the
    /// blocking column is entered. Closed columns block at any height, as they do for sight.
    /// </summary>
    public static bool TryFindOcclusion(TiledNavigation navigation, Vector3 start, Vector3 end, int ignoredRegion,
        in NavigationOcclusionProfile profile, out float fraction)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        var visitor = new ForeignColumns(navigation, profile, ignoredRegion, HeightfieldDda.Column(end.X), HeightfieldDda.Column(end.Z));
        fraction = 0f;
        if (HeightfieldDda.Traverse(start, end, ref visitor))
            return false;

        // The first blocked column is entered where the segment crosses its nearest boundaries on both axes.
        var offset = end - start;
        fraction = Math.Clamp(MathF.Max(Entry(start.X, offset.X, visitor.X), Entry(start.Z, offset.Z, visitor.Z)), 0f, 1f);
        return true;

        static float Entry(float from, float delta, int column) => delta == 0f
            ? float.NegativeInfinity
            : MathF.Min((column - 0.5f - from) / delta, (column + 0.5f - from) / delta);
    }

    /// <summary>Whether the vertical span <paramref name="low"/> to <paramref name="high"/> over one world column is blocked by terrain.</summary>
    public static bool Occludes(TiledNavigation navigation, int x, int z, float low, float high, in NavigationOcclusionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        var grid = navigation.Grid;
        if ((uint)x >= (uint)(grid.Width * HeightfieldLayout.Size) || (uint)z >= (uint)(grid.Height * HeightfieldLayout.Size))
            return true;
        var region = grid.GetRegion(x / HeightfieldLayout.Size, z / HeightfieldLayout.Size);
        var cell = new NavigationCell(x % HeightfieldLayout.Size, z % HeightfieldLayout.Size);
        // Closed columns represent walls, including when tiles are unloaded.
        var layout = navigation.BaseLayout(region);
        if (!HeightfieldSearch.IsWalkable(layout, cell))
            return true;
        var ground = navigation.GetSurfaceHeight(region, cell) * HeightfieldLayout.HeightUnit;
        if (low <= ground || navigation.IsBlocked(region, cell) && low <= ground + profile.ObstacleHeight)
            return true;

        var deck = cell with { Level = 1 };
        if (!HeightfieldSearch.IsWalkable(layout, deck))
            return false;
        var top = navigation.GetSurfaceHeight(region, deck) * HeightfieldLayout.HeightUnit;
        return high >= top - profile.DeckThickness * HeightfieldLayout.HeightUnit &&
            low <= top + (navigation.IsBlocked(region, deck) ? profile.ObstacleHeight : 0f);
    }

    private readonly struct ClearColumns(TiledNavigation navigation, NavigationOcclusionProfile profile) : HeightfieldDda.IColumnVisitor
    {
        public bool Visit(int x, int z, float minY, float maxY) => !Occludes(navigation, x, z, minY, maxY, profile);
    }

    private struct ForeignColumns(TiledNavigation navigation, NavigationOcclusionProfile profile, int ignoredRegion, int endX, int endZ)
        : HeightfieldDda.IColumnVisitor
    {
        public int X;
        public int Z;

        public bool Visit(int x, int z, float minY, float maxY)
        {
            var grid = navigation.Grid;
            var inGrid = (uint)x < (uint)(grid.Width * HeightfieldLayout.Size) && (uint)z < (uint)(grid.Height * HeightfieldLayout.Size);
            if (x == endX && z == endZ ||
                inGrid && grid.GetRegion(x / HeightfieldLayout.Size, z / HeightfieldLayout.Size) == ignoredRegion ||
                !Occludes(navigation, x, z, minY, maxY, profile))
                return true;
            (X, Z) = (x, z);
            return false;
        }
    }
}
