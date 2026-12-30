using System.Numerics;

namespace Smoke.Navigation;

/// <summary>Stable identifier for a registered contextual traversal link.</summary>
public readonly record struct ContextualLinkId(int Value)
{
    public static ContextualLinkId Invalid => default;
    public bool IsValid => Value > 0;
}

/// <summary>Distinguishes ordinary walkable segments from segments requiring a consumer-implemented traversal action.</summary>
public enum TraversalSegmentKind : byte
{
    Walk = 0,
    ContextualAction = 1
}

/// <summary>Outcome of a contextual route planning request.</summary>
public enum ContextualRouteStatus : byte
{
    Found = 0,
    Unreachable = 1,
    ReplanBudgetExhausted = 2
}

/// <summary>Reason why a previously planned contextual route is no longer valid.</summary>
public enum ContextualPlanInvalidationReason : byte
{
    None = 0,
    LinkRemoved = 1,
    LinkUnavailable = 2,
    TileUnloaded = 3,
    AgentIncompatible = 4,
    NavMeshDisconnected = 5
}

/// <summary>
/// Directional off-mesh/contextual connection with consumer-supplied cost, availability, required capabilities,
/// opaque action tag, and optional tile ownership. Action execution stays outside <c>Smoke.Navigation</c>.
/// </summary>
public readonly record struct ContextualTraversalLink(
    ContextualLinkId Id,
    Vector3 Start,
    Vector3 End,
    bool Bidirectional,
    float TraversalCost,
    ulong RequiredCapabilities,
    int ActionTag,
    int TileKey = 0,
    bool IsAvailable = true);

/// <summary>Single leg of a planned contextual route.</summary>
public readonly record struct TraversalRouteSegment(
    TraversalSegmentKind Kind,
    Vector3 Start,
    Vector3 End,
    ContextualLinkId LinkId,
    int ActionTag,
    float Cost);

/// <summary>Planned route consisting of walk and contextual action segments with topology version tracking.</summary>
public sealed class ContextualRoutePlan
{
    public ContextualRoutePlan(
        ContextualRouteStatus status,
        ulong topologyVersion,
        TraversalRouteSegment[] segments,
        float totalCost)
    {
        Status = status;
        TopologyVersion = topologyVersion;
        Segments = segments;
        TotalCost = totalCost;
    }

    public ContextualRouteStatus Status { get; }
    public ulong TopologyVersion { get; }
    public TraversalRouteSegment[] Segments { get; }
    public float TotalCost { get; }
    public bool IsValid => Status == ContextualRouteStatus.Found && Segments.Length > 0;
}

/// <summary>
/// Caps consecutive replans within a caller-controlled window to prevent unbounded replanning loops.
/// </summary>
public struct ContextualReplanBudget
{
    private readonly int _maxReplans;
    private int _usedReplans;

    public ContextualReplanBudget(int maxReplans)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxReplans);
        _maxReplans = maxReplans;
        _usedReplans = 0;
    }

    public int MaxReplans => _maxReplans;
    public int UsedReplans => _usedReplans;
    public int RemainingReplans => Math.Max(0, _maxReplans - _usedReplans);

    public bool TryConsume()
    {
        if (_usedReplans >= _maxReplans)
            return false;

        _usedReplans++;
        return true;
    }

    public void Reset() => _usedReplans = 0;
}

/// <summary>
/// Pure-navigation contextual route planner that combines walkable <see cref="NavMeshQuery"/> segments
/// with directional, capability-gated <see cref="ContextualTraversalLink"/> connections.
/// Gameplay actions, reservations, and state machines stay in the consumer.
/// </summary>
public sealed class ContextualTraversalPlanner
{
    private struct LinkRecord
    {
        public ContextualTraversalLink Link;
        public bool Active;
        public bool TileLoaded;
    }

    private readonly List<LinkRecord> _links = [];
    private readonly Dictionary<int, int> _idToIndex = [];
    private readonly HashSet<int> _unloadedTiles = [];
    private readonly Vector3[] _walkScratch = new Vector3[64];
    private int _nextLinkId = 1;

    public ulong TopologyVersion { get; private set; } = 1;
    public int ActiveLinkCount { get; private set; }
    public int TotalQueriesIssued { get; private set; }

    public ContextualLinkId AddLink(
        Vector3 start,
        Vector3 end,
        bool bidirectional,
        float traversalCost,
        ulong requiredCapabilities = 0,
        int actionTag = 0,
        int tileKey = 0,
        bool isAvailable = true)
    {
        if (!float.IsFinite(traversalCost) || traversalCost <= 0f)
            throw new ArgumentOutOfRangeException(nameof(traversalCost), "Traversal cost must be finite and positive.");

        var id = new ContextualLinkId(_nextLinkId++);
        var link = new ContextualTraversalLink(
            id, start, end, bidirectional, traversalCost, requiredCapabilities, actionTag, tileKey, isAvailable);
        var record = new LinkRecord
        {
            Link = link,
            Active = true,
            TileLoaded = !_unloadedTiles.Contains(tileKey)
        };

        _idToIndex[id.Value] = _links.Count;
        _links.Add(record);
        ActiveLinkCount++;
        TopologyVersion++;
        return id;
    }

    public bool RemoveLink(ContextualLinkId id)
    {
        if (!id.IsValid || !_idToIndex.Remove(id.Value, out var index))
            return false;

        var record = _links[index];
        record.Active = false;
        _links[index] = record;
        ActiveLinkCount--;
        TopologyVersion++;
        return true;
    }

    public bool SetLinkAvailability(ContextualLinkId id, bool isAvailable)
    {
        if (!id.IsValid || !_idToIndex.TryGetValue(id.Value, out var index))
            return false;

        var record = _links[index];
        if (!record.Active)
            return false;

        if (record.Link.IsAvailable != isAvailable)
        {
            record.Link = record.Link with { IsAvailable = isAvailable };
            _links[index] = record;
            TopologyVersion++;
        }

        return true;
    }

    public bool SetLinkCost(ContextualLinkId id, float traversalCost)
    {
        if (!float.IsFinite(traversalCost) || traversalCost <= 0f)
            throw new ArgumentOutOfRangeException(nameof(traversalCost), "Traversal cost must be finite and positive.");
        if (!id.IsValid || !_idToIndex.TryGetValue(id.Value, out var index))
            return false;

        var record = _links[index];
        if (!record.Active)
            return false;

        record.Link = record.Link with { TraversalCost = traversalCost };
        _links[index] = record;
        TopologyVersion++;
        return true;
    }

    /// <summary>Marks a streamed tile as unloaded, invalidating all links owned by <paramref name="tileKey"/>.</summary>
    public void NotifyTileUnloaded(int tileKey)
    {
        if (!_unloadedTiles.Add(tileKey))
            return;

        for (var i = 0; i < _links.Count; i++)
        {
            var rec = _links[i];
            if (rec.Active && rec.Link.TileKey == tileKey)
            {
                rec.TileLoaded = false;
                _links[i] = rec;
            }
        }

        TopologyVersion++;
    }

    /// <summary>Marks a previously unloaded tile as loaded again, restoring its links.</summary>
    public void NotifyTileLoaded(int tileKey)
    {
        if (!_unloadedTiles.Remove(tileKey))
            return;

        for (var i = 0; i < _links.Count; i++)
        {
            var rec = _links[i];
            if (rec.Active && rec.Link.TileKey == tileKey)
            {
                rec.TileLoaded = true;
                _links[i] = rec;
            }
        }

        TopologyVersion++;
    }

    /// <summary>
    /// Plans a shortest route from <paramref name="start"/> to <paramref name="goal"/> using
    /// <paramref name="navQuery"/> for walkable legs and registered directional links for contextual actions.
    /// </summary>
    public ContextualRoutePlan PlanRoute(
        NavMeshQuery navQuery,
        Vector3 start,
        Vector3 goal,
        Vector3 queryHalfExtents,
        ulong agentCapabilities,
        ref ContextualReplanBudget replanBudget,
        Func<ContextualTraversalLink, float>? evaluateDynamicCost = null,
        in NavMeshFilterConfig? filter = null)
    {
        ArgumentNullException.ThrowIfNull(navQuery);
        var localFilter = filter;
        return PlanRouteCore(
            start,
            goal,
            agentCapabilities,
            ref replanBudget,
            evaluateDynamicCost,
            (from, to) => MeasureNavMeshWalk(navQuery, from, to, queryHalfExtents, in localFilter));
    }

    /// <summary>
    /// Plans a shortest route using a caller-supplied walkable leg evaluator (returns negative cost when
    /// two points are not directly walkable). Useful for deterministic synthetic/tiled tests.
    /// </summary>
    public ContextualRoutePlan PlanRoute(
        Vector3 start,
        Vector3 goal,
        ulong agentCapabilities,
        ref ContextualReplanBudget replanBudget,
        Func<Vector3, Vector3, float> measureWalkCost,
        Func<ContextualTraversalLink, float>? evaluateDynamicCost = null)
    {
        ArgumentNullException.ThrowIfNull(measureWalkCost);
        return PlanRouteCore(start, goal, agentCapabilities, ref replanBudget, evaluateDynamicCost, measureWalkCost);
    }

    /// <summary>Validates that every contextual link in <paramref name="plan"/> is still active, loaded, available, and compatible.</summary>
    public ContextualPlanInvalidationReason ValidatePlan(
        ContextualRoutePlan plan,
        ulong agentCapabilities,
        Func<ContextualTraversalLink, bool>? isDynamicallyAvailable = null,
        NavMeshQuery? navQuery = null,
        Vector3 queryHalfExtents = default,
        in NavMeshFilterConfig? filter = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!plan.IsValid)
            return ContextualPlanInvalidationReason.NavMeshDisconnected;

        for (var i = 0; i < plan.Segments.Length; i++)
        {
            var seg = plan.Segments[i];
            if (seg.Kind == TraversalSegmentKind.ContextualAction)
            {
                if (!seg.LinkId.IsValid || !_idToIndex.TryGetValue(seg.LinkId.Value, out var idx))
                    return ContextualPlanInvalidationReason.LinkRemoved;

                var rec = _links[idx];
                if (!rec.Active)
                    return ContextualPlanInvalidationReason.LinkRemoved;
                if (!rec.TileLoaded)
                    return ContextualPlanInvalidationReason.TileUnloaded;
                if (!rec.Link.IsAvailable)
                    return ContextualPlanInvalidationReason.LinkUnavailable;
                if ((agentCapabilities & rec.Link.RequiredCapabilities) != rec.Link.RequiredCapabilities)
                    return ContextualPlanInvalidationReason.AgentIncompatible;
                if (isDynamicallyAvailable is not null && !isDynamicallyAvailable(rec.Link))
                    return ContextualPlanInvalidationReason.LinkUnavailable;
            }
            else if (navQuery is not null)
            {
                var walkCost = MeasureNavMeshWalk(navQuery, seg.Start, seg.End, queryHalfExtents, in filter);
                if (walkCost < 0f)
                    return ContextualPlanInvalidationReason.NavMeshDisconnected;
            }
        }

        return ContextualPlanInvalidationReason.None;
    }

    private ContextualRoutePlan PlanRouteCore(
        Vector3 start,
        Vector3 goal,
        ulong agentCapabilities,
        ref ContextualReplanBudget replanBudget,
        Func<ContextualTraversalLink, float>? evaluateDynamicCost,
        Func<Vector3, Vector3, float> measureWalkCost)
    {
        if (!replanBudget.TryConsume())
        {
            return new ContextualRoutePlan(
                ContextualRouteStatus.ReplanBudgetExhausted,
                TopologyVersion,
                [],
                float.PositiveInfinity);
        }

        // Collect eligible directional links.
        // Nodes: 0 = Start, 1 = Goal, then for each eligible link i: 2 + 2*i = Entry, 2 + 2*i + 1 = Exit.
        var eligibleLinks = new List<(ContextualTraversalLink Link, Vector3 Entry, Vector3 Exit, float Cost)>();
        for (var i = 0; i < _links.Count; i++)
        {
            var rec = _links[i];
            if (!rec.Active || !rec.TileLoaded || !rec.Link.IsAvailable)
                continue;

            if ((agentCapabilities & rec.Link.RequiredCapabilities) != rec.Link.RequiredCapabilities)
                continue;

            var cost = evaluateDynamicCost is not null
                ? evaluateDynamicCost(rec.Link)
                : rec.Link.TraversalCost;
            if (!float.IsFinite(cost) || cost < 0f)
                continue;

            eligibleLinks.Add((rec.Link, rec.Link.Start, rec.Link.End, cost));
            if (rec.Link.Bidirectional)
                eligibleLinks.Add((rec.Link, rec.Link.End, rec.Link.Start, cost));
        }

        var nodeCount = 2 + eligibleLinks.Count * 2;
        var nodePos = new Vector3[nodeCount];
        nodePos[0] = start;
        nodePos[1] = goal;
        for (var i = 0; i < eligibleLinks.Count; i++)
        {
            nodePos[2 + i * 2] = eligibleLinks[i].Entry;
            nodePos[2 + i * 2 + 1] = eligibleLinks[i].Exit;
        }

        var dist = new float[nodeCount];
        var prev = new int[nodeCount];
        var prevEdgeLinkIdx = new int[nodeCount];
        var visited = new bool[nodeCount];
        Array.Fill(dist, float.PositiveInfinity);
        Array.Fill(prev, -1);
        Array.Fill(prevEdgeLinkIdx, -1);

        dist[0] = 0f;

        // Deterministic Dijkstra (ties broken by lowest node index).
        for (var step = 0; step < nodeCount; step++)
        {
            var u = -1;
            var best = float.PositiveInfinity;
            for (var n = 0; n < nodeCount; n++)
            {
                if (!visited[n] && dist[n] < best)
                {
                    best = dist[n];
                    u = n;
                }
            }

            if (u < 0 || u == 1)
                break;

            visited[u] = true;

            // If u is a link entry node (even >= 2), it transitions ONLY via its contextual link to u + 1.
            if (u >= 2 && (u & 1) == 0)
            {
                var linkIdx = (u - 2) / 2;
                var v = u + 1;
                var cand = dist[u] + eligibleLinks[linkIdx].Cost;
                if (cand < dist[v])
                {
                    dist[v] = cand;
                    prev[v] = u;
                    prevEdgeLinkIdx[v] = linkIdx;
                }
                continue;
            }

            // Otherwise u is Start (0) or a link Exit (odd >= 3): can walk to Goal (1) or any link Entry (even >= 2).
            var directGoalWalk = measureWalkCost(nodePos[u], nodePos[1]);
            TotalQueriesIssued++;
            if (float.IsFinite(directGoalWalk) && directGoalWalk >= 0f)
            {
                var cand = dist[u] + directGoalWalk;
                if (cand < dist[1])
                {
                    dist[1] = cand;
                    prev[1] = u;
                    prevEdgeLinkIdx[1] = -1;
                }
            }

            for (var i = 0; i < eligibleLinks.Count; i++)
            {
                var entryNode = 2 + i * 2;
                if (visited[entryNode])
                    continue;

                var walkCost = measureWalkCost(nodePos[u], nodePos[entryNode]);
                TotalQueriesIssued++;
                if (!float.IsFinite(walkCost) || walkCost < 0f)
                    continue;

                var cand = dist[u] + walkCost;
                if (cand < dist[entryNode])
                {
                    dist[entryNode] = cand;
                    prev[entryNode] = u;
                    prevEdgeLinkIdx[entryNode] = -1;
                }
            }
        }

        if (!float.IsFinite(dist[1]))
        {
            return new ContextualRoutePlan(
                ContextualRouteStatus.Unreachable,
                TopologyVersion,
                [],
                float.PositiveInfinity);
        }

        // Reconstruct segments from Goal (1) back to Start (0).
        var reversed = new List<TraversalRouteSegment>();
        var cur = 1;
        while (cur != 0)
        {
            var p = prev[cur];
            var linkIdx = prevEdgeLinkIdx[cur];
            var legCost = dist[cur] - dist[p];
            if (linkIdx >= 0)
            {
                var link = eligibleLinks[linkIdx].Link;
                reversed.Add(new TraversalRouteSegment(
                    TraversalSegmentKind.ContextualAction,
                    nodePos[p],
                    nodePos[cur],
                    link.Id,
                    link.ActionTag,
                    legCost));
            }
            else if (Vector3.DistanceSquared(nodePos[p], nodePos[cur]) > 1e-6f || reversed.Count == 0)
            {
                reversed.Add(new TraversalRouteSegment(
                    TraversalSegmentKind.Walk,
                    nodePos[p],
                    nodePos[cur],
                    ContextualLinkId.Invalid,
                    0,
                    legCost));
            }
            cur = p;
        }

        reversed.Reverse();
        return new ContextualRoutePlan(
            ContextualRouteStatus.Found,
            TopologyVersion,
            [.. reversed],
            dist[1]);
    }

    private float MeasureNavMeshWalk(
        NavMeshQuery navQuery,
        Vector3 from,
        Vector3 to,
        Vector3 halfExtents,
        in NavMeshFilterConfig? filter)
    {
        var result = navQuery.PlanPath(from, to, _walkScratch, halfExtents, in filter);
        if (!result.IsComplete || result.Count == 0)
            return -1f;

        var length = 0f;
        for (var i = 1; i < result.Count; i++)
            length += Vector3.Distance(_walkScratch[i - 1], _walkScratch[i]);
        return length;
    }
}
