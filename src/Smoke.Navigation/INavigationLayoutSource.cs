namespace Smoke.Navigation;

/// <summary>
/// Supplies the layered heightfield of every region of a <see cref="NavigationGrid"/>, such as a procedural generator or
/// an authored tile set. <see cref="TiledNavigation.Bake"/> reads it once per region.
/// </summary>
/// <remarks>
/// A layout must be deterministic: equal arguments fill equal masks and heights, because streamed tiles are matched
/// against the baked graph by checksum. The tile border is closed except for doors, and both tiles that share a
/// boundary have walkable facing surfaces within <see cref="HeightfieldLayout.MaxStep"/> units at every door.
/// </remarks>
public interface INavigationLayoutSource
{
    /// <summary>
    /// An application-defined identifier of the layout family this source generates. Tiles and baked graphs carry it so a
    /// streamed tile of another family is rejected.
    /// </summary>
    int LayoutKind { get; }

    /// <summary>
    /// Fills the walkable surfaces and heights of one region, indexed by <see cref="HeightfieldLayout.Index(int, int, int)"/>.
    /// Both spans have the length of a full tile and start cleared.
    /// </summary>
    /// <remarks>
    /// Surfaces must fill each column from level 0 upward with at least <see cref="HeightfieldLayout.Clearance"/> units between
    /// them, and unused surfaces must have height zero.
    /// </remarks>
    void GenerateLayout(NavigationGrid grid, int regionId, Span<ulong> walkable, Span<byte> heights);

    /// <summary>A walkable cell of the region's layout that becomes its first graph node.</summary>
    NavigationCell GetLandmark(int regionId);
}
