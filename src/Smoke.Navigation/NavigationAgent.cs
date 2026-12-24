using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Navigation;

/// <summary>
/// Canonical route progress, independent of navigation tile residency. <see cref="LegCosts"/> holds the cost
/// of each route leg when it was planned, so a restored agent detects the same obstacle changes as the original.
/// </summary>
/// <remarks>
/// <see cref="Progress"/> is measured in cost units, one per tick, so a move that climbs or descends takes
/// <c>1 + |Δh|</c> ticks. <see cref="Anchor"/> is set when an obstacle change interrupted the current leg: the leg then
/// starts at the anchor surface, where the agent stood, instead of at node <c>Route[Leg]</c>, and its cost is measured
/// from the anchor. An anchored agent with no further leg is stopped at the anchor. Route nodes and the anchor include
/// the surface level, so the state locates the agent in three dimensions.
/// </remarks>
public sealed record NavigationAgentState(int Id, int Goal, int[] Route, int[] LegCosts, int Leg, int Progress,
    NavigationCell? Anchor = null);

/// <summary>Where a <see cref="NavigationAgent"/> stands in its route.</summary>
public enum NavigationAgentStatus
{
    /// <summary>The agent has legs left to walk.</summary>
    Moving,

    /// <summary>The agent finished its route at its goal.</summary>
    Arrived,

    /// <summary>No route reaches the goal. The agent stops at the end of its route and retries after each obstacle change.</summary>
    Unreachable,
}

/// <summary>An agent walking a baked route one cost unit per tick, so at most one neighboring surface per tick.</summary>
/// <remarks>
/// <para>
/// The route, its planned leg costs, the current leg, progress along it and an optional anchor are canonical.
/// A detailed cell exists only while the region's tile is resident, and is derived from the same layout and
/// overlay the leg cost was baked from: it is the last surface of the leg's path whose cost from the leg start does
/// not exceed the progress. A climbing agent therefore stays on its surface until the move's full cost has elapsed.
/// </para>
/// <para>
/// Obstacle changes take effect at <see cref="Refresh"/>, which <see cref="Advance"/> calls first. The agent never
/// jumps: when the overlay of its region changed while it is mid-leg, it first anchors the leg at the surface where it
/// stands, resolved from the baked base layout and the overlay its leg was walked under, which the agent keeps
/// (64 bytes). The anchored leg continues from that surface and restarts a move it had partly climbed. Then, when a
/// remaining leg's cost differs from its planned cost, or the goal was unreachable, the agent replans
/// deterministically: at a node it replans from that node; mid-leg on an unchanged leg it finishes the leg and
/// replans from the leg's end; at an anchor it replans from the anchor surface, entering the graph at the region node
/// with the cheapest total route. A boundary crossing is a single move that may climb; when its cost changes, the agent
/// restarts it at its start node, where it stands, and replans from there. Without a route it reports
/// <see cref="NavigationAgentStatus.Unreachable"/> and waits where it stands.
/// </para>
/// </remarks>
public sealed class NavigationAgent
{
    private readonly TiledNavigation _navigation;
    private readonly ulong[] _legOverlay = new ulong[HeightfieldLayout.MaskWords];
    private int[] _route;
    private int[] _legCosts;
    private int[] _legSlots;
    private NavigationCell? _anchor;
    private long _seenRevision;
    private int _legRegion = -1;
    private int _legRegionRevision;
    private int _plan;
    private List<NavigationCell>? _legPath;
    private List<int>? _legPathCosts;
    private NavigationTile? _legTile;
    private (int Plan, int Leg, int RegionRevision) _legPathKey = (-1, -1, -1);

    /// <summary>Plans a route. An unreachable goal is reported through <see cref="Status"/>.</summary>
    public NavigationAgent(TiledNavigation navigation, int id, int fromNode, int toNode)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        navigation.ValidateNode(toNode);
        _navigation = navigation;
        Id = id;
        Goal = toNode;
        var route = navigation.FindRoute(fromNode, toNode) ?? [fromNode];
        (_route, _legCosts, _legSlots) = Describe(navigation, route);
        _seenRevision = navigation.Revision;
        KeepLegOverlay();
    }

    private NavigationAgent(TiledNavigation navigation, int id, int goal, int[] route, int[] legCosts, int[] legSlots,
        int leg, int progress, NavigationCell? anchor)
    {
        _navigation = navigation;
        Id = id;
        Goal = goal;
        _route = route;
        _legCosts = legCosts;
        _legSlots = legSlots;
        Leg = leg;
        Progress = progress;
        _anchor = anchor;
        // Compare planned costs with the current graph at the first refresh.
        _seenRevision = -1;
    }

    /// <summary>The caller's identifier of the agent, kept in its captured state.</summary>
    public int Id { get; }

    /// <summary>The goal node.</summary>
    public int Goal { get; private set; }

    /// <summary>The nodes of the planned route, from the start or the last replan.</summary>
    public ReadOnlySpan<int> Route => _route;

    /// <summary>The index in <see cref="Route"/> of the node the current leg starts from.</summary>
    public int Leg { get; private set; }

    /// <summary>The cost units spent on the current leg.</summary>
    public int Progress { get; private set; }

    /// <summary>The surface the current leg starts from when an obstacle change interrupted it, else <see langword="null"/>.</summary>
    public NavigationCell? Anchor => _anchor;

    /// <summary>The planned cost of the current route from its first node, or from the anchor.</summary>
    public int TotalCost
    {
        get
        {
            var total = 0;
            foreach (var cost in _legCosts)
                total += cost;
            return total;
        }
    }

    /// <summary>The planned cost of the current leg.</summary>
    public int LegCost => Leg < _legCosts.Length ? _legCosts[Leg] : 0;

    /// <summary>Whether the agent is walking, has arrived or has no route to its goal.</summary>
    public NavigationAgentStatus Status => _route[^1] != Goal || _anchor is not null && Leg == _route.Length - 1
        ? NavigationAgentStatus.Unreachable
        : Leg == _route.Length - 1 ? NavigationAgentStatus.Arrived : NavigationAgentStatus.Moving;

    /// <summary>Whether the agent reached its goal.</summary>
    public bool HasArrived => Status == NavigationAgentStatus.Arrived;

    /// <summary>The region that contains the agent's current surface. A crossing agent stays in the region it leaves until the move completes.</summary>
    public int RegionId => _navigation.GetNode(_route[Leg]).RegionId;

    /// <summary>Counts route searches made after navigation or goal changes.</summary>
    public int Replans { get; private set; }

    /// <summary>Counts legs anchored where the agent stood because an obstacle change touched its region mid-leg.</summary>
    public int Anchors { get; private set; }

    /// <summary>Counts leg path searches made to resolve detailed cells.</summary>
    internal int LegPathsResolved { get; private set; }

    /// <summary>Restores canonical progress after validating it against the baked graph structure.</summary>
    /// <remarks>
    /// Restore the navigation's obstacles first. Planned costs that differ from the current graph trigger a replan at
    /// the next refresh. Validation only reads the baked structure, so a shared bake may validate on several threads.
    /// </remarks>
    public static NavigationAgent Restore(TiledNavigation navigation, NavigationAgentState state)
    {
        var (route, legCosts, slots) = ValidateState(navigation, state);
        var agent = new NavigationAgent(navigation, state.Id, state.Goal, route, legCosts, slots, state.Leg, state.Progress,
            state.Anchor);
        // A captured state has no pending overlay change in its own region, so its leg was walked under the current overlay.
        agent.KeepLegOverlay();
        return agent;
    }

    /// <summary>Checks a state against the baked graph structure without restoring an agent.</summary>
    /// <exception cref="ArgumentException">The state has invalid progress or a route outside the baked graph.</exception>
    public static void Validate(TiledNavigation navigation, NavigationAgentState state) => ValidateState(navigation, state);

    /// <summary>Checks a state against the baked graph structure and returns copies of its arrays.</summary>
    internal static (int[] Route, int[] LegCosts, int[] Slots) ValidateState(TiledNavigation navigation, NavigationAgentState state)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        ArgumentNullException.ThrowIfNull(state);
        var route = state.Route ?? throw new ArgumentException("The navigation state has no route.", nameof(state));
        var legCosts = state.LegCosts ?? throw new ArgumentException("The navigation state has no leg costs.", nameof(state));
        if (route.Length == 0 || legCosts.Length != route.Length - 1 || (uint)state.Leg >= (uint)route.Length || state.Progress < 0 ||
            (uint)state.Goal >= (uint)navigation.NodeCount)
        {
            throw new ArgumentException("The navigation state has invalid progress.", nameof(state));
        }

        var slots = new int[legCosts.Length];
        for (var index = 0; index < route.Length; index++)
        {
            if ((uint)route[index] >= (uint)navigation.NodeCount)
                throw new ArgumentException("The navigation state has a route outside the baked graph.", nameof(state));
            if (index == 0)
                continue;

            var leg = index - 1;
            var anchored = state.Anchor is not null && leg == state.Leg;
            slots[leg] = anchored ? -1 : navigation.FindEdgeSlot(route[leg], route[index]);
            if (legCosts[leg] <= 0 || !anchored && slots[leg] < 0 ||
                anchored && navigation.GetNode(route[leg]).RegionId != navigation.GetNode(route[index]).RegionId)
            {
                throw new ArgumentException("The navigation state has a route outside the baked graph.", nameof(state));
            }
        }

        if (state.Anchor is { } anchor &&
            !HeightfieldSearch.IsWalkable(navigation.BaseLayout(navigation.GetNode(route[state.Leg]).RegionId), anchor))
        {
            throw new ArgumentException("The navigation state has an anchor outside its region's walkable cells.", nameof(state));
        }

        var legCost = state.Leg < legCosts.Length ? legCosts[state.Leg] : 0;
        if (state.Progress >= Math.Max(legCost, 1))
            throw new ArgumentException("The navigation state has invalid progress.", nameof(state));

        return ((int[])route.Clone(), (int[])legCosts.Clone(), slots);
    }

    /// <summary>
    /// Copies the canonical state. When an overlay change in the agent's region is still pending and the agent is
    /// mid-leg, the copy is already anchored where the agent stands, exactly as its next refresh would anchor it.
    /// </summary>
    public NavigationAgentState Capture()
    {
        var legCosts = (int[])_legCosts.Clone();
        if (NeedsAnchor())
        {
            var (cell, reached, _) = ResolveCanonicalCell(_legOverlay);
            legCosts[Leg] -= reached;
            return new(Id, Goal, (int[])_route.Clone(), legCosts, Leg, 0, cell);
        }

        return new(Id, Goal, (int[])_route.Clone(), legCosts, Leg, Progress, _anchor);
    }

    /// <summary>Applies obstacle changes, then advances one cost unit along the route. Arrival is final.</summary>
    public void Advance()
    {
        Refresh();
        if (Leg == _route.Length - 1)
            return;

        Progress++;
        if (Progress == _legCosts[Leg])
        {
            Leg++;
            Progress = 0;
            _anchor = null;
            KeepLegOverlay();
        }
    }

    /// <summary>
    /// Anchors an interrupted leg, then replans when an obstacle change altered a remaining leg or may have
    /// opened a route to an unreachable goal.
    /// </summary>
    public void Refresh()
    {
        if (_seenRevision == _navigation.Revision)
            return;
        _seenRevision = _navigation.Revision;
        if (Status == NavigationAgentStatus.Arrived)
            return;

        if (NeedsAnchor())
        {
            var (cell, reached, _) = ResolveCanonicalCell(_legOverlay);
            _legCosts[Leg] -= reached;
            _legSlots[Leg] = -1;
            Progress = 0;
            _anchor = cell;
            _plan++;
            Anchors++;
        }

        KeepLegOverlay();
        var changed = Status == NavigationAgentStatus.Unreachable;
        for (var leg = Leg; !changed && leg < _legSlots.Length; leg++)
            changed = CurrentLegCost(leg) != _legCosts[leg];
        if (!changed)
            return;

        Replans++;
        _plan++;
        if (Progress > 0 && IsCrossingLeg(Leg) && CurrentLegCost(Leg) != _legCosts[Leg])
        {
            // The crossing move changed while the agent climbs it: it still stands on the leg's start node.
            Progress = 0;
        }

        if (Progress > 0)
        {
            // Mid-leg on an unchanged leg: finish it, then follow a route planned from its end.
            var plan = _navigation.FindRoute(_route[Leg + 1], Goal) ?? [_route[Leg + 1]];
            var (route, costs, slots) = Describe(_navigation, plan, prefix: 1);
            route[0] = _route[Leg];
            costs[0] = _legCosts[Leg];
            slots[0] = _legSlots[Leg];
            (_route, _legCosts, _legSlots) = (route, costs, slots);
        }
        else if (_anchor is { } anchor)
        {
            PlanFromAnchor(anchor);
        }
        else
        {
            var plan = _navigation.FindRoute(_route[Leg], Goal) ?? [_route[Leg]];
            (_route, _legCosts, _legSlots) = Describe(_navigation, plan);
        }

        Leg = 0;
    }

    /// <summary>Finds the occupied surface from the baked layout, without loading a tile.</summary>
    public NavigationCell GetCanonicalCell() => Progress == 0 || IsCrossingLeg(Leg)
        ? LegStart
        : ResolveCanonicalCell(_legOverlay).Cell;

    /// <summary>The occupied cell and the next cell on the canonical route, without borrowing a streamed tile.</summary>
    public (NavigationCell Cell, Vector2 Facing) GetSightPose()
    {
        if (Leg + 1 == _route.Length)
            return (LegStart, Vector2.Zero);
        if (IsCrossingLeg(Leg))
        {
            var (x, y) = _navigation.Grid.GetCoordinates(RegionId);
            var (nextX, nextY) = _navigation.Grid.GetCoordinates(_navigation.GetNode(_route[Leg + 1]).RegionId);
            return (LegStart, new Vector2(nextX - x, nextY - y));
        }

        var (cell, _, next) = ResolveCanonicalCell(_legOverlay);
        return (cell, new Vector2(next.X - cell.X, next.Y - cell.Y));
    }

    /// <summary>Changes the goal and starts the new route at the occupied surface without moving this tick.</summary>
    public void Retarget(int goal, NavigationCell current)
    {
        if (goal == Goal)
            return;
        _navigation.ValidateNode(goal);
        Goal = goal;
        _anchor = current;
        PlanFromAnchor(current);
        Leg = 0;
        Progress = 0;
        _plan++;
        Replans++;
        KeepLegOverlay();
    }

    private void PlanFromAnchor(NavigationCell anchor)
    {
        var plan = _navigation.FindRouteFrom(RegionId, anchor, Goal, out var leadIn);
        if (plan is null)
        {
            // Keep a node from this region so a waiting agent remains at its current anchor.
            (_route, _legCosts, _legSlots) = ([_route[Leg]], [], []);
        }
        else if (leadIn == 0)
        {
            _anchor = null;
            (_route, _legCosts, _legSlots) = Describe(_navigation, plan);
        }
        else
        {
            // Repeat the first node so the lead-in can run from the anchor to that node.
            var (route, costs, slots) = Describe(_navigation, plan, prefix: 1);
            route[0] = plan[0];
            costs[0] = leadIn;
            slots[0] = -1;
            (_route, _legCosts, _legSlots) = (route, costs, slots);
        }
    }

    /// <summary>
    /// Resolves the current surface from the resident tile of <see cref="RegionId"/> and the navigation's
    /// obstacle overlay. Passing a different tile lease, or an overlay change in the region, recomputes the
    /// leg path, which must reproduce the planned leg cost.
    /// </summary>
    public NavigationCell GetDetailedCell(NavigationTile tile)
    {
        _navigation.ValidateTile(tile, RegionId);
        if (_seenRevision != _navigation.Revision)
            throw new InvalidOperationException("Refresh the navigation agent after obstacle changes before resolving its detailed cell.");
        var start = LegStart;
        // A crossing leg is one move, so the agent stands on its start until the move completes.
        if (Progress == 0 || IsCrossingLeg(Leg))
            return start;

        var key = (_plan, Leg, _navigation.GetRegionRevision(RegionId));
        if (_legPathKey != key || !ReferenceEquals(_legTile, tile))
        {
            var to = _navigation.GetNode(_route[Leg + 1]);
            // Agents that stay in abstract regions never allocate a detailed path.
            _legPath ??= new List<NavigationCell>(HeightfieldLayout.ColumnCount);
            _legPathCosts ??= new List<int>(HeightfieldLayout.ColumnCount);
            var cost = tile.FindLegPath(start, to.Cell, _navigation.Blocked(RegionId), _navigation.Scratch, _legPath, _legPathCosts);
            if (cost != _legCosts[Leg])
                throw new InvalidOperationException($"The navigation tile for region {RegionId} does not reproduce the planned leg cost.");
            _legPathKey = key;
            _legTile = tile;
            LegPathsResolved++;
        }

        return _legPath![ReachedIndex(_legPathCosts!, Progress)];
    }

    /// <summary>
    /// The world position of the current surface, in world cell units with Y up, from the resident tile of
    /// <see cref="RegionId"/>. See <see cref="NavigationTile.GetWorldPosition"/> for the frame.
    /// </summary>
    public Vector3 GetDetailedPosition(NavigationTile tile) => tile.GetWorldPosition(_navigation.Grid, GetDetailedCell(tile));

    private NavigationCell LegStart => _anchor ?? _navigation.GetNode(_route[Leg]).Cell;

    private bool IsCrossingLeg(int leg) =>
        leg + 1 < _route.Length && _navigation.GetNode(_route[leg]).RegionId != _navigation.GetNode(_route[leg + 1]).RegionId;

    /// <summary>The index of the last path surface whose cost from the leg start does not exceed the progress.</summary>
    private static int ReachedIndex(List<int> costs, int progress)
    {
        var index = CollectionsMarshal.AsSpan(costs).BinarySearch(progress);
        return index >= 0 ? index : ~index - 1;
    }

    /// <summary>
    /// Whether an overlay change in the agent's region interrupted it mid-leg since the leg overlay was kept. Crossing
    /// legs have no interior surface to anchor at; their cost change is handled by <see cref="Refresh"/>.
    /// </summary>
    private bool NeedsAnchor() => Progress > 0 && !IsCrossingLeg(Leg) && _navigation.GetRegionRevision(RegionId) != _legRegionRevision;

    /// <summary>Remembers the overlay that the current leg is walked under, so an interrupted leg resolves where the agent stood.</summary>
    private void KeepLegOverlay()
    {
        var region = RegionId;
        if (_legRegion == region && _legRegionRevision == _navigation.GetRegionRevision(region))
            return;
        _navigation.Blocked(region).CopyTo(_legOverlay);
        _legRegion = region;
        _legRegionRevision = _navigation.GetRegionRevision(region);
    }

    /// <summary>
    /// Resolves the current surface and the leg cost spent reaching it from the baked base layout and an overlay,
    /// without a tile.
    /// </summary>
    private (NavigationCell Cell, int Reached, NavigationCell Next) ResolveCanonicalCell(ReadOnlySpan<ulong> overlay)
    {
        var path = _navigation.Scratch.Path;
        var costs = _navigation.Scratch.PathCosts;
        var cost = _navigation.FindLegPath(RegionId, LegStart, _navigation.GetNode(_route[Leg + 1]).Cell, overlay, path, costs);
        if (cost != _legCosts[Leg])
            throw new InvalidOperationException($"The baked layout of region {RegionId} does not reproduce the planned leg cost.");
        var index = ReachedIndex(costs, Progress);
        return (path[index], costs[index], path[Math.Min(index + 1, path.Count - 1)]);
    }

    private int CurrentLegCost(int leg)
    {
        if (leg != Leg || _anchor is not { } anchor)
            return _navigation.GetEdgeCostAt(_legSlots[leg]);
        return _navigation.FindLegPath(RegionId, anchor, _navigation.GetNode(_route[leg + 1]).Cell, _navigation.Blocked(RegionId), path: null);
    }

    private static (int[] Route, int[] Costs, int[] Slots) Describe(TiledNavigation navigation, int[] route, int prefix = 0)
    {
        var nodes = prefix == 0 ? route : new int[route.Length + prefix];
        if (prefix != 0)
            route.CopyTo(nodes, prefix);
        var costs = new int[nodes.Length - 1];
        var slots = new int[nodes.Length - 1];
        for (var leg = prefix; leg < costs.Length; leg++)
        {
            slots[leg] = navigation.FindEdgeSlot(nodes[leg], nodes[leg + 1]);
            costs[leg] = navigation.GetEdgeCostAt(slots[leg]);
        }

        return (nodes, costs, slots);
    }
}
