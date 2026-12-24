namespace Smoke.Navigation;

/// <summary>A baked route node: a region landmark or a walkable surface on a shared region boundary.</summary>
public readonly record struct NavigationNode(int RegionId, NavigationCell Cell);

/// <summary>A canonical blocked surface, such as a barrier, that gameplay placed in a region. The cell's level selects the surface.</summary>
public readonly record struct NavigationObstacle(int RegionId, NavigationCell Cell);

/// <summary>
/// Partitioned navigation for a two-dimensional grid of regions whose tiles are layered heightfields. Baking keeps a
/// small portal graph resident and releases every tile. Detailed paths are recomputed from streamed tiles when they
/// are resident.
/// </summary>
/// <remarks>
/// <para>
/// Regions connect on all four sides where both facing edge surfaces are walkable and their heights differ by at most
/// <see cref="NavigationTile.MaxStep"/>. Within a region, every pair of nodes connects by its exact cheapest path cost,
/// where a move costs <c>1 + |Δh|</c>, so a route through the graph has the same cost whether its regions are
/// traversed in detail or abstractly. Crossing a boundary costs the same as a move inside a tile.
/// </para>
/// <para>
/// Dynamic obstacles are a canonical overlay of blocked surfaces. The graph keeps a copy of each base layout: a 512-bit
/// surface mask and 512 one-byte heights (576 bytes per region), so changing an obstacle re-bakes only that region's
/// intra-region costs and its portals' crossing edges without loading the tile. The node set and edge structure never
/// change: an unreachable pair or a blocked portal has a cost of -1 and routes skip it.
/// </para>
/// The navigation and its agents belong to one logical caller.
/// </remarks>
public sealed class TiledNavigation
{
    /// <summary>The cost of an edge or a path that does not exist or is blocked.</summary>
    public const int Unreachable = -1;

    private readonly NavigationNode[] _nodes;
    private readonly int[] _landmarks;
    private readonly int[] _regionStarts;
    private readonly int[] _partners;
    private readonly ulong[] _checksums;
    private readonly ulong[] _baseLayouts;
    private readonly byte[] _baseHeights;
    private readonly ulong[] _blocked;
    private readonly int[] _regionRevisions;
    private readonly int[] _edgeStarts;
    private readonly int[] _edgeTargets;
    private readonly int[] _edgeCosts;
    private readonly int[] _distances = new int[HeightfieldLayout.CellCount];
    private readonly GraphRouteSearch _routes;

    private TiledNavigation(NavigationGrid grid, int layoutKind, NavigationNode[] nodes, int[] landmarks,
        int[] regionStarts, int[] partners, ulong[] checksums, ulong[] baseLayouts, byte[] baseHeights)
    {
        Grid = grid;
        LayoutKind = layoutKind;
        _baseHeights = baseHeights;
        _nodes = nodes;
        _landmarks = landmarks;
        _regionStarts = regionStarts;
        _partners = partners;
        _checksums = checksums;
        _baseLayouts = baseLayouts;
        _blocked = new ulong[baseLayouts.Length];
        _regionRevisions = new int[grid.RegionCount];

        // Each node lists the other nodes of its region in node order, then its partner across the boundary.
        _edgeStarts = new int[nodes.Length + 1];
        for (var node = 0; node < nodes.Length; node++)
        {
            var region = nodes[node].RegionId;
            var count = regionStarts[region + 1] - regionStarts[region] - 1 + (partners[node] >= 0 ? 1 : 0);
            _edgeStarts[node + 1] = _edgeStarts[node] + count;
        }

        _edgeTargets = new int[_edgeStarts[^1]];
        _edgeCosts = new int[_edgeStarts[^1]];
        for (var node = 0; node < nodes.Length; node++)
        {
            var region = nodes[node].RegionId;
            var slot = _edgeStarts[node];
            for (var other = regionStarts[region]; other < regionStarts[region + 1]; other++)
            {
                if (other != node)
                    _edgeTargets[slot++] = other;
            }

            if (partners[node] >= 0)
                _edgeTargets[slot] = partners[node];
        }

        _routes = new GraphRouteSearch(_edgeStarts, _edgeTargets);
        Scratch = new HeightfieldScratch();
    }

    /// <summary>The grid of regions the graph was baked for.</summary>
    public NavigationGrid Grid { get; }

    /// <summary>The <see cref="INavigationLayoutSource.LayoutKind"/> that streamed tiles must match.</summary>
    public int LayoutKind { get; }

    /// <summary>The number of regions in the grid.</summary>
    public int RegionCount => _landmarks.Length;

    /// <summary>The number of baked nodes: each region's landmark and its boundary portals.</summary>
    public int NodeCount => _nodes.Length;

    /// <summary>The number of directed edges between nodes.</summary>
    public int EdgeCount => _edgeTargets.Length;

    /// <summary>Changes whenever an obstacle change alters the overlay. Agents compare it to replan lazily.</summary>
    public long Revision { get; private set; }

    /// <summary>The number of blocked surfaces in the overlay.</summary>
    public int ObstacleCount { get; private set; }

    internal HeightfieldScratch Scratch { get; }

    /// <summary>Generates every tile layout once and keeps its portals, landmark, costs, checksum and base layout.</summary>
    public static TiledNavigation Bake(NavigationGrid grid, INavigationLayoutSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var regionCount = grid.RegionCount;
        var layouts = new ulong[regionCount * HeightfieldLayout.MaskWords];
        var heights = new byte[regionCount * HeightfieldLayout.CellCount];
        var checksums = new ulong[regionCount];
        for (var region = 0; region < regionCount; region++)
        {
            source.GenerateLayout(grid, region, Layout(region), Heights(region));
            NavigationTile.ValidateColumns(Layout(region), Heights(region));
            checksums[region] = HeightfieldLayout.ComputeChecksum(region, Layout(region), Heights(region), blocked: default);
        }

        // Nodes per region: the landmark, then portals on the south, west, east and north sides.
        const int last = NavigationTile.Size - 1;
        var nodes = new List<NavigationNode>();
        var landmarks = new int[regionCount];
        var regionStarts = new int[regionCount + 1];
        for (var region = 0; region < regionCount; region++)
        {
            var (x, y) = grid.GetCoordinates(region);
            regionStarts[region] = nodes.Count;
            landmarks[region] = nodes.Count;
            var landmark = source.GetLandmark(region);
            if (!HeightfieldSearch.IsWalkable(Layout(region), landmark))
                throw new InvalidOperationException($"Navigation region {region} has a blocked landmark.");
            nodes.Add(new NavigationNode(region, landmark));
            if (y > 0)
                AddPortals(region, region - grid.Width, t => new NavigationCell(t, 0), t => new NavigationCell(t, last));
            if (x > 0)
                AddPortals(region, region - 1, t => new NavigationCell(0, t), t => new NavigationCell(last, t));
            if (x + 1 < grid.Width)
                AddPortals(region, region + 1, t => new NavigationCell(last, t), t => new NavigationCell(0, t));
            if (y + 1 < grid.Height)
                AddPortals(region, region + grid.Width, t => new NavigationCell(t, last), t => new NavigationCell(t, 0));
        }

        regionStarts[regionCount] = nodes.Count;
        var partners = new int[nodes.Count];
        partners.AsSpan().Fill(-1);
        for (var node = 0; node < nodes.Count; node++)
        {
            var (region, cell) = nodes[node];
            var (x, y) = grid.GetCoordinates(region);
            var (neighbor, facing) = cell switch
            {
                { Y: 0 } => (region - grid.Width, cell with { Y = last }),
                { X: 0 } => (region - 1, cell with { X = last }),
                { X: last } => (region + 1, cell with { X = 0 }),
                { Y: last } => (region + grid.Width, cell with { Y = 0 }),
                _ => (-1, default),
            };
            if (neighbor < 0)
                continue;
            // The partner is the facing column's surface within a step. Column clearance makes it unique.
            for (var other = regionStarts[neighbor]; other < regionStarts[neighbor + 1]; other++)
            {
                var otherCell = nodes[other].Cell;
                if (otherCell.X == facing.X && otherCell.Y == facing.Y &&
                    HeightfieldSearch.StepCost(Height(region, cell), Height(neighbor, otherCell)) > 0)
                {
                    partners[node] = other;
                }
            }

            if (partners[node] < 0)
                throw new InvalidOperationException($"Navigation portal {cell} of region {region} ({x}, {y}) has no partner.");
        }

        var navigation = new TiledNavigation(grid, source.LayoutKind, [.. nodes], landmarks, regionStarts, partners, checksums, layouts,
            heights);
        for (var region = 0; region < regionCount; region++)
        {
            navigation.RebakeRegion(region);
            for (var node = regionStarts[region]; node < regionStarts[region + 1]; node++)
            {
                foreach (var cost in navigation._edgeCosts.AsSpan(navigation._edgeStarts[node], navigation._edgeStarts[node + 1] - navigation._edgeStarts[node]))
                {
                    if (cost < 0)
                        throw new InvalidOperationException($"Navigation region {region} is not connected.");
                }
            }
        }

        return navigation;

        Span<ulong> Layout(int region) => layouts.AsSpan(region * HeightfieldLayout.MaskWords, HeightfieldLayout.MaskWords);

        Span<byte> Heights(int region) => heights.AsSpan(region * HeightfieldLayout.CellCount, HeightfieldLayout.CellCount);

        int Height(int region, NavigationCell cell) => Heights(region)[HeightfieldLayout.Index(cell)];

        // A portal is a boundary surface whose facing surface is walkable and within a step, in t order, then level order.
        void AddPortals(int region, int neighbor, Func<int, NavigationCell> own, Func<int, NavigationCell> facing)
        {
            var count = 0;
            for (var t = 1; t < last; t++)
            {
                for (var level = 0; level < NavigationTile.MaxLevels; level++)
                {
                    var cell = own(t) with { Level = level };
                    if (!HeightfieldSearch.IsWalkable(Layout(region), cell))
                        continue;
                    for (var facingLevel = 0; facingLevel < NavigationTile.MaxLevels; facingLevel++)
                    {
                        var other = facing(t) with { Level = facingLevel };
                        if (HeightfieldSearch.IsWalkable(Layout(neighbor), other) &&
                            HeightfieldSearch.StepCost(Height(region, cell), Height(neighbor, other)) > 0)
                        {
                            nodes.Add(new NavigationNode(region, cell));
                            count++;
                            break;
                        }
                    }
                }
            }

            if (count == 0)
                throw new InvalidOperationException($"Navigation regions {region} and {neighbor} share no portal.");
        }
    }

    /// <summary>The region and surface of a baked node.</summary>
    public NavigationNode GetNode(int node) => _nodes[node];

    /// <summary>The node of a region's landmark.</summary>
    public int GetLandmark(int regionId) => _landmarks[regionId];

    /// <summary>The checksum of the base tile layout and heights that streamed tiles must match.</summary>
    public ulong GetChecksum(int regionId) => _checksums[regionId];

    /// <summary>The checksum of the region's base layout with the obstacle overlay applied.</summary>
    public ulong GetLayoutChecksum(int regionId) =>
        HeightfieldLayout.ComputeChecksum(regionId, BaseLayout(regionId), BaseHeights(regionId), Blocked(regionId));

    /// <summary>Counts obstacle changes in a region. Detailed paths cached for an older revision are recomputed.</summary>
    public int GetRegionRevision(int regionId) => _regionRevisions[regionId];

    /// <summary>The nodes of one region, as a range of node indices.</summary>
    public (int Start, int End) GetRegionNodes(int regionId) => (_regionStarts[regionId], _regionStarts[regionId + 1]);

    /// <summary>The obstacle overlay of a region as a surface mask indexed by <see cref="HeightfieldLayout.Index(int, int, int)"/>.</summary>
    public ReadOnlySpan<ulong> Blocked(int regionId) => _blocked.AsSpan(regionId * HeightfieldLayout.MaskWords, HeightfieldLayout.MaskWords);

    /// <summary>The target nodes of a node's edges: the other nodes of its region in node order, then its partner across the boundary.</summary>
    public ReadOnlySpan<int> GetEdgeTargets(int node) => _edgeTargets.AsSpan(_edgeStarts[node], _edgeStarts[node + 1] - _edgeStarts[node]);

    internal ReadOnlySpan<int> GetEdgeCosts(int node) => _edgeCosts.AsSpan(_edgeStarts[node], _edgeStarts[node + 1] - _edgeStarts[node]);

    /// <summary>Returns the cost of the direct edge between two nodes, or -1 when they are not adjacent or the edge is blocked.</summary>
    public int GetEdgeCost(int from, int to)
    {
        var slot = FindEdgeSlot(from, to);
        return slot < 0 ? Unreachable : _edgeCosts[slot];
    }

    /// <summary>Returns the stable index of the edge between two nodes, or -1 when the graph has no such edge.</summary>
    internal int FindEdgeSlot(int from, int to)
    {
        var targets = GetEdgeTargets(from);
        for (var index = 0; index < targets.Length; index++)
        {
            if (targets[index] == to)
                return _edgeStarts[from] + index;
        }

        return -1;
    }

    internal int GetEdgeCostAt(int slot) => _edgeCosts[slot];

    /// <summary>Whether a surface is walkable in the base layout and not blocked, without loading the tile.</summary>
    public bool IsWalkable(int regionId, NavigationCell cell) =>
        HeightfieldSearch.IsWalkable(BaseLayout(regionId), cell) && !IsBlocked(regionId, cell);

    /// <summary>Whether the obstacle overlay blocks a surface of a region.</summary>
    public bool IsBlocked(int regionId, NavigationCell cell)
    {
        Grid.ValidateRegion(regionId);
        return HeightfieldLayout.InRange(cell) && HeightfieldLayout.IsSet(Blocked(regionId), HeightfieldLayout.Index(cell));
    }

    /// <summary>
    /// The baked height of a walkable base surface, in <see cref="NavigationTile.HeightUnit"/> cells, without loading the
    /// tile. Obstacles do not change heights.
    /// </summary>
    public int GetSurfaceHeight(int regionId, NavigationCell cell)
    {
        Grid.ValidateRegion(regionId);
        if (!HeightfieldSearch.IsWalkable(BaseLayout(regionId), cell))
            throw new ArgumentException($"Navigation cell {cell} is not a walkable surface of region {regionId}.", nameof(cell));
        return BaseHeights(regionId)[HeightfieldLayout.Index(cell)];
    }

    /// <summary>
    /// Adds or removes a blocked surface and re-bakes the region. Returns whether the overlay changed. Agents
    /// replan lazily at their next <see cref="NavigationAgent.Refresh"/>.
    /// </summary>
    public bool SetBlocked(int regionId, NavigationCell cell, bool blocked)
    {
        Grid.ValidateRegion(regionId);
        if (!HeightfieldLayout.InRange(cell))
            throw new ArgumentOutOfRangeException(nameof(cell));
        if (IsBlocked(regionId, cell) == blocked)
            return false;

        HeightfieldLayout.Set(_blocked.AsSpan(regionId * HeightfieldLayout.MaskWords, HeightfieldLayout.MaskWords), HeightfieldLayout.Index(cell), blocked);
        ObstacleCount += blocked ? 1 : -1;
        RebakeRegion(regionId);
        _regionRevisions[regionId]++;
        Revision++;
        return true;
    }

    /// <summary>Copies the overlay in region, level, row and column order. Obstacles belong in the navigation snapshot.</summary>
    public NavigationObstacle[] CaptureObstacles()
    {
        var obstacles = new NavigationObstacle[ObstacleCount];
        var count = 0;
        for (var region = 0; region < RegionCount; region++)
        {
            var blocked = Blocked(region);
            for (var index = 0; index < HeightfieldLayout.CellCount; index++)
            {
                if ((blocked[index >> 6] & 1ul << index) != 0)
                    obstacles[count++] = new NavigationObstacle(region, HeightfieldLayout.Cell(index));
            }
        }

        return obstacles;
    }

    /// <summary>Replaces the overlay and re-bakes only the regions whose overlay changed. Restore obstacles before agents.</summary>
    public void RestoreObstacles(ReadOnlySpan<NavigationObstacle> obstacles)
    {
        var next = new ulong[_blocked.Length];
        var count = 0;
        foreach (var (region, cell) in obstacles)
        {
            Grid.ValidateRegion(region);
            if (!HeightfieldLayout.InRange(cell))
                throw new ArgumentException($"Navigation obstacle {cell} is outside its tile.", nameof(obstacles));
            var mask = next.AsSpan(region * HeightfieldLayout.MaskWords, HeightfieldLayout.MaskWords);
            if (!HeightfieldLayout.IsSet(mask, HeightfieldLayout.Index(cell)))
                count++;
            HeightfieldLayout.Set(mask, HeightfieldLayout.Index(cell), true);
        }

        var changed = new List<int>();
        for (var region = 0; region < RegionCount; region++)
        {
            var range = new Range(region * HeightfieldLayout.MaskWords, (region + 1) * HeightfieldLayout.MaskWords);
            if (next.AsSpan(range).SequenceEqual(_blocked.AsSpan(range)))
                continue;
            next.AsSpan(range).CopyTo(_blocked.AsSpan(range));
            changed.Add(region);
            _regionRevisions[region]++;
        }

        ObstacleCount = count;
        if (changed.Count == 0)
            return;
        // A crossing edge depends on the overlays of both regions, so re-bake after every overlay is copied.
        foreach (var region in changed)
            RebakeRegion(region);
        Revision++;
    }

    /// <summary>Finds a shortest node route, or <see langword="null"/> when the goal is unreachable.</summary>
    public int[]? FindRoute(int from, int to)
    {
        ValidateNode(from);
        ValidateNode(to);
        _routes.Reset();
        _routes.AddStart(from);
        return _routes.Find(to, _edgeCosts, out _);
    }

    /// <summary>
    /// Returns the cost of a cheapest path inside a region from a cell to a cell over the base layout and the
    /// given overlay, or -1. The start cell stays open even when the overlay blocks it, so an agent standing on a
    /// new obstacle can step off. The optional path receives every cell from start to goal inclusive, and the optional
    /// costs the cost to reach each of them.
    /// </summary>
    internal int FindLegPath(int regionId, NavigationCell start, NavigationCell goal, ReadOnlySpan<ulong> blocked,
        List<NavigationCell>? path, List<int>? costs = null)
    {
        Span<ulong> effective = stackalloc ulong[HeightfieldLayout.MaskWords];
        HeightfieldLayout.CombineKeepingStart(BaseLayout(regionId), blocked, start, effective);
        return HeightfieldSearch.FindPath(effective, BaseHeights(regionId), start, goal, Scratch, path, costs);
    }

    /// <summary>
    /// Finds a cheapest route from a cell inside a region, such as an agent stopped between nodes, to a goal node.
    /// Every node of the region is a candidate first node at its path cost from the cell, with the start cell kept
    /// open. Returns <see langword="null"/> when no route reaches the goal.
    /// </summary>
    internal int[]? FindRouteFrom(int regionId, NavigationCell cell, int to, out int leadIn)
    {
        ValidateNode(to);
        Span<ulong> effective = stackalloc ulong[HeightfieldLayout.MaskWords];
        HeightfieldLayout.CombineKeepingStart(BaseLayout(regionId), Blocked(regionId), cell, effective);
        HeightfieldSearch.Distances(effective, BaseHeights(regionId), cell, _distances, Scratch);

        _routes.Reset();
        for (var node = _regionStarts[regionId]; node < _regionStarts[regionId + 1]; node++)
        {
            var nodeCell = _nodes[node].Cell;
            var distance = _distances[HeightfieldLayout.Index(nodeCell)];
            if (distance < 0)
                continue;
            _routes.AddStart(node, distance);
        }

        return _routes.Find(to, _edgeCosts, out leadIn);
    }

    /// <summary>Checks that a streamed tile belongs to the region and matches the baked base layout.</summary>
    public void ValidateTile(NavigationTile tile, int regionId)
    {
        ArgumentNullException.ThrowIfNull(tile);
        ObjectDisposedException.ThrowIf(tile.IsDisposed, tile);
        if (tile.RegionId != regionId)
            throw new ArgumentException($"The navigation tile belongs to region {tile.RegionId}, not {regionId}.", nameof(tile));
        if (tile.Checksum != _checksums[regionId])
            throw new InvalidOperationException($"The navigation tile for region {regionId} does not match the baked graph.");
        if (tile.LayoutKind != LayoutKind)
            throw new InvalidOperationException($"The navigation tile for region {regionId} has layout kind {tile.LayoutKind}, not {LayoutKind}.");
    }

    internal void ValidateNode(int node)
    {
        if ((uint)node >= (uint)_nodes.Length)
            throw new ArgumentOutOfRangeException(nameof(node));
    }

    /// <summary>The baked walkable surface mask of a region, without obstacles, indexed by <see cref="HeightfieldLayout.Index(int, int, int)"/>.</summary>
    public ReadOnlySpan<ulong> BaseLayout(int regionId) =>
        _baseLayouts.AsSpan(regionId * HeightfieldLayout.MaskWords, HeightfieldLayout.MaskWords);

    /// <summary>The baked height of every surface of a region, in <see cref="HeightfieldLayout.HeightUnit"/> cells, indexed like <see cref="BaseLayout"/>.</summary>
    public ReadOnlySpan<byte> BaseHeights(int regionId) =>
        _baseHeights.AsSpan(regionId * HeightfieldLayout.CellCount, HeightfieldLayout.CellCount);

    /// <summary>
    /// Recomputes every intra-region cost of a region from its base layout and overlay, and the crossing
    /// edges of its portals. Costs of other regions' intra-region edges never change.
    /// </summary>
    private void RebakeRegion(int region)
    {
        Span<ulong> effective = stackalloc ulong[HeightfieldLayout.MaskWords];
        HeightfieldLayout.Combine(BaseLayout(region), Blocked(region), effective);
        var start = _regionStarts[region];
        var end = _regionStarts[region + 1];
        for (var node = start; node < end; node++)
        {
            HeightfieldSearch.Distances(effective, BaseHeights(region), _nodes[node].Cell, _distances, Scratch);
            var slot = _edgeStarts[node];
            for (var other = start; other < end; other++)
            {
                if (other == node)
                    continue;
                _edgeCosts[slot++] = _distances[HeightfieldLayout.Index(_nodes[other].Cell)];
            }

            var partner = _partners[node];
            if (partner < 0)
                continue;
            var (partnerRegion, partnerCell) = _nodes[partner];
            var open = HeightfieldSearch.IsWalkable(effective, _nodes[node].Cell) && !IsBlocked(partnerRegion, partnerCell);
            var cost = open
                ? HeightfieldSearch.StepCost(BaseHeights(region)[HeightfieldLayout.Index(_nodes[node].Cell)],
                    BaseHeights(partnerRegion)[HeightfieldLayout.Index(partnerCell)])
                : Unreachable;
            _edgeCosts[slot] = cost;
            _edgeCosts[FindEdgeSlot(partner, node)] = cost;
        }
    }

}
