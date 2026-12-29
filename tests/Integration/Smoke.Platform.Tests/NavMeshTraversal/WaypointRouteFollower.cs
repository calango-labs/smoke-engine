using System.Numerics;

namespace Smoke.Platform.Tests.NavMeshTraversal;

/// <summary>
/// Per-step steering and route-progress sample computed from an observed 3D feet position.
/// Value type to keep per-step updates allocation-free.
/// </summary>
internal readonly record struct RouteSteeringSample(
    Vector3 DesiredHorizontalDirection,
    float ProjectedProgressMeters,
    float MonotonicProgressMeters,
    float RemainingRouteMeters,
    int ActiveSegmentIndex,
    bool ReachedTerminalWaypoint,
    bool HasActivePlan);

/// <summary>
/// Reusable, allocation-free 3D waypoint-polyline follower.
/// Independent of <see cref="Smoke.Game"/>, physics, testing, and inspection so it can be shared
/// across layouts and promoted to <c>Smoke.Navigation</c> if a production caller requires it.
/// </summary>
internal sealed class WaypointRouteFollower
{
    public const int DefaultCapacity = 256;
    private const float MinSegmentLengthSquared = 1e-4f;

    private readonly Vector3[] _waypoints;
    private readonly float[] _cumulativeLengths;

    private int _count;
    private int _planGeneration;
    private int _segmentIndex;
    private float _totalLength;
    private float _projectedProgress;
    private float _monotonicProgress;
    private bool _reachedTerminal;

    public WaypointRouteFollower(int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _waypoints = new Vector3[capacity];
        _cumulativeLengths = new float[capacity];
    }

    public int Capacity => _waypoints.Length;
    public int WaypointCount => _count;
    public int PlanGeneration => _planGeneration;
    public int ActiveSegmentIndex => _segmentIndex;
    public float TotalRouteLengthMeters => _totalLength;
    public float ProjectedProgressMeters => _projectedProgress;
    public float MonotonicProgressMeters => _monotonicProgress;
    public float RemainingRouteMeters => MathF.Max(0f, _totalLength - _projectedProgress);
    public bool HasActivePlan => _count > 0;
    public bool ReachedTerminalWaypoint => _reachedTerminal;

    public Vector3 TerminalWaypoint => _count > 0 ? _waypoints[_count - 1] : Vector3.Zero;

    public ReadOnlySpan<Vector3> Waypoints => _waypoints.AsSpan(0, _count);

    public void Clear()
    {
        _count = 0;
        _segmentIndex = 0;
        _totalLength = 0f;
        _projectedProgress = 0f;
        _monotonicProgress = 0f;
        _reachedTerminal = false;
    }

    /// <summary>
    /// Loads a validated waypoint polyline, collapsing duplicate/near-zero segments while
    /// preserving the start and terminal points. Does not allocate.
    /// </summary>
    public void LoadPlan(ReadOnlySpan<Vector3> waypoints, int generation)
    {
        if (waypoints.IsEmpty)
        {
            Clear();
            _planGeneration = generation;
            return;
        }

        if (waypoints.Length > _waypoints.Length)
            throw new ArgumentException($"Waypoint count {waypoints.Length} exceeds follower capacity {_waypoints.Length}.", nameof(waypoints));

        var written = 0;
        _waypoints[written++] = waypoints[0];
        _cumulativeLengths[0] = 0f;

        for (var i = 1; i < waypoints.Length; i++)
        {
            var candidate = waypoints[i];
            var prev = _waypoints[written - 1];
            var distSq = Vector3.DistanceSquared(prev, candidate);
            if (distSq < MinSegmentLengthSquared && i < waypoints.Length - 1)
                continue;

            if (distSq < MinSegmentLengthSquared && written > 1)
            {
                // Replace the penultimate point if the terminal point coincides with it.
                _waypoints[written - 1] = candidate;
                continue;
            }

            if (distSq >= MinSegmentLengthSquared)
            {
                var length = MathF.Sqrt(distSq);
                _waypoints[written] = candidate;
                _cumulativeLengths[written] = _cumulativeLengths[written - 1] + length;
                written++;
            }
        }

        _count = written;
        _planGeneration = generation;
        _segmentIndex = 0;
        _totalLength = _cumulativeLengths[written - 1];
        _projectedProgress = 0f;
        _monotonicProgress = 0f;
        _reachedTerminal = written == 1;
    }

    /// <summary>
    /// Evaluates steering and 3D route progress from the agent's observed feet position.
    /// Advances sequentially along the active segment only when the agent has 3D evidence
    /// of reaching or passing the segment endpoint, preventing branch-jumping across U-turns
    /// or vertical floors.
    /// </summary>
    public RouteSteeringSample Evaluate(
        Vector3 observedFeetPosition,
        float waypointReachRadius = 0.55f,
        float terminalReachRadius = 0.75f,
        float verticalTolerance = 0.9f)
    {
        if (_count == 0)
        {
            return new RouteSteeringSample(
                DesiredHorizontalDirection: Vector3.Zero,
                ProjectedProgressMeters: 0f,
                MonotonicProgressMeters: 0f,
                RemainingRouteMeters: 0f,
                ActiveSegmentIndex: 0,
                ReachedTerminalWaypoint: false,
                HasActivePlan: false);
        }

        if (_count == 1)
        {
            var singleTarget = _waypoints[0];
            var delta = singleTarget - observedFeetPosition;
            var horizDistSq = delta.X * delta.X + delta.Z * delta.Z;
            var verticalOk = MathF.Abs(delta.Y) <= verticalTolerance;
            _reachedTerminal = verticalOk && horizDistSq <= terminalReachRadius * terminalReachRadius;
            var dir = _reachedTerminal || horizDistSq <= 1e-8f
                ? Vector3.Zero
                : NormalizeHorizontal(delta);

            return new RouteSteeringSample(
                DesiredHorizontalDirection: dir,
                ProjectedProgressMeters: 0f,
                MonotonicProgressMeters: 0f,
                RemainingRouteMeters: 0f,
                ActiveSegmentIndex: 0,
                ReachedTerminalWaypoint: _reachedTerminal,
                HasActivePlan: true);
        }

        // Advance sequentially only when the agent is genuinely near the active segment end in 3D,
        // or has crossed the segment end plane while staying close to the corner (handles overshoot/short legs).
        var maxAdvances = _count - 1;
        for (var step = 0; step < maxAdvances && _segmentIndex < _count - 1; step++)
        {
            var segStart = _waypoints[_segmentIndex];
            var segEnd = _waypoints[_segmentIndex + 1];
            var isLastSegment = _segmentIndex == _count - 2;
            var reachRadius = isLastSegment ? terminalReachRadius : waypointReachRadius;

            var toEnd = segEnd - observedFeetPosition;
            var horizDistSq = toEnd.X * toEnd.X + toEnd.Z * toEnd.Z;
            var verticalDist = MathF.Abs(toEnd.Y);

            var reachedEnd = verticalDist <= verticalTolerance && horizDistSq <= reachRadius * reachRadius;
            if (!reachedEnd && !isLastSegment)
            {
                // Check for single-step overshoot past the corner while still in the corner's 3D neighborhood.
                var segVec = segEnd - segStart;
                var segLenSq = segVec.LengthSquared();
                if (segLenSq >= MinSegmentLengthSquared)
                {
                    var t = Vector3.Dot(observedFeetPosition - segStart, segVec) / segLenSq;
                    var cornerNeighborhood = reachRadius * 1.65f;
                    if (t >= 1.0f && verticalDist <= verticalTolerance && horizDistSq <= cornerNeighborhood * cornerNeighborhood)
                        reachedEnd = true;
                }
            }

            if (!reachedEnd)
                break;

            if (isLastSegment)
            {
                _reachedTerminal = true;
                _projectedProgress = _totalLength;
                if (_projectedProgress > _monotonicProgress)
                    _monotonicProgress = _projectedProgress;
                return new RouteSteeringSample(
                    DesiredHorizontalDirection: Vector3.Zero,
                    ProjectedProgressMeters: _projectedProgress,
                    MonotonicProgressMeters: _monotonicProgress,
                    RemainingRouteMeters: 0f,
                    ActiveSegmentIndex: _segmentIndex,
                    ReachedTerminalWaypoint: true,
                    HasActivePlan: true);
            }

            _segmentIndex++;
        }

        // Project onto the active segment [a, b] in 3D to compute route progress.
        var a = _waypoints[_segmentIndex];
        var b = _waypoints[_segmentIndex + 1];
        var ab = b - a;
        var abLenSq = ab.LengthSquared();
        var segProgress = 0f;
        if (abLenSq >= MinSegmentLengthSquared)
        {
            var abLen = MathF.Sqrt(abLenSq);
            var t = Math.Clamp(Vector3.Dot(observedFeetPosition - a, ab) / abLenSq, 0f, 1f);
            segProgress = t * abLen;
        }

        _projectedProgress = _cumulativeLengths[_segmentIndex] + segProgress;
        if (_projectedProgress > _monotonicProgress)
            _monotonicProgress = _projectedProgress;

        var toTarget = b - observedFeetPosition;
        var direction = NormalizeHorizontal(toTarget);

        return new RouteSteeringSample(
            DesiredHorizontalDirection: direction,
            ProjectedProgressMeters: _projectedProgress,
            MonotonicProgressMeters: _monotonicProgress,
            RemainingRouteMeters: MathF.Max(0f, _totalLength - _projectedProgress),
            ActiveSegmentIndex: _segmentIndex,
            ReachedTerminalWaypoint: false,
            HasActivePlan: true);
    }

    private static Vector3 NormalizeHorizontal(Vector3 delta)
    {
        var x = delta.X;
        var z = delta.Z;
        var lenSq = x * x + z * z;
        if (lenSq <= 1e-8f)
            return Vector3.Zero;

        var invLen = 1f / MathF.Sqrt(lenSq);
        return new Vector3(x * invLen, 0f, z * invLen);
    }
}
