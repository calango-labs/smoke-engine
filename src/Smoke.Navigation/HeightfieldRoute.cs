using System.Numerics;

namespace Smoke.Navigation;

/// <summary>Follows a local route and rebuilds it from the current cell when its destination or obstacle revision changes.</summary>
public sealed class HeightfieldRoute
{
    private readonly List<NavigationCell> _path = [];
    private NavigationCell? _goal;
    private long _revision;
    private int _waypoint;

    public bool IsReachable => _path.Count > 0;

    public bool Replan(NavigationCell start, NavigationCell goal, long revision, ReadOnlySpan<ulong> surfaces,
        ReadOnlySpan<ulong> blocked, ReadOnlySpan<byte> heights, HeightfieldScratch scratch)
    {
        if (_goal == goal && _revision == revision)
            return false;
        if (surfaces.Length != HeightfieldLayout.MaskWords || blocked.Length != HeightfieldLayout.MaskWords ||
            heights.Length != HeightfieldLayout.CellCount)
            throw new ArgumentException("A route needs one complete layered heightfield tile.");
        Span<ulong> effective = stackalloc ulong[HeightfieldLayout.MaskWords];
        HeightfieldLayout.CombineKeepingStart(surfaces, blocked, start, effective);
        HeightfieldSearch.FindPath(effective, heights, start, goal, scratch, _path);
        _goal = goal;
        _revision = revision;
        _waypoint = 0;
        return true;
    }

    public NavigationCell? NextWaypoint(Vector2 position, float arrivalRadius)
    {
        if (!float.IsFinite(arrivalRadius) || arrivalRadius <= 0)
            throw new ArgumentOutOfRangeException(nameof(arrivalRadius));
        while (_waypoint < _path.Count)
        {
            var cell = _path[_waypoint];
            if (Vector2.DistanceSquared(position, new Vector2(cell.X, cell.Y)) > arrivalRadius * arrivalRadius)
                return cell;
            _waypoint++;
        }
        return null;
    }
}
