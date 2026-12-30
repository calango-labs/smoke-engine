namespace Smoke.Simulation;

/// <summary>Topological support status of a piece in a <see cref="StructuralSupportGraph"/>.</summary>
public enum StructuralSupportStatus : byte
{
    /// <summary>No path to a loaded anchor or unloaded-region boundary exists.</summary>
    Unsupported = 0,

    /// <summary>Connected to at least one anchor in a loaded region.</summary>
    Supported = 1,

    /// <summary>
    /// Piece lies in an unloaded region, or has no path to a loaded anchor but connects to an
    /// unloaded neighbor region where support information is incomplete.
    /// </summary>
    Indeterminate = 2
}

/// <summary>
/// Opt-in incremental topological support graph that tracks connectivity from structural pieces
/// to ground/bedrock anchors across loaded and streamed-out regions.
/// </summary>
/// <remarks>
/// <para>
/// Scope: this graph computes topological connectivity only; it does <b>not</b> compute physical
/// stress, bending moments, material strength, or load distribution. Reactions to a piece becoming
/// <see cref="StructuralSupportStatus.Unsupported"/> (such as breaking physics constraints or
/// severing logistics connections) belong to the consumer.
/// </para>
/// <para>
/// Streaming safety: pieces linked to an unloaded neighbor region (either via a node in an unloaded
/// region or via <see cref="SetExternalBoundaryLink"/>) evaluate to
/// <see cref="StructuralSupportStatus.Indeterminate"/> rather than falsely collapsing as
/// <see cref="StructuralSupportStatus.Unsupported"/>.
/// </para>
/// </remarks>
public sealed class StructuralSupportGraph
{
    private sealed class PieceNode
    {
        public int PieceId;
        public long RegionId;
        public bool IsAnchor;
        public bool HasExternalBoundaryLink;
        public StructuralSupportStatus Status;
        public int VisitStamp;
        public readonly List<int> Neighbors = new(4);
    }

    private readonly Dictionary<int, PieceNode> _pieces = new();
    private readonly HashSet<long> _unloadedRegions = new();
    private readonly Queue<PieceNode> _bfsQueue = new();
    private readonly List<PieceNode> _componentBuffer = new();
    private readonly List<int> _affectedSeeds = new();
    private int _visitStamp;

    /// <summary>Total number of pieces currently registered in the graph.</summary>
    public int PieceCount => _pieces.Count;

    /// <summary>Number of pieces visited during the most recent incremental update.</summary>
    public int LastReevaluatedPieceCount { get; private set; }

    /// <summary>Adds a new structural piece. Throws if <paramref name="pieceId"/> already exists.</summary>
    public void AddPiece(
        int pieceId,
        bool isAnchor = false,
        long regionId = 0,
        bool hasExternalBoundaryLink = false)
    {
        if (_pieces.ContainsKey(pieceId))
            throw new ArgumentException($"Piece {pieceId} already exists in the support graph.", nameof(pieceId));

        var loaded = IsRegionLoaded(regionId);
        var status = !loaded
            ? StructuralSupportStatus.Indeterminate
            : isAnchor
                ? StructuralSupportStatus.Supported
                : hasExternalBoundaryLink
                    ? StructuralSupportStatus.Indeterminate
                    : StructuralSupportStatus.Unsupported;

        _pieces.Add(pieceId, new PieceNode
        {
            PieceId = pieceId,
            RegionId = regionId,
            IsAnchor = isAnchor,
            HasExternalBoundaryLink = hasExternalBoundaryLink,
            Status = status
        });
        LastReevaluatedPieceCount = 1;
    }

    /// <summary>Returns whether a piece exists in the graph.</summary>
    public bool ContainsPiece(int pieceId) => _pieces.ContainsKey(pieceId);

    /// <summary>Returns the current topological support status of <paramref name="pieceId"/>.</summary>
    public StructuralSupportStatus GetStatus(int pieceId)
    {
        if (!_pieces.TryGetValue(pieceId, out var node))
            throw new KeyNotFoundException($"Piece {pieceId} does not exist in the support graph.");
        return node.Status;
    }

    /// <summary>Returns whether <paramref name="regionId"/> is currently marked loaded (default true).</summary>
    public bool IsRegionLoaded(long regionId) => !_unloadedRegions.Contains(regionId);

    /// <summary>Adds an undirected structural link between two existing pieces. Idempotent if already linked.</summary>
    public bool AddLink(int pieceA, int pieceB)
    {
        if (pieceA == pieceB)
            throw new ArgumentException("A structural piece cannot be linked to itself.", nameof(pieceB));

        var nodeA = RequirePiece(pieceA);
        var nodeB = RequirePiece(pieceB);

        if (nodeA.Neighbors.Contains(pieceB))
        {
            LastReevaluatedPieceCount = 0;
            return false;
        }

        nodeA.Neighbors.Add(pieceB);
        nodeB.Neighbors.Add(pieceA);

        var loadedA = IsRegionLoaded(nodeA.RegionId);
        var loadedB = IsRegionLoaded(nodeB.RegionId);

        if (!loadedA && !loadedB)
        {
            LastReevaluatedPieceCount = 0;
            return true;
        }

        if (!loadedA && loadedB)
        {
            // nodeB now touches an unloaded neighbor; upgrade Unsupported -> Indeterminate.
            LastReevaluatedPieceCount = nodeB.Status == StructuralSupportStatus.Unsupported
                ? PropagateStatus(nodeB, StructuralSupportStatus.Indeterminate)
                : 0;
            return true;
        }

        if (loadedA && !loadedB)
        {
            LastReevaluatedPieceCount = nodeA.Status == StructuralSupportStatus.Unsupported
                ? PropagateStatus(nodeA, StructuralSupportStatus.Indeterminate)
                : 0;
            return true;
        }

        // Both loaded: upgrade the weaker side if statuses differ.
        if (nodeA.Status == nodeB.Status)
        {
            LastReevaluatedPieceCount = 0;
            return true;
        }

        if (nodeA.Status == StructuralSupportStatus.Supported)
            LastReevaluatedPieceCount = PropagateStatus(nodeB, StructuralSupportStatus.Supported);
        else if (nodeB.Status == StructuralSupportStatus.Supported)
            LastReevaluatedPieceCount = PropagateStatus(nodeA, StructuralSupportStatus.Supported);
        else if (nodeA.Status == StructuralSupportStatus.Indeterminate)
            LastReevaluatedPieceCount = PropagateStatus(nodeB, StructuralSupportStatus.Indeterminate);
        else
            LastReevaluatedPieceCount = PropagateStatus(nodeA, StructuralSupportStatus.Indeterminate);

        return true;
    }

    /// <summary>Removes an undirected structural link and incrementally re-evaluates only affected components.</summary>
    public bool RemoveLink(int pieceA, int pieceB)
    {
        if (!_pieces.TryGetValue(pieceA, out var nodeA) || !_pieces.TryGetValue(pieceB, out var nodeB))
        {
            LastReevaluatedPieceCount = 0;
            return false;
        }

        var removed = nodeA.Neighbors.Remove(pieceB);
        nodeB.Neighbors.Remove(pieceA);
        if (!removed)
        {
            LastReevaluatedPieceCount = 0;
            return false;
        }

        _affectedSeeds.Clear();
        if (IsRegionLoaded(nodeA.RegionId))
            _affectedSeeds.Add(pieceA);
        if (IsRegionLoaded(nodeB.RegionId))
            _affectedSeeds.Add(pieceB);

        LastReevaluatedPieceCount = ReevaluateAffectedComponents(_affectedSeeds);
        return true;
    }

    /// <summary>Removes a piece and all incident links, incrementally re-evaluating only its former neighbors.</summary>
    public bool RemovePiece(int pieceId)
    {
        if (!_pieces.TryGetValue(pieceId, out var node))
        {
            LastReevaluatedPieceCount = 0;
            return false;
        }

        _affectedSeeds.Clear();
        for (var i = 0; i < node.Neighbors.Count; i++)
        {
            var neighborId = node.Neighbors[i];
            if (_pieces.TryGetValue(neighborId, out var neighbor))
            {
                neighbor.Neighbors.Remove(pieceId);
                if (IsRegionLoaded(neighbor.RegionId))
                    _affectedSeeds.Add(neighborId);
            }
        }

        _pieces.Remove(pieceId);
        LastReevaluatedPieceCount = ReevaluateAffectedComponents(_affectedSeeds);
        return true;
    }

    /// <summary>Updates whether a piece acts as a ground/bedrock anchor.</summary>
    public void SetAnchor(int pieceId, bool isAnchor)
    {
        var node = RequirePiece(pieceId);
        if (node.IsAnchor == isAnchor)
        {
            LastReevaluatedPieceCount = 0;
            return;
        }

        node.IsAnchor = isAnchor;
        if (!IsRegionLoaded(node.RegionId))
        {
            LastReevaluatedPieceCount = 0;
            return;
        }

        if (isAnchor && node.Status != StructuralSupportStatus.Supported)
        {
            LastReevaluatedPieceCount = PropagateStatus(node, StructuralSupportStatus.Supported);
            return;
        }

        _affectedSeeds.Clear();
        _affectedSeeds.Add(pieceId);
        LastReevaluatedPieceCount = ReevaluateAffectedComponents(_affectedSeeds);
    }

    /// <summary>
    /// Marks whether a loaded piece has a structural link extending into an unloaded neighbor region
    /// whose pieces are not instantiated in this graph.
    /// </summary>
    public void SetExternalBoundaryLink(int pieceId, bool hasExternalBoundaryLink)
    {
        var node = RequirePiece(pieceId);
        if (node.HasExternalBoundaryLink == hasExternalBoundaryLink)
        {
            LastReevaluatedPieceCount = 0;
            return;
        }

        node.HasExternalBoundaryLink = hasExternalBoundaryLink;
        if (!IsRegionLoaded(node.RegionId))
        {
            LastReevaluatedPieceCount = 0;
            return;
        }

        if (hasExternalBoundaryLink && node.Status == StructuralSupportStatus.Unsupported)
        {
            LastReevaluatedPieceCount = PropagateStatus(node, StructuralSupportStatus.Indeterminate);
            return;
        }

        _affectedSeeds.Clear();
        _affectedSeeds.Add(pieceId);
        LastReevaluatedPieceCount = ReevaluateAffectedComponents(_affectedSeeds);
    }

    /// <summary>
    /// Marks a region as loaded or unloaded and incrementally re-evaluates affected components.
    /// </summary>
    public void SetRegionLoaded(long regionId, bool isLoaded)
    {
        var changed = isLoaded
            ? _unloadedRegions.Remove(regionId)
            : _unloadedRegions.Add(regionId);

        if (!changed)
        {
            LastReevaluatedPieceCount = 0;
            return;
        }

        _affectedSeeds.Clear();
        foreach (var node in _pieces.Values)
        {
            if (node.RegionId == regionId)
            {
                if (!isLoaded)
                {
                    node.Status = StructuralSupportStatus.Indeterminate;
                    for (var i = 0; i < node.Neighbors.Count; i++)
                    {
                        var neighborId = node.Neighbors[i];
                        if (_pieces.TryGetValue(neighborId, out var neighbor) && IsRegionLoaded(neighbor.RegionId))
                            _affectedSeeds.Add(neighborId);
                    }
                }
                else
                {
                    _affectedSeeds.Add(node.PieceId);
                }
            }
        }

        LastReevaluatedPieceCount = ReevaluateAffectedComponents(_affectedSeeds);
    }

    /// <summary>Copies all pieces currently in <see cref="StructuralSupportStatus.Unsupported"/> into <paramref name="destination"/>.</summary>
    public int CopyUnsupportedPieces(Span<int> destination)
    {
        var count = 0;
        foreach (var node in _pieces.Values)
        {
            if (node.Status == StructuralSupportStatus.Unsupported)
            {
                if (count < destination.Length)
                    destination[count] = node.PieceId;
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Computes support statuses from scratch via full-graph BFS for differential verification
    /// against incremental updates. Does not mutate the graph's cached statuses.
    /// </summary>
    public void ComputeReferenceStatuses(Dictionary<int, StructuralSupportStatus> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        destination.Clear();

        var visited = new HashSet<int>(_pieces.Count);
        var queue = new Queue<PieceNode>();
        var component = new List<PieceNode>();

        foreach (var start in _pieces.Values)
        {
            if (!IsRegionLoaded(start.RegionId))
            {
                destination[start.PieceId] = StructuralSupportStatus.Indeterminate;
                continue;
            }

            if (!visited.Add(start.PieceId))
                continue;

            component.Clear();
            queue.Clear();
            queue.Enqueue(start);

            var hasAnchor = false;
            var hasBoundary = false;

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                component.Add(current);

                if (current.IsAnchor)
                    hasAnchor = true;
                if (current.HasExternalBoundaryLink)
                    hasBoundary = true;

                for (var i = 0; i < current.Neighbors.Count; i++)
                {
                    var neighbor = _pieces[current.Neighbors[i]];
                    if (!IsRegionLoaded(neighbor.RegionId))
                    {
                        hasBoundary = true;
                        continue;
                    }

                    if (visited.Add(neighbor.PieceId))
                        queue.Enqueue(neighbor);
                }
            }

            var resolved = hasAnchor
                ? StructuralSupportStatus.Supported
                : hasBoundary
                    ? StructuralSupportStatus.Indeterminate
                    : StructuralSupportStatus.Unsupported;

            for (var i = 0; i < component.Count; i++)
                destination[component[i].PieceId] = resolved;
        }
    }

    /// <summary>Clears all pieces, links, and unloaded-region markers.</summary>
    public void Clear()
    {
        _pieces.Clear();
        _unloadedRegions.Clear();
        _bfsQueue.Clear();
        _componentBuffer.Clear();
        _affectedSeeds.Clear();
        LastReevaluatedPieceCount = 0;
    }

    private int PropagateStatus(PieceNode start, StructuralSupportStatus targetStatus)
    {
        var stamp = NextVisitStamp();
        _bfsQueue.Clear();
        start.VisitStamp = stamp;
        _bfsQueue.Enqueue(start);

        var visited = 0;
        while (_bfsQueue.Count > 0)
        {
            var current = _bfsQueue.Dequeue();
            current.Status = targetStatus;
            visited++;

            for (var i = 0; i < current.Neighbors.Count; i++)
            {
                var neighbor = _pieces[current.Neighbors[i]];
                if (neighbor.VisitStamp == stamp || !IsRegionLoaded(neighbor.RegionId))
                    continue;
                if (neighbor.Status == targetStatus)
                    continue;
                if (targetStatus == StructuralSupportStatus.Indeterminate && neighbor.Status == StructuralSupportStatus.Supported)
                    continue;

                neighbor.VisitStamp = stamp;
                _bfsQueue.Enqueue(neighbor);
            }
        }

        return visited;
    }

    private int ReevaluateAffectedComponents(List<int> seeds)
    {
        if (seeds.Count == 0)
            return 0;

        var stamp = NextVisitStamp();
        var totalVisited = 0;

        for (var s = 0; s < seeds.Count; s++)
        {
            if (!_pieces.TryGetValue(seeds[s], out var start))
                continue;
            if (start.VisitStamp == stamp || !IsRegionLoaded(start.RegionId))
                continue;

            _componentBuffer.Clear();
            _bfsQueue.Clear();
            start.VisitStamp = stamp;
            _bfsQueue.Enqueue(start);

            var hasAnchor = false;
            var hasBoundary = false;

            while (_bfsQueue.Count > 0)
            {
                var current = _bfsQueue.Dequeue();
                _componentBuffer.Add(current);
                totalVisited++;

                if (current.IsAnchor)
                    hasAnchor = true;
                if (current.HasExternalBoundaryLink)
                    hasBoundary = true;

                for (var i = 0; i < current.Neighbors.Count; i++)
                {
                    var neighbor = _pieces[current.Neighbors[i]];
                    if (!IsRegionLoaded(neighbor.RegionId))
                    {
                        hasBoundary = true;
                        continue;
                    }

                    if (neighbor.VisitStamp != stamp)
                    {
                        neighbor.VisitStamp = stamp;
                        _bfsQueue.Enqueue(neighbor);
                    }
                }
            }

            var resolved = hasAnchor
                ? StructuralSupportStatus.Supported
                : hasBoundary
                    ? StructuralSupportStatus.Indeterminate
                    : StructuralSupportStatus.Unsupported;

            for (var i = 0; i < _componentBuffer.Count; i++)
                _componentBuffer[i].Status = resolved;
        }

        return totalVisited;
    }

    private int NextVisitStamp()
    {
        _visitStamp++;
        if (_visitStamp == int.MaxValue)
        {
            foreach (var node in _pieces.Values)
                node.VisitStamp = 0;
            _visitStamp = 1;
        }
        return _visitStamp;
    }

    private PieceNode RequirePiece(int pieceId)
    {
        if (!_pieces.TryGetValue(pieceId, out var node))
            throw new KeyNotFoundException($"Piece {pieceId} does not exist in the support graph.");
        return node;
    }
}
