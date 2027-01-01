using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using System.Numerics;

namespace Smoke.Navigation;

/// <summary>
/// Reusable, allocation-conscious 3D NavMesh query workspace wrapping <see cref="DtNavMeshQuery"/>
/// with pre-allocated scratch buffers for corridors, straight paths, filters, and deterministic RNG.
/// Intended for single-thread / per-simulation-owner usage.
/// </summary>
public sealed class NavMeshQuery
{
    public const float DefaultDetourMarginMeters = 48f;
    public const int DefaultMaxSearchNodes = 2048;

    private const int MaxCorridorPolys = 256;
    private const int MaxStraightPathPoints = 256;
    // How far a route may stray outside the box around its two ends. A goal that needs a longer detour gets a partial path.

    private readonly NavMeshWorld _world;
    private readonly PrewarmableNavMeshQuery _query;
    private readonly MutableQueryFilter _filter = new();
    private readonly long[] _corridorBuffer = new long[MaxCorridorPolys];
    private readonly DtStraightPath[] _straightPathBuffer = new DtStraightPath[MaxStraightPathPoints];
    private readonly XorShiftRand _rand = new();
    private float _detourMarginMeters = DefaultDetourMarginMeters;
    private int _maxSearchNodes = DefaultMaxSearchNodes;

    internal NavMeshQuery(NavMeshWorld world, int maxSearchNodes = DefaultMaxSearchNodes)
    {
        _world = world;
        _query = new PrewarmableNavMeshQuery(world.RawNavMesh);
        _maxSearchNodes = maxSearchNodes;
    }

    /// <summary>
    /// Extra horizontal margin around the start/end bounding box that tiled path searches may explore.
    /// Set to <see cref="float.PositiveInfinity"/> to disable spatial tile clipping.
    /// </summary>
    public float DetourMarginMeters
    {
        get => _detourMarginMeters;
        set
        {
            if (float.IsNaN(value) || value < 0f)
                throw new ArgumentOutOfRangeException(nameof(value), value, "Detour margin must be non-negative or positive infinity.");
            _detourMarginMeters = value;
        }
    }

    /// <summary>
    /// Maximum A* iterations expanded per path search (matching Unreal Engine's default 2048 budget).
    /// Set to <c>0</c> to run unbounded synchronous <c>FindPath</c>.
    /// </summary>
    public int MaxSearchNodes
    {
        get => _maxSearchNodes;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxSearchNodes = value;
        }
    }

    /// <summary>Nodes the last path search opened in the Detour node pool.</summary>
    public int LastVisitedNodes { get; private set; }

    /// <summary>Finds the nearest walkable surface point within <paramref name="halfExtents"/> of <paramref name="position"/>.</summary>
    public bool TryFindNearestPoint(
        Vector3 position,
        Vector3 halfExtents,
        out Vector3 nearestPoint,
        in NavMeshFilterConfig? filter = null)
    {
        nearestPoint = default;
        if (_world.IsEmpty)
            return false;

        ApplyFilter(in filter);
        var status = _query.FindNearestPoly(
            ToRcVec(position),
            ToRcVec(halfExtents),
            _filter,
            out var nearestRef,
            out var pt,
            out _);

        if (status.Failed() || nearestRef == 0)
            return false;

        nearestPoint = ToVector3(pt);
        return true;
    }

    /// <summary>
    /// Computes a straight-pulled 3D waypoint path from <paramref name="start"/> to <paramref name="end"/>
    /// into <paramref name="outWaypoints"/>, returning the number of points written.
    /// Partial paths clamp their final point onto the closest reachable polygon.
    /// </summary>
    public int FindPath(
        Vector3 start,
        Vector3 end,
        Span<Vector3> outWaypoints,
        Vector3 halfExtents,
        in NavMeshFilterConfig? filter = null) =>
        FindPath(start, end, outWaypoints, halfExtents, out _, in filter);

    /// <summary>
    /// Computes a straight-pulled 3D waypoint path and indicates via <paramref name="isPartial"/>
    /// whether the delivered path does not completely reach the projected goal (including corridor limits,
    /// iteration budget exhaustion, or output/internal buffer truncation).
    /// </summary>
    public int FindPath(
        Vector3 start,
        Vector3 end,
        Span<Vector3> outWaypoints,
        Vector3 halfExtents,
        out bool isPartial,
        in NavMeshFilterConfig? filter = null)
    {
        var result = PlanPath(start, end, outWaypoints, halfExtents, in filter);
        isPartial = result.IsPartial;
        return result.Count;
    }

    /// <summary>
    /// Plans a straight-pulled 3D waypoint path into <paramref name="outWaypoints"/> and returns a verifiable
    /// <see cref="NavMeshPathResult"/> distinguishing projection failures, partial corridors, iteration budget
    /// exhaustion, and destination/internal buffer truncation in a single search pass.
    /// </summary>
    public NavMeshPathResult PlanPath(
        Vector3 start,
        Vector3 end,
        Span<Vector3> outWaypoints,
        Vector3 halfExtents,
        in NavMeshFilterConfig? filter = null)
    {
        if (outWaypoints.IsEmpty)
        {
            _corridorCount = 0;
            LastVisitedNodes = 0;
            return new NavMeshPathResult(
                _world.IsEmpty ? NavMeshPathStatus.EmptyWorld : NavMeshPathStatus.DestinationEmpty,
                NavMeshPathFlags.None,
                0,
                0,
                ProjectedStart: null,
                ProjectedGoal: null);
        }

        var result = PlanStraightPath(start, end, halfExtents, outWaypoints.Length, in filter);
        var written = result.Count;
        for (var i = 0; i < written; i++)
            outWaypoints[i] = ToVector3(_straightPathBuffer[i].pos);

        return result;
    }

    /// <summary>
    /// Like <see cref="TryFindNextWaypoint"/> but reports when the next leg is an off-mesh link (vault, window),
    /// so the caller can play the crossing instead of walking to the link end.
    /// </summary>
    public bool TryFindNextStep(
        Vector3 start,
        Vector3 end,
        Vector3 halfExtents,
        out NavMeshStep step,
        in NavMeshFilterConfig? filter = null)
    {
        step = default;
        var result = PlanStraightPath(start, end, halfExtents, requestedCapacity: 8, in filter);
        var count = result.Count;
        if (count <= 0)
            return false;

        var projectedStart = result.ProjectedStart ?? start;
        var last = ToVector3(_straightPathBuffer[count - 1].pos);
        if (result.IsCorridorPartial && result.ContainsTerminalPoint)
        {
            if (Vector3.DistanceSquared(last, projectedStart) < 0.35f * 0.35f)
                return false;
        }

        // Standing on the first off-mesh link's entry, Detour merges the link point into the start vertex and drops
        // its flag, even when another off-mesh link appears later in the straight path. Check whether the corridor's
        // first off-mesh link is missing from the flagged prefix and sits right at the start position in 3D.
        if (TryGetFirstCorridorLink(out var firstLinkRef, out var corridorLinkStart, out var corridorLinkEnd))
        {
            var firstLinkFlagged = false;
            for (var i = 0; i < count; i++)
            {
                if ((_straightPathBuffer[i].flags & DtStraightPathFlags.DT_STRAIGHTPATH_OFFMESH_CONNECTION) != 0 &&
                    _straightPathBuffer[i].refs == firstLinkRef)
                {
                    firstLinkFlagged = true;
                    break;
                }
            }

            if (!firstLinkFlagged &&
                Vector2.DistanceSquared(new Vector2(projectedStart.X, projectedStart.Z), new Vector2(corridorLinkStart.X, corridorLinkStart.Z)) < 0.5f * 0.5f &&
                MathF.Abs(projectedStart.Y - corridorLinkStart.Y) <= 1.0f)
            {
                step = new NavMeshStep(corridorLinkStart, true, corridorLinkEnd);
                return true;
            }
        }

        for (var i = 0; i < count; i++)
        {
            var candidate = ToVector3(_straightPathBuffer[i].pos);
            if ((_straightPathBuffer[i].flags & DtStraightPathFlags.DT_STRAIGHTPATH_OFFMESH_CONNECTION) != 0)
            {
                if (TryGetOffMeshLinkEndpoints(_straightPathBuffer[i].refs, out var linkStart, out var linkEnd))
                {
                    step = new NavMeshStep(linkStart, true, linkEnd);
                    return true;
                }

                // Do not fabricate a link exit from an arbitrary point when the link polygon cannot be resolved.
                return false;
            }

            if (Vector3.DistanceSquared(candidate, projectedStart) > 0.25f * 0.25f || i == count - 1)
            {
                step = new NavMeshStep(candidate, false, candidate);
                return true;
            }
        }

        step = new NavMeshStep(last, false, last);
        return true;
    }

    private int _corridorCount;

    /// <summary>First off-mesh connection polygon of the last planned corridor, oriented in travel direction.</summary>
    private bool TryGetFirstCorridorLink(out long linkPolyRef, out Vector3 linkStart, out Vector3 linkEnd)
    {
        linkPolyRef = 0;
        linkStart = linkEnd = default;
        var navMesh = _world.RawNavMesh;
        for (var i = 1; i < _corridorCount; i++)
        {
            var polyRef = _corridorBuffer[i];
            if (navMesh.GetTileAndPolyByRef(polyRef, out _, out var poly).Failed() ||
                poly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION)
                continue;

            var from = RcVec3f.Zero;
            var to = RcVec3f.Zero;
            if (navMesh.GetOffMeshConnectionPolyEndPoints(_corridorBuffer[i - 1], polyRef, ref from, ref to).Failed())
                continue;

            linkPolyRef = polyRef;
            linkStart = ToVector3(from);
            linkEnd = ToVector3(to);
            return true;
        }

        return false;
    }

    /// <summary>Resolves the oriented endpoints of a specific off-mesh connection polygon in the last planned corridor.</summary>
    private bool TryGetOffMeshLinkEndpoints(long offMeshPolyRef, out Vector3 linkStart, out Vector3 linkEnd)
    {
        linkStart = linkEnd = default;
        if (offMeshPolyRef == 0)
            return false;

        var navMesh = _world.RawNavMesh;
        for (var i = 1; i < _corridorCount; i++)
        {
            if (_corridorBuffer[i] != offMeshPolyRef)
                continue;

            if (navMesh.GetTileAndPolyByRef(offMeshPolyRef, out _, out var poly).Failed() ||
                poly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION)
                return false;

            var from = RcVec3f.Zero;
            var to = RcVec3f.Zero;
            if (navMesh.GetOffMeshConnectionPolyEndPoints(_corridorBuffer[i - 1], offMeshPolyRef, ref from, ref to).Failed())
                return false;

            linkStart = ToVector3(from);
            linkEnd = ToVector3(to);
            return true;
        }

        return false;
    }

    private NavMeshPathResult PlanStraightPath(
        Vector3 start,
        Vector3 end,
        Vector3 halfExtents,
        int requestedCapacity,
        in NavMeshFilterConfig? filter)
    {
        _corridorCount = 0;
        LastVisitedNodes = 0;
        if (_world.IsEmpty)
            return new NavMeshPathResult(NavMeshPathStatus.EmptyWorld, NavMeshPathFlags.None, 0, 0, null, null);

        if (requestedCapacity <= 0)
            return new NavMeshPathResult(NavMeshPathStatus.DestinationEmpty, NavMeshPathFlags.None, 0, 0, null, null);

        ApplyFilter(in filter);
        var extents = ToRcVec(halfExtents);
        if (_query.FindNearestPoly(ToRcVec(start), extents, _filter, out var startRef, out var startPt, out _).Failed() || startRef == 0)
            return new NavMeshPathResult(NavMeshPathStatus.StartProjectionFailed, NavMeshPathFlags.None, 0, 0, null, null);

        var projectedStart = ToVector3(startPt);
        if (_query.FindNearestPoly(ToRcVec(end), extents, _filter, out var endRef, out var endPt, out _).Failed() || endRef == 0)
            return new NavMeshPathResult(NavMeshPathStatus.GoalProjectionFailed, NavMeshPathFlags.None, 0, 0, projectedStart, null);

        var projectedGoal = ToVector3(endPt);

        if (!float.IsPositiveInfinity(_detourMarginMeters))
        {
            // A goal behind closed walls has no route, and an unbounded search would visit every loaded tile before saying so.
            var dx = end.X - start.X;
            var dz = end.Z - start.Z;
            var horizontalDistance = MathF.Sqrt(dx * dx + dz * dz);
            var reach = MathF.Max(_detourMarginMeters, horizontalDistance * 0.5f);
            _filter.LimitTo(Vector3.Min(start, end) - new Vector3(reach), Vector3.Max(start, end) + new Vector3(reach));
        }

        var maxStraight = Math.Min(requestedCapacity, MaxStraightPathPoints);
        // With maxStraight == 1, Detour exits immediately after appending the start vertex before checking
        // whether start == actualEnd (which merges DT_STRAIGHTPATH_END into vertex 0). Requesting 2 slots
        // in the internal scratch buffer preserves exact-fit detection for degenerate 1-point paths.
        var queryStraightMax = maxStraight == 1 ? 2 : maxStraight;
        try
        {
            var pathStatus = _query.FindPathBounded(startRef, endRef, startPt, endPt, _filter, _corridorBuffer,
                out var corridorCount, MaxCorridorPolys, _maxSearchNodes, out var iterationBudgetExhausted, out var corridorTruncated);
            var visitedNodes = _query.VisitedNodes;
            _corridorCount = pathStatus.Failed() ? 0 : corridorCount;
            if (pathStatus.Failed() || corridorCount <= 0)
            {
                var failFlags = NavMeshPathFlags.None;
                if (iterationBudgetExhausted)
                    failFlags |= NavMeshPathFlags.IterationBudgetExhausted;
                if (corridorTruncated)
                    failFlags |= NavMeshPathFlags.CorridorTruncated;
                return new NavMeshPathResult(NavMeshPathStatus.NoPath, failFlags, 0, visitedNodes, projectedStart, projectedGoal);
            }

            var reachedGoalPolygon = !iterationBudgetExhausted && !pathStatus.IsPartial() && _corridorBuffer[corridorCount - 1] == endRef;
            var corridorPartial = !reachedGoalPolygon;
            var flags = reachedGoalPolygon ? NavMeshPathFlags.ReachedGoalPolygon : NavMeshPathFlags.CorridorPartial;
            if (iterationBudgetExhausted)
                flags |= NavMeshPathFlags.IterationBudgetExhausted;
            if (corridorTruncated)
                flags |= NavMeshPathFlags.CorridorTruncated;

            var actualEnd = endPt;
            if (corridorPartial)
            {
                var clampStatus = _query.ClosestPointOnPoly(_corridorBuffer[corridorCount - 1], endPt, out actualEnd, out _);
                if (clampStatus.Failed())
                    return new NavMeshPathResult(NavMeshPathStatus.NoPath, flags, 0, visitedNodes, projectedStart, projectedGoal);
            }

            var straightStatus = _query.FindStraightPath(
                startPt,
                actualEnd,
                _corridorBuffer,
                corridorCount,
                _straightPathBuffer,
                out var straightCount,
                queryStraightMax,
                options: 0);

            if (straightStatus.Failed() || straightCount <= 0)
                return new NavMeshPathResult(NavMeshPathStatus.NoPath, flags, 0, visitedNodes, projectedStart, projectedGoal);

            var writtenCount = Math.Min(straightCount, maxStraight);
            var containsTerminal = straightCount <= maxStraight &&
                (_straightPathBuffer[writtenCount - 1].flags & DtStraightPathFlags.DT_STRAIGHTPATH_END) != 0;
            if (containsTerminal)
            {
                flags |= NavMeshPathFlags.ContainsTerminalPoint;
            }
            else
            {
                if (requestedCapacity <= MaxStraightPathPoints)
                    flags |= NavMeshPathFlags.DestinationBufferTooSmall;
                if (requestedCapacity >= MaxStraightPathPoints)
                    flags |= NavMeshPathFlags.InternalBufferTooSmall;
            }

            var status = reachedGoalPolygon && containsTerminal
                ? NavMeshPathStatus.Complete
                : NavMeshPathStatus.Partial;

            return new NavMeshPathResult(status, flags, writtenCount, visitedNodes, projectedStart, projectedGoal);
        }
        finally
        {
            _filter.ClearBounds();
            LastVisitedNodes = _query.VisitedNodes;
        }
    }

    /// <summary>
    /// Resolves the next steering target along the NavMesh path from <paramref name="start"/> toward <paramref name="end"/>.
    /// </summary>
    public bool TryFindNextWaypoint(
        Vector3 start,
        Vector3 end,
        Vector3 halfExtents,
        out Vector3 nextWaypoint,
        in NavMeshFilterConfig? filter = null)
    {
        nextWaypoint = default;
        var result = PlanStraightPath(start, end, halfExtents, requestedCapacity: 8, in filter);
        var count = result.Count;
        if (count <= 0)
            return false;

        var projectedStart = result.ProjectedStart ?? start;
        var clampedEnd = ToVector3(_straightPathBuffer[count - 1].pos);
        if (result.IsCorridorPartial && result.ContainsTerminalPoint)
        {
            if (Vector3.DistanceSquared(clampedEnd, projectedStart) < 0.35f * 0.35f)
                return false;
        }

        for (var i = 0; i < count; i++)
        {
            var candidate = ToVector3(_straightPathBuffer[i].pos);
            if (Vector3.DistanceSquared(candidate, projectedStart) > 0.25f * 0.25f || i == count - 1)
            {
                nextWaypoint = candidate;
                return true;
            }
        }

        nextWaypoint = clampedEnd;
        return true;
    }

    /// <summary>
    /// Casts a navigation ray along walkable polygons from <paramref name="start"/> to <paramref name="end"/>.
    /// Returns <see langword="true"/> when the ray hits a NavMesh wall/boundary before reaching <paramref name="end"/>.
    /// </summary>
    public bool TryRaycast(
        Vector3 start,
        Vector3 end,
        Vector3 halfExtents,
        out float hitFraction,
        out Vector3 hitNormal,
        in NavMeshFilterConfig? filter = null)
    {
        hitFraction = 1f;
        hitNormal = Vector3.Zero;
        if (_world.IsEmpty)
            return false;

        ApplyFilter(in filter);
        if (_query.FindNearestPoly(ToRcVec(start), ToRcVec(halfExtents), _filter, out var startRef, out var startPt, out _).Failed() || startRef == 0)
            return false;

        _corridorCount = 0;
        var status = _query.Raycast(
            startRef,
            startPt,
            ToRcVec(end),
            _filter,
            out var t,
            out var rcNormal,
            _corridorBuffer,
            out _,
            MaxCorridorPolys);

        if (status.Failed() || t > 1f)
            return false;

        hitFraction = Math.Clamp(t, 0f, 1f);
        hitNormal = ToVector3(rcNormal);
        return true;
    }

    /// <summary>Finds a deterministic reachable point within <paramref name="radius"/> around <paramref name="center"/>.</summary>
    public bool TryFindRandomPointAroundCircle(
        Vector3 center,
        float radius,
        Vector3 halfExtents,
        ref uint rngState,
        out Vector3 point,
        in NavMeshFilterConfig? filter = null)
    {
        point = default;
        if (_world.IsEmpty || radius < 0f)
            return false;

        ApplyFilter(in filter);
        if (_query.FindNearestPoly(ToRcVec(center), ToRcVec(halfExtents), _filter, out var centerRef, out var centerPt, out _).Failed() || centerRef == 0)
            return false;

        _rand.State = rngState == 0 ? 0x9E3779B9u : rngState;
        var status = _query.FindRandomPointWithinCircle(centerRef, centerPt, radius, _filter, _rand, out var randomRef, out var randomPt);
        rngState = _rand.State;

        if (status.Failed() || randomRef == 0)
            return false;

        point = ToVector3(randomPt);
        return true;
    }

    /// <summary>
    /// Grows the search workspace to its final size before gameplay. DotRecast's node pool and open list have no
    /// fixed capacity: they keep their storage across searches and allocate whenever a search needs more nodes than
    /// any earlier one, so the first long route allocates mid-game (~44-170 KB on the Serrano patch) and
    /// later record searches allocate again. A search holds at most one node per polygon and entry side
    /// (<see cref="DtDetour.DT_MAX_STATES_PER_NODE"/>), and each node enters the open list at most once, so this
    /// creates exactly that many nodes and reserves the open list for them. Dynamic obstacles rebuild tiles and can
    /// split polygons, so call it again once a tile-cache update completes: an unchanged or smaller NavMesh costs a
    /// walk over its polygons and allocates nothing. Returns the node capacity now reserved.
    /// </summary>
    public int Prewarm()
    {
        if (_world.IsEmpty)
            return 0;

        var nodes = _query.ReserveNodes(_world.RawNavMesh);
        _query.ReserveOpenList(nodes);
        return nodes;
    }

    private void ApplyFilter(in NavMeshFilterConfig? filter) =>
        _filter.Apply(filter ?? NavMeshFilterConfig.AvoidHazards);

    private static RcVec3f ToRcVec(Vector3 v) => new(v.X, v.Y, v.Z);
    private static Vector3 ToVector3(RcVec3f v) => new(v.X, v.Y, v.Z);

    /// <summary>
    /// Exposes DotRecast's protected node pool and open list so <see cref="Prewarm"/> can size them without
    /// reflection, which keeps the query trimming- and Native AOT-safe.
    /// </summary>
    private sealed class PrewarmableNavMeshQuery(DtNavMesh nav) : DtNavMeshQuery(nav)
    {
        private int _reservedOpenList;

        public int VisitedNodes => m_nodePool.GetNodeCount();

        public DtStatus FindPathBounded(
            long startRef,
            long endRef,
            RcVec3f startPos,
            RcVec3f endPos,
            IDtQueryFilter filter,
            Span<long> path,
            out int pathCount,
            int maxPath,
            int maxIterations,
            out bool iterationBudgetExhausted,
            out bool corridorTruncated)
        {
            iterationBudgetExhausted = false;
            corridorTruncated = false;
            if (maxIterations <= 0)
            {
                var status = FindPath(startRef, endRef, startPos, endPos, filter, path, out pathCount, maxPath);
                corridorTruncated = status.Has(DtStatus.DT_BUFFER_TOO_SMALL);
                return status;
            }

            var initStatus = InitSlicedFindPath(startRef, endRef, startPos, endPos, filter, options: 0);
            if (initStatus.Failed())
            {
                pathCount = 0;
                return initStatus;
            }

            var updateStatus = UpdateSlicedFindPath(maxIterations, out _);
            if (updateStatus.Failed())
            {
                pathCount = 0;
                return updateStatus;
            }

            if (updateStatus.InProgress())
            {
                iterationBudgetExhausted = true;
                var best = m_query.lastBestNode;
                if (best is null)
                {
                    m_query.status = DtStatus.DT_FAILURE;
                    pathCount = 0;
                    return DtStatus.DT_FAILURE;
                }

                var partialStatus = GetPathToNode(best, path, out pathCount, maxPath);
                corridorTruncated = partialStatus.Has(DtStatus.DT_BUFFER_TOO_SMALL);
                m_query.status = DtStatus.DT_SUCCESS;
                return partialStatus.Failed() ? partialStatus : DtStatus.DT_PARTIAL_RESULT;
            }

            var finalStatus = FinalizeSlicedFindPath(path, out pathCount, maxPath);
            corridorTruncated = finalStatus.Has(DtStatus.DT_BUFFER_TOO_SMALL);
            return finalStatus;
        }

        /// <summary>
        /// Creates a pool node for every polygon and entry state, then clears the pool. Cleared pools keep their
        /// nodes, so later searches reuse them. Returns the node count, the most any single search can hold.
        /// </summary>
        public int ReserveNodes(DtNavMesh mesh)
        {
            m_nodePool.Clear();
            for (var t = 0; t < mesh.GetMaxTiles(); t++)
            {
                var tile = mesh.GetTile(t);
                if (tile?.data?.header is null)
                    continue;

                var refBase = mesh.GetPolyRefBase(tile);
                for (var p = 0; p < tile.data.header.polyCount; p++)
                {
                    for (var state = 0; state < DtDetour.DT_MAX_STATES_PER_NODE; state++)
                        m_nodePool.GetNode(refBase | (long)p, state);
                }
            }

            var count = m_nodePool.GetNodeCount();
            m_nodePool.Clear();
            return count;
        }

        /// <summary>Grows the open list to hold <paramref name="capacity"/> nodes; a smaller request is a no-op.</summary>
        public void ReserveOpenList(int capacity)
        {
            if (capacity <= _reservedOpenList)
                return;

            // Modify uses the queue's equality lookup, which can allocate on its first use even with spare capacity.
            var placeholder = new DtNode(0);
            m_openList.Clear();
            m_openList.Push(placeholder);
            m_openList.Modify(placeholder);
            for (var i = 1; i < capacity; i++)
                m_openList.Push(placeholder);
            m_openList.Clear();
            _reservedOpenList = capacity;
        }
    }

    private sealed class MutableQueryFilter : IDtQueryFilter
    {
        private readonly float[] _areaCosts = new float[DtDetour.DT_MAX_AREAS];
        private int _includeFlags;
        private int _excludeFlags;
        private Vector2 _min;
        private Vector2 _max;
        private bool _hasBounds;

        public MutableQueryFilter()
        {
            Array.Fill(_areaCosts, 1.0f);
            Apply(NavMeshFilterConfig.AvoidHazards);
        }

        /// <summary>Keeps the search to tiles that touch the box in plan, until <see cref="ClearBounds"/> or <see cref="Apply"/>.</summary>
        public void LimitTo(Vector3 min, Vector3 max)
        {
            _min = new Vector2(min.X, min.Z);
            _max = new Vector2(max.X, max.Z);
            _hasBounds = true;
        }

        public void ClearBounds()
        {
            _min = new Vector2(float.NegativeInfinity);
            _max = new Vector2(float.PositiveInfinity);
            _hasBounds = false;
        }

        public void Apply(in NavMeshFilterConfig config)
        {
            ClearBounds();
            _includeFlags = (int)config.IncludeFlags;
            _excludeFlags = (int)config.ExcludeFlags;
            _areaCosts[(int)NavMeshArea.Walkable] = 1.0f;
            _areaCosts[(int)NavMeshArea.Road] = config.RoadCost;
            _areaCosts[(int)NavMeshArea.Grass] = config.GrassCost;
            _areaCosts[(int)NavMeshArea.Hazard] = config.HazardCost;
            _areaCosts[(int)NavMeshArea.Door] = config.DoorCost;
            _areaCosts[(int)NavMeshArea.JumpLink] = config.JumpCost;
        }

        public bool PassFilter(long refs, DtMeshTile tile, DtPoly poly)
        {
            if ((poly.flags & _includeFlags) == 0 || (poly.flags & _excludeFlags) != 0)
                return false;
            if (!_hasBounds)
                return true;
            return tile.data.header.bmax.X >= _min.X && tile.data.header.bmin.X <= _max.X &&
                   tile.data.header.bmax.Z >= _min.Y && tile.data.header.bmin.Z <= _max.Y;
        }

        public float GetCost(
            RcVec3f pa, RcVec3f pb,
            long prevRef, DtMeshTile prevTile, DtPoly prevPoly,
            long curRef, DtMeshTile curTile, DtPoly curPoly,
            long nextRef, DtMeshTile nextTile, DtPoly nextPoly) =>
            RcVec3f.Distance(pa, pb) * _areaCosts[curPoly.GetArea()];
    }

    private sealed class XorShiftRand : IRcRand
    {
        public uint State;

        public float Next() => (NextInt32() & 0x00FFFFFF) / (float)0x01000000;

        public double NextDouble() => (NextInt32() & 0x00FFFFFF) / (double)0x01000000;

        public int NextInt32()
        {
            var x = State == 0 ? 0x6D2B79F5u : State;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            State = x;
            return (int)(x & 0x7FFFFFFFu);
        }
    }
}
