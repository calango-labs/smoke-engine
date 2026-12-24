namespace Smoke.AI;

/// <summary>Bit masks describe required facts and the facts added or removed by an action.</summary>
public readonly record struct GoalAction(uint Requires, uint Adds, uint Removes, float Cost);

/// <summary>Depth-limited forward search. Execute the first action and replan from observed facts.</summary>
public static class GoalPlanner
{
    /// <returns>Index of the first action in the cheapest complete plan found, or -1 if none is needed or found.</returns>
    public static int FirstAction(uint facts, uint goal, ReadOnlySpan<GoalAction> actions, int depth, int expansionBudget)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(depth, 8);
        if ((facts & goal) == goal)
            return -1;
        var best = -1;
        var bestCost = float.PositiveInfinity;
        Search(facts, goal, actions, depth, ref expansionBudget, -1, 0f, ref best, ref bestCost);
        return best;
    }

    private static void Search(uint facts, uint goal, ReadOnlySpan<GoalAction> actions, int depth,
        ref int remaining, int first, float cost, ref int best, ref float bestCost)
    {
        if (depth <= 0)
            return;
        for (var i = 0; i < actions.Length && remaining > 0; i++)
        {
            ref readonly var action = ref actions[i];
            if ((facts & action.Requires) != action.Requires || !(action.Cost >= 0f))
                continue;
            var next = (facts & ~action.Removes) | action.Adds;
            var total = cost + action.Cost;
            if (next == facts || total >= bestCost)
                continue;
            remaining--;
            var start = first < 0 ? i : first;
            if ((next & goal) == goal)
            {
                bestCost = total;
                best = start;
            }
            else
                Search(next, goal, actions, depth - 1, ref remaining, start, total, ref best, ref bestCost);
        }
    }
}
