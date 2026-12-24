namespace Smoke.Navigation;

/// <summary>Shortest paths over a fixed directed graph with caller-supplied edge costs. Negative costs close an edge.</summary>
/// <remarks>One logical owner supplies start nodes, then calls <see cref="Find"/>. Equal-cost candidates are settled in node order.</remarks>
public sealed class GraphRouteSearch
{
    private readonly int[] _offsets;
    private readonly int[] _targets;
    private readonly int[] _costs;
    private readonly int[] _parents;
    private readonly int[] _initialCosts;
    private readonly PriorityQueue<int, long> _open;

    public GraphRouteSearch(ReadOnlySpan<int> offsets, ReadOnlySpan<int> targets)
    {
        if (offsets.Length < 2 || offsets[0] != 0 || offsets[^1] != targets.Length)
            throw new ArgumentException("Graph offsets must cover every edge.", nameof(offsets));
        for (var index = 1; index < offsets.Length; index++)
            if (offsets[index] < offsets[index - 1])
                throw new ArgumentException("Graph offsets must be in node order.", nameof(offsets));
        var count = offsets.Length - 1;
        foreach (var target in targets)
            if ((uint)target >= (uint)count)
                throw new ArgumentOutOfRangeException(nameof(targets));

        _offsets = offsets.ToArray();
        _targets = targets.ToArray();
        _costs = new int[count];
        _parents = new int[count];
        _initialCosts = new int[count];
        _open = new PriorityQueue<int, long>(count);
        Reset();
    }

    public void Reset()
    {
        _costs.AsSpan().Fill(int.MaxValue);
        _open.Clear();
    }

    public void AddStart(int node, int cost = 0)
    {
        ValidateNode(node);
        ArgumentOutOfRangeException.ThrowIfNegative(cost);
        if (cost >= _costs[node])
            return;
        _costs[node] = _initialCosts[node] = cost;
        _parents[node] = node;
        _open.Enqueue(node, Priority(node, cost));
    }

    public int[]? Find(int goal, ReadOnlySpan<int> edgeCosts, out int initialCost)
    {
        ValidateNode(goal);
        if (edgeCosts.Length != _targets.Length)
            throw new ArgumentException("A cost is required for each graph edge.", nameof(edgeCosts));
        while (_open.TryDequeue(out var node, out var priority))
        {
            var cost = _costs[node];
            if (priority != Priority(node, cost))
                continue;
            if (node == goal)
            {
                var length = 1;
                var start = goal;
                while (_parents[start] != start)
                {
                    start = _parents[start];
                    length++;
                }
                initialCost = _initialCosts[start];
                var route = new int[length];
                for (var index = length - 1; index >= 0; index--, node = _parents[node])
                    route[index] = node;
                return route;
            }

            for (var edge = _offsets[node]; edge < _offsets[node + 1]; edge++)
            {
                var edgeCost = edgeCosts[edge];
                var target = _targets[edge];
                if (edgeCost < 0 || (long)cost + edgeCost >= _costs[target])
                    continue;
                var candidate = cost + edgeCost;
                _costs[target] = candidate;
                _parents[target] = node;
                _open.Enqueue(target, Priority(target, candidate));
            }
        }
        initialCost = -1;
        return null;
    }

    private long Priority(int node, int cost) => (long)cost * _costs.Length + node;

    private void ValidateNode(int node)
    {
        if ((uint)node >= (uint)_costs.Length)
            throw new ArgumentOutOfRangeException(nameof(node));
    }
}
