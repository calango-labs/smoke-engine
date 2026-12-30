using System.Numerics;

namespace Smoke.Navigation;

/// <summary>Kinematic and geometric constraints of a vehicle for directed route planning and following.</summary>
public readonly record struct VehicleNavigationProfile
{
    /// <summary>Overall vehicle width in meters (must fit within segment lane width).</summary>
    public float WidthMeters { get; init; }

    /// <summary>Minimum feasible turning radius in meters.</summary>
    public float MinTurningRadiusMeters { get; init; }

    /// <summary>Maximum cruise speed in meters per second.</summary>
    public float MaxSpeedMetersPerSecond { get; init; }

    /// <summary>Maximum comfortable lateral acceleration in m/s^2 for curvature speed limiting.</summary>
    public float MaxLateralAccelerationMetersPerSecondSquared { get; init; }

    /// <summary>Maximum braking deceleration in m/s^2 used to compute safe stopping distance.</summary>
    public float MaxDecelerationMetersPerSecondSquared { get; init; }

    /// <summary>Maximum number of automatic replanning attempts before commanding a safe stop.</summary>
    public int MaxReplanAttempts { get; init; }

    public static VehicleNavigationProfile DefaultUtility { get; } = new()
    {
        WidthMeters = 2.1f,
        MinTurningRadiusMeters = 5.5f,
        MaxSpeedMetersPerSecond = 20f,
        MaxLateralAccelerationMetersPerSecondSquared = 4.5f,
        MaxDecelerationMetersPerSecondSquared = 7.0f,
        MaxReplanAttempts = 2
    };

    public void Validate()
    {
        if (!float.IsFinite(WidthMeters) || WidthMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(WidthMeters));
        if (!float.IsFinite(MinTurningRadiusMeters) || MinTurningRadiusMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(MinTurningRadiusMeters));
        if (!float.IsFinite(MaxSpeedMetersPerSecond) || MaxSpeedMetersPerSecond <= 0f)
            throw new ArgumentOutOfRangeException(nameof(MaxSpeedMetersPerSecond));
        if (!float.IsFinite(MaxLateralAccelerationMetersPerSecondSquared) || MaxLateralAccelerationMetersPerSecondSquared <= 0f)
            throw new ArgumentOutOfRangeException(nameof(MaxLateralAccelerationMetersPerSecondSquared));
        if (!float.IsFinite(MaxDecelerationMetersPerSecondSquared) || MaxDecelerationMetersPerSecondSquared <= 0f)
            throw new ArgumentOutOfRangeException(nameof(MaxDecelerationMetersPerSecondSquared));
        ArgumentOutOfRangeException.ThrowIfNegative(MaxReplanAttempts);
    }
}

/// <summary>Immutable waypoint node in a <see cref="VehicleRouteGraph"/>.</summary>
public readonly record struct VehicleRouteNode(
    int NodeId,
    Vector3 Position,
    long RegionId = 0);

/// <summary>Directed road/lane segment in a <see cref="VehicleRouteGraph"/>.</summary>
public readonly record struct VehicleRouteSegment(
    int SegmentId,
    int FromNodeId,
    int ToNodeId,
    float LaneWidthMeters,
    float MinCurveRadiusMeters,
    float MaxSpeedMetersPerSecond,
    float LengthMeters,
    long RegionId = 0);

/// <summary>Outcome of a directed vehicle route query.</summary>
public enum VehicleRouteStatus : byte
{
    Found = 0,
    Unreachable = 1,
    InvalidStartOrGoal = 2,
    RegionUnloaded = 3
}

/// <summary>Result of planning a directed route across a <see cref="VehicleRouteGraph"/>.</summary>
public sealed class VehicleRoutePlan
{
    public VehicleRoutePlan(
        VehicleRouteStatus status,
        int[] nodeIds,
        int[] segmentIds,
        float totalLengthMeters)
    {
        Status = status;
        NodeIds = nodeIds;
        SegmentIds = segmentIds;
        TotalLengthMeters = totalLengthMeters;
    }

    public VehicleRouteStatus Status { get; }
    public int[] NodeIds { get; }
    public int[] SegmentIds { get; }
    public float TotalLengthMeters { get; }
    public bool IsValid => Status == VehicleRouteStatus.Found && NodeIds.Length > 0;
}

/// <summary>
/// Directed 3D road/lane network decoupled from physical vehicles. Supports one-way segments,
/// lane width, segment curvature radius, dynamic consumer-supplied blockages, and region streaming residency.
/// </summary>
public sealed class VehicleRouteGraph
{
    private sealed class SegmentRecord
    {
        public VehicleRouteSegment Data;
        public Vector3 DirectionXZ;
        public bool IsBlocked;
    }

    private readonly Dictionary<int, VehicleRouteNode> _nodes = new();
    private readonly Dictionary<int, SegmentRecord> _segments = new();
    private readonly Dictionary<int, List<int>> _outgoing = new();
    private readonly HashSet<long> _unloadedRegions = new();

    public int NodeCount => _nodes.Count;
    public int SegmentCount => _segments.Count;

    /// <summary>Adds a directed-network node at a 3D world position.</summary>
    public void AddNode(int nodeId, Vector3 position, long regionId = 0)
    {
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
            throw new ArgumentOutOfRangeException(nameof(position), "Node position must be finite.");
        if (_nodes.ContainsKey(nodeId))
            throw new ArgumentException($"Node {nodeId} already exists.", nameof(nodeId));

        _nodes.Add(nodeId, new VehicleRouteNode(nodeId, position, regionId));
        _outgoing.Add(nodeId, new List<int>(2));
    }

    /// <summary>Adds a one-way directed segment from <paramref name="fromNodeId"/> to <paramref name="toNodeId"/>.</summary>
    public void AddSegment(
        int segmentId,
        int fromNodeId,
        int toNodeId,
        float laneWidthMeters,
        float minCurveRadiusMeters = float.PositiveInfinity,
        float maxSpeedMetersPerSecond = 25f,
        long regionId = 0)
    {
        if (_segments.ContainsKey(segmentId))
            throw new ArgumentException($"Segment {segmentId} already exists.", nameof(segmentId));
        if (fromNodeId == toNodeId)
            throw new ArgumentException("Self-loop segments are not permitted.", nameof(toNodeId));
        if (!_nodes.TryGetValue(fromNodeId, out var fromNode))
            throw new KeyNotFoundException($"Start node {fromNodeId} does not exist.");
        if (!_nodes.TryGetValue(toNodeId, out var toNode))
            throw new KeyNotFoundException($"End node {toNodeId} does not exist.");
        if (!float.IsFinite(laneWidthMeters) || laneWidthMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(laneWidthMeters));
        if (float.IsNaN(minCurveRadiusMeters) || minCurveRadiusMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(minCurveRadiusMeters));
        if (!float.IsFinite(maxSpeedMetersPerSecond) || maxSpeedMetersPerSecond <= 0f)
            throw new ArgumentOutOfRangeException(nameof(maxSpeedMetersPerSecond));

        var delta = toNode.Position - fromNode.Position;
        var length = delta.Length();
        if (length <= 1e-4f)
            throw new ArgumentException("Segment endpoints must be distinct in 3D space.", nameof(toNodeId));

        var flat = new Vector3(delta.X, 0f, delta.Z);
        var flatLen = flat.Length();
        var dirXZ = flatLen > 1e-5f ? flat / flatLen : Vector3.Normalize(delta);

        var seg = new VehicleRouteSegment(
            segmentId,
            fromNodeId,
            toNodeId,
            laneWidthMeters,
            minCurveRadiusMeters,
            maxSpeedMetersPerSecond,
            length,
            regionId);

        _segments.Add(segmentId, new SegmentRecord
        {
            Data = seg,
            DirectionXZ = dirXZ,
            IsBlocked = false
        });
        _outgoing[fromNodeId].Add(segmentId);
    }

    /// <summary>Marks a segment as blocked or unblocked (consumer-supplied obstacle/closure).</summary>
    public bool SetSegmentBlocked(int segmentId, bool isBlocked)
    {
        if (!_segments.TryGetValue(segmentId, out var record))
            return false;
        record.IsBlocked = isBlocked;
        return true;
    }

    /// <summary>Returns whether a segment is currently marked blocked.</summary>
    public bool IsSegmentBlocked(int segmentId) =>
        _segments.TryGetValue(segmentId, out var record) && record.IsBlocked;

    /// <summary>Marks a streamed world region as loaded or unloaded.</summary>
    public void SetRegionLoaded(long regionId, bool isLoaded)
    {
        if (isLoaded)
            _unloadedRegions.Remove(regionId);
        else
            _unloadedRegions.Add(regionId);
    }

    /// <summary>Returns whether a region is currently loaded (default true).</summary>
    public bool IsRegionLoaded(long regionId) => !_unloadedRegions.Contains(regionId);

    public bool TryGetNode(int nodeId, out VehicleRouteNode node) => _nodes.TryGetValue(nodeId, out node);

    public bool TryGetSegment(int segmentId, out VehicleRouteSegment segment)
    {
        if (_segments.TryGetValue(segmentId, out var record))
        {
            segment = record.Data;
            return true;
        }
        segment = default;
        return false;
    }

    /// <summary>Returns whether a segment is currently loaded, unblocked, and geometrically navigable by <paramref name="profile"/>.</summary>
    public bool IsSegmentTraversable(int segmentId, in VehicleNavigationProfile profile)
    {
        if (!_segments.TryGetValue(segmentId, out var record))
            return false;
        if (record.IsBlocked)
            return false;
        if (!IsRegionLoaded(record.Data.RegionId))
            return false;

        var fromNode = _nodes[record.Data.FromNodeId];
        var toNode = _nodes[record.Data.ToNodeId];
        if (!IsRegionLoaded(fromNode.RegionId) || !IsRegionLoaded(toNode.RegionId))
            return false;

        if (record.Data.LaneWidthMeters < profile.WidthMeters)
            return false;
        if (record.Data.MinCurveRadiusMeters < profile.MinTurningRadiusMeters)
            return false;

        return true;
    }

    internal bool TryGetSegmentDirectionXZ(int segmentId, out Vector3 directionXZ)
    {
        if (_segments.TryGetValue(segmentId, out var record))
        {
            directionXZ = record.DirectionXZ;
            return true;
        }
        directionXZ = default;
        return false;
    }

    internal IReadOnlyList<int> GetOutgoingSegments(int nodeId) => _outgoing[nodeId];
}

/// <summary>
/// Directed A* route planner operating on a <see cref="VehicleRouteGraph"/> without any dependency
/// on physical vehicle instances. Enforces one-way directionality, lane width, segment curvature,
/// junction turning-radius feasibility, dynamic blockages, and region residency.
/// </summary>
public sealed class VehicleRoutePlanner
{
    private readonly record struct SearchState(int NodeId, int? IncomingSegmentId);

    /// <summary>
    /// Plans a directed route from <paramref name="startNodeId"/> to <paramref name="goalNodeId"/>
    /// respecting <paramref name="profile"/>.
    /// </summary>
    public VehicleRoutePlan PlanRoute(
        VehicleRouteGraph graph,
        int startNodeId,
        int goalNodeId,
        in VehicleNavigationProfile profile,
        Vector3? initialForward = null) =>
        PlanRouteCore(graph, startNodeId, goalNodeId, profile, initialForward, null);

    internal VehicleRoutePlan PlanContinuation(
        VehicleRouteGraph graph, in VehicleRouteSegment incoming, int goalNodeId,
        in VehicleNavigationProfile profile) =>
        PlanRouteCore(graph, incoming.ToNodeId, goalNodeId, profile, null, incoming.SegmentId);

    private static VehicleRoutePlan PlanRouteCore(
        VehicleRouteGraph graph, int startNodeId, int goalNodeId,
        in VehicleNavigationProfile profile, Vector3? initialForward, int? incomingSegmentId)
    {
        ArgumentNullException.ThrowIfNull(graph);
        profile.Validate();

        if (!graph.TryGetNode(startNodeId, out var startNode) ||
            !graph.TryGetNode(goalNodeId, out var goalNode))
        {
            return new VehicleRoutePlan(VehicleRouteStatus.InvalidStartOrGoal, [], [], 0f);
        }

        if (!graph.IsRegionLoaded(startNode.RegionId) || !graph.IsRegionLoaded(goalNode.RegionId))
            return new VehicleRoutePlan(VehicleRouteStatus.RegionUnloaded, [], [], 0f);

        if (startNodeId == goalNodeId)
            return new VehicleRoutePlan(VehicleRouteStatus.Found, [startNodeId], [], 0f);

        Vector3? normalizedInitialForward = null;
        if (initialForward is { } fwd)
        {
            var flat = new Vector3(fwd.X, 0f, fwd.Z);
            if (flat.LengthSquared() > 1e-6f)
                normalizedInitialForward = Vector3.Normalize(flat);
        }

        var open = new PriorityQueue<SearchState, float>();
        var gScore = new Dictionary<SearchState, float>();
        var cameFrom = new Dictionary<SearchState, (SearchState Prev, int SegmentId)>();

        var startState = new SearchState(startNodeId, incomingSegmentId);
        gScore[startState] = 0f;
        open.Enqueue(startState, Vector3.Distance(startNode.Position, goalNode.Position));

        SearchState? foundGoal = null;

        while (open.TryDequeue(out var current, out _))
        {
            if (current.NodeId == goalNodeId)
            {
                foundGoal = current;
                break;
            }

            var currentG = gScore[current];
            var outgoing = graph.GetOutgoingSegments(current.NodeId);

            for (var i = 0; i < outgoing.Count; i++)
            {
                var segId = outgoing[i];
                if (!graph.IsSegmentTraversable(segId, in profile))
                    continue;
                if (!graph.TryGetSegment(segId, out var seg) ||
                    !graph.TryGetSegmentDirectionXZ(segId, out var outDir))
                    continue;

                if (!IsJunctionTurnFeasible(graph, current.IncomingSegmentId, seg, outDir, in profile, normalizedInitialForward))
                    continue;

                var nextState = new SearchState(seg.ToNodeId, segId);
                var tentativeG = currentG + seg.LengthMeters;

                if (!gScore.TryGetValue(nextState, out var existingG) || tentativeG < existingG)
                {
                    gScore[nextState] = tentativeG;
                    cameFrom[nextState] = (current, segId);
                    graph.TryGetNode(seg.ToNodeId, out var nextNode);
                    var h = Vector3.Distance(nextNode.Position, goalNode.Position);
                    open.Enqueue(nextState, tentativeG + h);
                }
            }
        }

        if (foundGoal is not { } goalState)
            return new VehicleRoutePlan(VehicleRouteStatus.Unreachable, [], [], 0f);

        var nodes = new List<int>();
        var segments = new List<int>();
        var cursor = goalState;
        while (cameFrom.TryGetValue(cursor, out var step))
        {
            nodes.Add(cursor.NodeId);
            segments.Add(step.SegmentId);
            cursor = step.Prev;
        }
        nodes.Add(startNodeId);
        nodes.Reverse();
        segments.Reverse();

        return new VehicleRoutePlan(
            VehicleRouteStatus.Found,
            nodes.ToArray(),
            segments.ToArray(),
            gScore[goalState]);
    }

    /// <summary>
    /// Evaluates whether turning from the incoming segment (or initial heading) into <paramref name="nextSegment"/>
    /// fits within <see cref="VehicleNavigationProfile.MinTurningRadiusMeters"/>.
    /// </summary>
    private static bool IsJunctionTurnFeasible(
        VehicleRouteGraph graph,
        int? incomingSegmentId,
        in VehicleRouteSegment nextSegment,
        Vector3 outDirXZ,
        in VehicleNavigationProfile profile,
        Vector3? initialForwardXZ)
    {
        Vector3 inDirXZ;
        float availableTangentLength;

        if (incomingSegmentId is int previousId)
        {
            if (!graph.TryGetSegment(previousId, out var prevSeg) ||
                !graph.TryGetSegmentDirectionXZ(previousId, out inDirXZ))
                return false;

            // Maximum circular fillet radius inscribed inside half the shorter adjacent segment:
            // R = L / tan(theta / 2).
            availableTangentLength = MathF.Min(prevSeg.LengthMeters, nextSegment.LengthMeters) * 0.5f;
        }
        else if (initialForwardXZ is { } initFwd)
        {
            inDirXZ = initFwd;
            availableTangentLength = nextSegment.LengthMeters * 0.5f;
        }
        else
        {
            return true;
        }

        var dot = Math.Clamp(Vector3.Dot(inDirXZ, outDirXZ), -1f, 1f);
        var turnAngle = MathF.Acos(dot);
        if (turnAngle < 1e-3f)
            return true;

        // Sharp reversal (> ~150 degrees) is infeasible without an explicit wide-radius turnaround.
        if (turnAngle > 2.6179939f)
            return false;

        var tanHalf = MathF.Tan(turnAngle * 0.5f);
        if (tanHalf <= 1e-5f)
            return true;

        var availableRadius = availableTangentLength / tanHalf;
        return availableRadius >= profile.MinTurningRadiusMeters;
    }
}
