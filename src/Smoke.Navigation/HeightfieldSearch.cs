namespace Smoke.Navigation;

/// <summary>Reusable search scratch buffers for one logical caller (zero steady-state allocations).</summary>
public sealed class HeightfieldScratch
{
    public const int BucketCount = HeightfieldLayout.MaxStep + 2;
    public const int BucketCapacity = 4 * HeightfieldLayout.CellCount;

    public int[] Costs { get; } = new int[HeightfieldLayout.CellCount];
    public int[] Parents { get; } = new int[HeightfieldLayout.CellCount];
    public PriorityQueue<int, int> Open { get; } = new(HeightfieldLayout.CellCount);
    public int[] Buckets { get; } = new int[BucketCount * BucketCapacity];
    public List<NavigationCell> Path { get; } = new(HeightfieldLayout.CellCount);
    public List<int> PathCosts { get; } = new(HeightfieldLayout.CellCount);
}

/// <summary>Deterministic A* and Dial's shortest-path search over a layered heightfield tile.</summary>
public static class HeightfieldSearch
{
    private static ReadOnlySpan<int> DirectionX => [1, 0, -1, 0];
    private static ReadOnlySpan<int> DirectionY => [0, 1, 0, -1];

    public static int StepCost(int fromHeight, int toHeight)
    {
        var rise = Math.Abs(toHeight - fromHeight);
        return rise <= HeightfieldLayout.MaxStep ? 1 + rise : -1;
    }

    public static bool IsWalkable(ReadOnlySpan<ulong> walkable, NavigationCell cell) =>
        HeightfieldLayout.InRange(cell) && HeightfieldLayout.IsSet(walkable, HeightfieldLayout.Index(cell));

    public static int Neighbor(ReadOnlySpan<ulong> walkable, ReadOnlySpan<byte> heights, int x, int y, int height, out int cost)
    {
        cost = -1;
        if ((uint)x >= HeightfieldLayout.Size || (uint)y >= HeightfieldLayout.Size)
            return -1;
        for (var level = 0; level < HeightfieldLayout.MaxLevels; level++)
        {
            var index = HeightfieldLayout.Index(x, y, level);
            if (!HeightfieldLayout.IsSet(walkable, index))
                continue;
            cost = StepCost(height, heights[index]);
            if (cost > 0)
                return index;
        }
        cost = -1;
        return -1;
    }

    /// <summary>A* with deterministic tie-breaking. Equal inputs produce equal paths.</summary>
    public static int FindPath(ReadOnlySpan<ulong> walkable, ReadOnlySpan<byte> heights, NavigationCell start, NavigationCell goal,
        HeightfieldScratch scratch, List<NavigationCell>? path, List<int>? pathCosts = null)
    {
        path?.Clear();
        pathCosts?.Clear();
        if (!IsWalkable(walkable, start) || !IsWalkable(walkable, goal))
            return -1;

        var startIndex = HeightfieldLayout.Index(start);
        var goalIndex = HeightfieldLayout.Index(goal);
        var costs = scratch.Costs;
        var parents = scratch.Parents;
        var open = scratch.Open;
        costs.AsSpan().Fill(int.MaxValue);
        open.Clear();
        costs[startIndex] = 0;
        parents[startIndex] = startIndex;
        open.Enqueue(startIndex, Priority(0, start, goal));

        while (open.TryDequeue(out var current, out var priority))
        {
            var cost = costs[current];
            var cell = HeightfieldLayout.Cell(current);
            if (priority != Priority(cost, cell, goal))
                continue;
            if (current == goalIndex)
            {
                if (path is not null)
                    BuildPath(parents, costs, startIndex, goalIndex, path, pathCosts);
                return cost;
            }

            var height = heights[current];
            for (var direction = 0; direction < 4; direction++)
            {
                var next = Neighbor(walkable, heights, cell.X + DirectionX[direction], cell.Y + DirectionY[direction], height, out var step);
                if (next < 0 || cost + step >= costs[next])
                    continue;
                costs[next] = cost + step;
                parents[next] = current;
                open.Enqueue(next, Priority(cost + step, HeightfieldLayout.Cell(next), goal));
            }
        }
        return -1;
    }

    /// <summary>Dial's bucketed Dijkstra computing cheapest costs from <paramref name="start"/> to every surface.</summary>
    public static void Distances(ReadOnlySpan<ulong> walkable, ReadOnlySpan<byte> heights, NavigationCell start, Span<int> distances,
        HeightfieldScratch scratch)
    {
        distances.Fill(-1);
        if (!IsWalkable(walkable, start))
            return;

        var buckets = scratch.Buckets;
        Span<int> counts = stackalloc int[HeightfieldScratch.BucketCount];
        var startIndex = HeightfieldLayout.Index(start);
        distances[startIndex] = 0;
        buckets[0] = startIndex;
        counts[0] = 1;
        var pending = 1;
        for (var cost = 0; pending > 0; cost++)
        {
            var bucket = cost % HeightfieldScratch.BucketCount;
            var offset = bucket * HeightfieldScratch.BucketCapacity;
            for (var entry = 0; entry < counts[bucket]; entry++)
            {
                var current = buckets[offset + entry];
                pending--;
                if (distances[current] != cost)
                    continue;
                var cell = HeightfieldLayout.Cell(current);
                int height = heights[current];
                for (var direction = 0; direction < 4; direction++)
                {
                    var next = Neighbor(walkable, heights, cell.X + DirectionX[direction], cell.Y + DirectionY[direction], height, out var step);
                    if (next < 0 || distances[next] >= 0 && distances[next] <= cost + step)
                        continue;
                    distances[next] = cost + step;
                    var target = (cost + step) % HeightfieldScratch.BucketCount;
                    buckets[target * HeightfieldScratch.BucketCapacity + counts[target]++] = next;
                    pending++;
                }
            }
            counts[bucket] = 0;
        }
    }

    private static int Priority(int cost, NavigationCell cell, NavigationCell goal)
    {
        var estimate = Math.Abs(goal.X - cell.X) + Math.Abs(goal.Y - cell.Y);
        return (cost + estimate) * HeightfieldLayout.CellCount + estimate;
    }

    private static void BuildPath(int[] parents, int[] costs, int startIndex, int goalIndex, List<NavigationCell> path, List<int>? pathCosts)
    {
        for (var index = goalIndex; ; index = parents[index])
        {
            path.Add(HeightfieldLayout.Cell(index));
            pathCosts?.Add(costs[index]);
            if (index == startIndex)
                break;
        }
        path.Reverse();
        pathCosts?.Reverse();
    }
}
