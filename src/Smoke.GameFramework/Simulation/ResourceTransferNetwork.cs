namespace Smoke.Simulation;

/// <summary>Planned single-step transfer along a directed connection in a <see cref="ResourceTransferNetwork"/>.</summary>
public readonly record struct PlannedResourceTransfer(
    int ConnectionId,
    int FromNodeId,
    int ToNodeId,
    long Amount);

/// <summary>Serializable snapshot of a single node in a <see cref="ResourceTransferNetwork"/>.</summary>
public readonly record struct ResourceNodeSnapshot(
    int NodeId,
    long Stock,
    long Capacity,
    long MaxInputPerStep,
    long MaxOutputPerStep);

/// <summary>Serializable snapshot of a directed connection in a <see cref="ResourceTransferNetwork"/>.</summary>
public readonly record struct ResourceConnectionSnapshot(
    int ConnectionId,
    int FromNodeId,
    int ToNodeId,
    long CapacityPerStep);

/// <summary>Serializable snapshot of a <see cref="ResourceTransferNetwork"/>.</summary>
public sealed record ResourceTransferNetworkSnapshot(
    ResourceNodeSnapshot[] Nodes,
    ResourceConnectionSnapshot[] Connections);

/// <summary>
/// Opt-in, domain-agnostic discrete integer-unit directed resource transfer network with explicit
/// two-phase planning and application, exact conservation, overflow-safe <see cref="Int128"/>
/// proportional contention resolution, and permutation-invariant determinism.
/// </summary>
/// <remarks>
/// <para>
/// Units: all stocks, capacities, and per-step limits are non-negative 64-bit integer units (<see cref="long"/>).
/// No resource categories, recipes, or gameplay policies are imposed.
/// </para>
/// <para>
/// Rounding and contention order: connections are evaluated in canonical
/// <c>(FromNodeId, ToNodeId, ConnectionId)</c> order regardless of insertion order.
/// When multiple outgoing connections compete for a source's available stock/outflow, or multiple
/// incoming connections compete for a receiver's remaining headroom/inflow, each receives
/// <c>floor(demand * budget / totalDemand)</c> (computed in <see cref="Int128"/>) and leftover
/// remainder units are distributed <c>+1</c> per connection in canonical order.
/// </para>
/// <para>
/// Moment of application: <see cref="PlanStep"/> computes simultaneous transfers against the current
/// state without mutating stocks. <see cref="ApplyPlannedStep"/> commits still-valid planned transfers;
/// connections removed between planning and application are skipped cleanly without violating conservation.
/// </para>
/// </remarks>
public sealed class ResourceTransferNetwork
{
    private sealed class NodeEntry
    {
        public int NodeId;
        public long Stock;
        public long Capacity;
        public long MaxInputPerStep;
        public long MaxOutputPerStep;
        public Int128 OutDemandSum;
        public Int128 InDemandSum;
    }

    private struct ConnectionEntry
    {
        public int ConnectionId;
        public int FromNodeId;
        public int ToNodeId;
        public long CapacityPerStep;
        public long TentativeAmount;
        public long OutflowAllocation;
    }

    private readonly Dictionary<int, NodeEntry> _nodes = new();
    private readonly Dictionary<int, int> _connectionIndexById = new();
    private readonly List<ConnectionEntry> _connections = new();
    private readonly List<PlannedResourceTransfer> _plannedTransfers = new();
    private bool _connectionsSorted = true;
    private bool _hasPendingPlan;

    public int NodeCount => _nodes.Count;
    public int ConnectionCount => _connections.Count;
    public bool HasPendingPlan => _hasPendingPlan;

    /// <summary>Adds a node with explicit initial stock, capacity, and per-step inflow/outflow limits.</summary>
    public void AddNode(
        int nodeId,
        long capacity,
        long initialStock = 0,
        long maxInputPerStep = long.MaxValue,
        long maxOutputPerStep = long.MaxValue)
    {
        if (_nodes.ContainsKey(nodeId))
            throw new ArgumentException($"Node {nodeId} already exists.", nameof(nodeId));
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        ArgumentOutOfRangeException.ThrowIfNegative(initialStock);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(initialStock, capacity);
        ArgumentOutOfRangeException.ThrowIfNegative(maxInputPerStep);
        ArgumentOutOfRangeException.ThrowIfNegative(maxOutputPerStep);

        _nodes.Add(nodeId, new NodeEntry
        {
            NodeId = nodeId,
            Stock = initialStock,
            Capacity = capacity,
            MaxInputPerStep = maxInputPerStep,
            MaxOutputPerStep = maxOutputPerStep
        });
    }

    /// <summary>Removes a node and all incident connections. Returns false if the node did not exist.</summary>
    public bool RemoveNode(int nodeId)
    {
        if (!_nodes.Remove(nodeId))
            return false;

        for (var i = _connections.Count - 1; i >= 0; i--)
        {
            if (_connections[i].FromNodeId == nodeId || _connections[i].ToNodeId == nodeId)
                _connections.RemoveAt(i);
        }

        RebuildConnectionIndex();
        return true;
    }

    /// <summary>Adds a directed transfer connection between two existing nodes.</summary>
    public void AddConnection(int connectionId, int fromNodeId, int toNodeId, long capacityPerStep)
    {
        if (_connectionIndexById.ContainsKey(connectionId))
            throw new ArgumentException($"Connection {connectionId} already exists.", nameof(connectionId));
        if (fromNodeId == toNodeId)
            throw new ArgumentException("Self-loop connections are not permitted.", nameof(toNodeId));
        if (!_nodes.ContainsKey(fromNodeId))
            throw new KeyNotFoundException($"Source node {fromNodeId} does not exist.");
        if (!_nodes.ContainsKey(toNodeId))
            throw new KeyNotFoundException($"Destination node {toNodeId} does not exist.");
        ArgumentOutOfRangeException.ThrowIfNegative(capacityPerStep);

        _connectionIndexById.Add(connectionId, _connections.Count);
        _connections.Add(new ConnectionEntry
        {
            ConnectionId = connectionId,
            FromNodeId = fromNodeId,
            ToNodeId = toNodeId,
            CapacityPerStep = capacityPerStep
        });
        _connectionsSorted = false;
    }

    /// <summary>Removes a directed connection. Safe to call between <see cref="PlanStep"/> and <see cref="ApplyPlannedStep"/>.</summary>
    public bool RemoveConnection(int connectionId)
    {
        if (!_connectionIndexById.TryGetValue(connectionId, out var index))
            return false;

        _connections.RemoveAt(index);
        RebuildConnectionIndex();
        return true;
    }

    /// <summary>Returns the current stock of <paramref name="nodeId"/>.</summary>
    public long GetStock(int nodeId) => RequireNode(nodeId).Stock;

    /// <summary>Returns the storage capacity of <paramref name="nodeId"/>.</summary>
    public long GetCapacity(int nodeId) => RequireNode(nodeId).Capacity;

    /// <summary>External stock injection (e.g., producer). Clamped to remaining capacity; returns units actually added.</summary>
    public long InjectStock(int nodeId, long amount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(amount);
        var node = RequireNode(nodeId);
        var headroom = node.Capacity - node.Stock;
        var added = Math.Min(amount, headroom);
        node.Stock += added;
        return added;
    }

    /// <summary>External stock extraction (e.g., consumer sink). Clamped to available stock; returns units actually removed.</summary>
    public long ExtractStock(int nodeId, long amount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(amount);
        var node = RequireNode(nodeId);
        var removed = Math.Min(amount, node.Stock);
        node.Stock -= removed;
        return removed;
    }

    /// <summary>Computes the exact total stock across all nodes using <see cref="Int128"/> to avoid overflow.</summary>
    public Int128 ComputeTotalStock()
    {
        Int128 total = 0;
        foreach (var node in _nodes.Values)
            total += node.Stock;
        return total;
    }

    /// <summary>
    /// Phase 1: plans simultaneous transfers for one interval without mutating node stocks.
    /// Returns the number of non-zero planned transfers.
    /// </summary>
    public int PlanStep()
    {
        _plannedTransfers.Clear();
        _hasPendingPlan = true;

        if (_connections.Count == 0)
            return 0;

        EnsureConnectionsSorted();

        foreach (var node in _nodes.Values)
        {
            node.OutDemandSum = 0;
            node.InDemandSum = 0;
        }

        // Pass 1: compute raw feasible demand per edge (respecting edge capacity and receiver headroom).
        for (var i = 0; i < _connections.Count; i++)
        {
            var conn = _connections[i];
            var from = _nodes[conn.FromNodeId];
            var to = _nodes[conn.ToNodeId];

            var sourceAvailable = Math.Min(from.Stock, from.MaxOutputPerStep);
            var destHeadroom = Math.Min(to.Capacity - to.Stock, to.MaxInputPerStep);
            var raw = Math.Min(conn.CapacityPerStep, Math.Min(sourceAvailable, destHeadroom));
            conn.TentativeAmount = raw;
            _connections[i] = conn;

            if (raw > 0)
                from.OutDemandSum += raw;
        }

        // Pass 2: resolve outflow contention proportionally per source with deterministic remainder.
        for (var i = 0; i < _connections.Count;)
        {
            var fromId = _connections[i].FromNodeId;
            var groupEnd = i + 1;
            while (groupEnd < _connections.Count && _connections[groupEnd].FromNodeId == fromId)
                groupEnd++;

            var from = _nodes[fromId];
            var outBudget = (Int128)Math.Min(from.Stock, from.MaxOutputPerStep);
            if (from.OutDemandSum > outBudget && outBudget > 0)
            {
                DistributeProportionally(i, groupEnd, from.OutDemandSum, outBudget);
            }
            else if (outBudget == 0)
            {
                for (var k = i; k < groupEnd; k++)
                {
                    var c = _connections[k];
                    c.TentativeAmount = 0;
                    _connections[k] = c;
                }
            }

            i = groupEnd;
        }

        // Accumulate inflow demands after outflow resolution.
        for (var i = 0; i < _connections.Count; i++)
        {
            var c = _connections[i];
            var amt = c.TentativeAmount;
            c.OutflowAllocation = amt;
            _connections[i] = c;
            if (amt > 0)
                _nodes[_connections[i].ToNodeId].InDemandSum += amt;
        }

        // Pass 3: resolve inflow contention proportionally per receiver with deterministic remainder.
        // Connections are sorted by (FromNodeId, ToNodeId, ConnectionId), so for any receiver whose
        // InDemandSum exceeds its inflow budget, we allocate in canonical order.
        foreach (var to in _nodes.Values)
        {
            if (to.InDemandSum == 0)
                continue;

            var inBudget = (Int128)Math.Min(to.Capacity - to.Stock, to.MaxInputPerStep);
            if (to.InDemandSum <= inBudget)
                continue;

            if (inBudget == 0)
            {
                for (var i = 0; i < _connections.Count; i++)
                {
                    if (_connections[i].ToNodeId == to.NodeId && _connections[i].TentativeAmount > 0)
                    {
                        var c = _connections[i];
                        c.TentativeAmount = 0;
                        _connections[i] = c;
                    }
                }
                continue;
            }

            Int128 allocated = 0;
            for (var i = 0; i < _connections.Count; i++)
            {
                var c = _connections[i];
                if (c.ToNodeId != to.NodeId || c.TentativeAmount <= 0)
                    continue;

                var share = (long)(((Int128)c.TentativeAmount * inBudget) / to.InDemandSum);
                c.TentativeAmount = share;
                _connections[i] = c;
                allocated += share;
            }

            var remainder = inBudget - allocated;
            if (remainder > 0)
            {
                for (var i = 0; i < _connections.Count && remainder > 0; i++)
                {
                    var c = _connections[i];
                    if (c.ToNodeId != to.NodeId)
                        continue;

                    // Receiver rounding must not undo the source's allocation across destinations.
                    if (c.TentativeAmount < c.OutflowAllocation)
                    {
                        c.TentativeAmount++;
                        _connections[i] = c;
                        remainder--;
                    }
                }
            }
        }

        for (var i = 0; i < _connections.Count; i++)
        {
            var c = _connections[i];
            if (c.TentativeAmount > 0)
            {
                _plannedTransfers.Add(new PlannedResourceTransfer(
                    c.ConnectionId,
                    c.FromNodeId,
                    c.ToNodeId,
                    c.TentativeAmount));
            }
        }

        return _plannedTransfers.Count;
    }

    /// <summary>Copies the currently planned transfers into <paramref name="destination"/>.</summary>
    public int CopyPlannedTransfers(Span<PlannedResourceTransfer> destination)
    {
        var count = Math.Min(_plannedTransfers.Count, destination.Length);
        for (var i = 0; i < count; i++)
            destination[i] = _plannedTransfers[i];
        return _plannedTransfers.Count;
    }

    /// <summary>
    /// Phase 2: commits all planned transfers whose connection and endpoints remain valid.
    /// Returns the number of transfers actually applied.
    /// </summary>
    public int ApplyPlannedStep()
    {
        if (!_hasPendingPlan)
            return 0;

        _hasPendingPlan = false;
        var appliedCount = 0;

        for (var i = 0; i < _plannedTransfers.Count; i++)
        {
            var transfer = _plannedTransfers[i];
            if (transfer.Amount <= 0)
                continue;

            // Verify connection still exists with the same endpoints.
            if (!_connectionIndexById.TryGetValue(transfer.ConnectionId, out var connIdx))
                continue;

            var conn = _connections[connIdx];
            // A recreated connection has no tentative amount, even when all IDs match.
            if (conn.TentativeAmount != transfer.Amount ||
                conn.FromNodeId != transfer.FromNodeId || conn.ToNodeId != transfer.ToNodeId)
                continue;

            if (!_nodes.TryGetValue(transfer.FromNodeId, out var from) ||
                !_nodes.TryGetValue(transfer.ToNodeId, out var to))
                continue;

            var headroom = to.Capacity - to.Stock;
            var actual = Math.Min(transfer.Amount, Math.Min(from.Stock, headroom));
            if (actual <= 0)
                continue;

            from.Stock -= actual;
            to.Stock += actual;
            appliedCount++;
        }

        _plannedTransfers.Clear();
        return appliedCount;
    }

    /// <summary>Convenience method executing <see cref="PlanStep"/> followed immediately by <see cref="ApplyPlannedStep"/>.</summary>
    public int Step()
    {
        PlanStep();
        return ApplyPlannedStep();
    }

    /// <summary>Captures a deterministic snapshot of all nodes and connections.</summary>
    public ResourceTransferNetworkSnapshot CaptureSnapshot()
    {
        var nodes = new ResourceNodeSnapshot[_nodes.Count];
        var idx = 0;
        foreach (var n in _nodes.Values)
        {
            nodes[idx++] = new ResourceNodeSnapshot(
                n.NodeId, n.Stock, n.Capacity, n.MaxInputPerStep, n.MaxOutputPerStep);
        }
        Array.Sort(nodes, static (a, b) => a.NodeId.CompareTo(b.NodeId));

        EnsureConnectionsSorted();
        var conns = new ResourceConnectionSnapshot[_connections.Count];
        for (var i = 0; i < _connections.Count; i++)
        {
            var c = _connections[i];
            conns[i] = new ResourceConnectionSnapshot(c.ConnectionId, c.FromNodeId, c.ToNodeId, c.CapacityPerStep);
        }

        return new ResourceTransferNetworkSnapshot(nodes, conns);
    }

    /// <summary>Restores nodes and connections from a previously captured snapshot.</summary>
    public void Restore(ResourceTransferNetworkSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(snapshot.Nodes);
        ArgumentNullException.ThrowIfNull(snapshot.Connections);

        // Validate before mutating.
        var nodeIds = new HashSet<int>(snapshot.Nodes.Length);
        for (var i = 0; i < snapshot.Nodes.Length; i++)
        {
            var n = snapshot.Nodes[i];
            ArgumentOutOfRangeException.ThrowIfNegative(n.Capacity);
            ArgumentOutOfRangeException.ThrowIfNegative(n.Stock);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(n.Stock, n.Capacity);
            ArgumentOutOfRangeException.ThrowIfNegative(n.MaxInputPerStep);
            ArgumentOutOfRangeException.ThrowIfNegative(n.MaxOutputPerStep);
            if (!nodeIds.Add(n.NodeId))
                throw new ArgumentException($"Duplicate node ID {n.NodeId} in snapshot.", nameof(snapshot));
        }

        var connIds = new HashSet<int>(snapshot.Connections.Length);
        for (var i = 0; i < snapshot.Connections.Length; i++)
        {
            var c = snapshot.Connections[i];
            if (!connIds.Add(c.ConnectionId))
                throw new ArgumentException($"Duplicate connection ID {c.ConnectionId} in snapshot.", nameof(snapshot));
            if (c.FromNodeId == c.ToNodeId)
                throw new ArgumentException($"Connection {c.ConnectionId} is a self-loop.", nameof(snapshot));
            if (!nodeIds.Contains(c.FromNodeId) || !nodeIds.Contains(c.ToNodeId))
                throw new ArgumentException($"Connection {c.ConnectionId} references an unknown node.", nameof(snapshot));
            ArgumentOutOfRangeException.ThrowIfNegative(c.CapacityPerStep);
        }

        Clear();
        for (var i = 0; i < snapshot.Nodes.Length; i++)
        {
            var n = snapshot.Nodes[i];
            AddNode(n.NodeId, n.Capacity, n.Stock, n.MaxInputPerStep, n.MaxOutputPerStep);
        }
        for (var i = 0; i < snapshot.Connections.Length; i++)
        {
            var c = snapshot.Connections[i];
            AddConnection(c.ConnectionId, c.FromNodeId, c.ToNodeId, c.CapacityPerStep);
        }
    }

    public void Clear()
    {
        _nodes.Clear();
        _connectionIndexById.Clear();
        _connections.Clear();
        _plannedTransfers.Clear();
        _connectionsSorted = true;
        _hasPendingPlan = false;
    }

    private void DistributeProportionally(int start, int end, Int128 totalDemand, Int128 budget)
    {
        Int128 allocated = 0;
        for (var k = start; k < end; k++)
        {
            var c = _connections[k];
            if (c.TentativeAmount <= 0)
                continue;
            var share = (long)(((Int128)c.TentativeAmount * budget) / totalDemand);
            c.TentativeAmount = share;
            _connections[k] = c;
            allocated += share;
        }

        var remainder = budget - allocated;
        for (var k = start; k < end && remainder > 0; k++)
        {
            var c = _connections[k];
            var to = _nodes[c.ToNodeId];
            var destHeadroom = Math.Min(to.Capacity - to.Stock, to.MaxInputPerStep);
            var cap = Math.Min(c.CapacityPerStep, destHeadroom);
            if (c.TentativeAmount < cap)
            {
                c.TentativeAmount++;
                _connections[k] = c;
                remainder--;
            }
        }
    }

    private void EnsureConnectionsSorted()
    {
        if (_connectionsSorted)
            return;

        _connections.Sort(static (a, b) =>
        {
            var c = a.FromNodeId.CompareTo(b.FromNodeId);
            if (c != 0) return c;
            c = a.ToNodeId.CompareTo(b.ToNodeId);
            if (c != 0) return c;
            return a.ConnectionId.CompareTo(b.ConnectionId);
        });
        RebuildConnectionIndex();
        _connectionsSorted = true;
    }

    private void RebuildConnectionIndex()
    {
        _connectionIndexById.Clear();
        for (var i = 0; i < _connections.Count; i++)
            _connectionIndexById[_connections[i].ConnectionId] = i;
    }

    private NodeEntry RequireNode(int nodeId)
    {
        if (!_nodes.TryGetValue(nodeId, out var node))
            throw new KeyNotFoundException($"Node {nodeId} does not exist.");
        return node;
    }
}
