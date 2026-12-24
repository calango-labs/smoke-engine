namespace Smoke.Navigation;

/// <summary>Multi-source flow for a uniform, unobstructed region grid. Each step crosses one shared edge.</summary>
public sealed class RegionFlowField
{
    private readonly NavigationGrid _grid;
    private readonly int[] _distance;
    private readonly int[] _next;

    public RegionFlowField(NavigationGrid grid)
    {
        _grid = grid;
        _distance = new int[grid.RegionCount];
        _next = new int[grid.RegionCount];
        Clear();
    }

    public void Clear() => Array.Fill(_distance, int.MaxValue);

    /// <summary>Influence is bounded on both axes. Equal distances keep the first registered destination.</summary>
    public void AddDestination(int destination, int radius)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(radius);
        var (tx, ty) = _grid.GetCoordinates(destination);
        radius = Math.Min(radius, Math.Max(_grid.Width, _grid.Height));
        for (var y = Math.Max(0, ty - radius); y <= Math.Min(_grid.Height - 1, ty + radius); y++)
        for (var x = Math.Max(0, tx - radius); x <= Math.Min(_grid.Width - 1, tx + radius); x++)
        {
            var index = y * _grid.Width + x;
            var dx = tx - x;
            var dy = ty - y;
            var cost = Math.Abs(dx) + Math.Abs(dy);
            if (cost >= _distance[index])
                continue;
            _distance[index] = cost;
            _next[index] = index + (Math.Abs(dx) >= Math.Abs(dy) ? Math.Sign(dx) : Math.Sign(dy) * _grid.Width);
        }
    }

    public bool TryGetStep(int origin, out int next)
    {
        _grid.ValidateRegion(origin);
        if (_distance[origin] is 0 or int.MaxValue)
        {
            next = origin;
            return false;
        }
        next = _next[origin];
        return true;
    }
}
