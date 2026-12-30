using System.Numerics;

namespace Smoke.Navigation;

/// <summary>Operational state reported by a <see cref="VehicleRouteFollower"/>.</summary>
public enum VehicleFollowState : byte
{
    Idle = 0,
    Following = 1,
    Arrived = 2,
    Replanned = 3,
    StoppedSafely = 4
}

/// <summary>Normalized steering, throttle, and braking command emitted by <see cref="VehicleRouteFollower"/>.</summary>
public readonly record struct VehicleFollowCommand(
    float Steer,
    float Throttle,
    float Brake,
    float TargetSpeedMetersPerSecond,
    VehicleFollowState State,
    int ActiveSegmentIndex,
    int ReplanAttemptsUsed);

/// <summary>
/// Decoupled local route follower that tracks a <see cref="VehicleRoutePlan"/> using pure-pursuit
/// steering, curvature-aware speed limiting, safe braking for dynamic blockages or unloaded regions,
/// and bounded automatic replanning.
/// </summary>
/// <remarks>
/// This controller has zero dependency on <c>Smoke.Physics</c> or <c>VehicleController</c>;
/// callers may drive a kinematic model directly or forward <see cref="VehicleFollowCommand"/>
/// to a physical vehicle controller.
/// </remarks>
public sealed class VehicleRouteFollower
{
    private readonly VehicleRoutePlanner _planner;
    private VehicleRoutePlan? _activePlan;
    private int _goalNodeId;
    private int _activeSegmentIndex;
    private int _replanAttemptsUsed;

    public VehicleRouteFollower(VehicleRoutePlanner? planner = null)
    {
        _planner = planner ?? new VehicleRoutePlanner();
    }

    public VehicleRoutePlan? ActivePlan => _activePlan;
    public int ActiveSegmentIndex => _activeSegmentIndex;
    public int ReplanAttemptsUsed => _replanAttemptsUsed;

    /// <summary>Assigns a new route plan to follow and resets the replan counter.</summary>
    public void SetPlan(VehicleRoutePlan plan, int goalNodeId)
    {
        ArgumentNullException.ThrowIfNull(plan);
        _activePlan = plan;
        _goalNodeId = goalNodeId;
        _activeSegmentIndex = 0;
        _replanAttemptsUsed = 0;
    }

    /// <summary>Clears the active route.</summary>
    public void Clear()
    {
        _activePlan = null;
        _activeSegmentIndex = 0;
        _replanAttemptsUsed = 0;
    }

    /// <summary>
    /// Computes the next local steering/speed command given the vehicle's current pose and speed.
    /// Automatically detects blocked or unloaded segments ahead and executes bounded replanning
    /// or commands a safe stop.
    /// </summary>
    public VehicleFollowCommand ComputeCommand(
        VehicleRouteGraph graph,
        in VehicleNavigationProfile profile,
        Vector3 position,
        Vector3 forward,
        float currentSpeedMetersPerSecond,
        float arrivalRadiusMeters = 1.5f,
        float? dynamicObstacleDistanceMeters = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        profile.Validate();

        if (_activePlan is null || !_activePlan.IsValid)
            return new VehicleFollowCommand(0f, 0f, 1f, 0f, VehicleFollowState.Idle, 0, _replanAttemptsUsed);

        if (_activePlan.SegmentIds.Length == 0)
            return new VehicleFollowCommand(0f, 0f, 1f, 0f, VehicleFollowState.Arrived, 0, _replanAttemptsUsed);

        // Advance active segment index when close enough to the current segment's destination node.
        while (_activeSegmentIndex < _activePlan.SegmentIds.Length)
        {
            var segId = _activePlan.SegmentIds[_activeSegmentIndex];
            if (!graph.TryGetSegment(segId, out var seg) || !graph.TryGetNode(seg.ToNodeId, out var segEnd))
                break;

            var distToEnd = DistanceXZ(position, segEnd.Position);
            if (_activeSegmentIndex == _activePlan.SegmentIds.Length - 1)
            {
                if (distToEnd <= arrivalRadiusMeters)
                {
                    return new VehicleFollowCommand(
                        0f, 0f, 1f, 0f, VehicleFollowState.Arrived, _activeSegmentIndex, _replanAttemptsUsed);
                }
                break;
            }

            if (distToEnd <= MathF.Max(arrivalRadiusMeters, profile.WidthMeters * 0.75f))
                _activeSegmentIndex++;
            else
                break;
        }

        // Verify remaining route segments are still loaded, unblocked, and navigable.
        var routeIntact = true;
        for (var i = _activeSegmentIndex; i < _activePlan.SegmentIds.Length; i++)
        {
            if (!graph.IsSegmentTraversable(_activePlan.SegmentIds[i], in profile))
            {
                routeIntact = false;
                break;
            }
        }

        var replannedThisStep = false;
        if (!routeIntact)
        {
            if (_replanAttemptsUsed < profile.MaxReplanAttempts)
            {
                var currentSegId = _activePlan.SegmentIds[_activeSegmentIndex];
                var replanStartNode = _activePlan.NodeIds[_activeSegmentIndex];
                if (graph.TryGetSegment(currentSegId, out var curSeg) &&
                    graph.IsSegmentTraversable(currentSegId, in profile))
                {
                    // Current segment is still valid; replan from its destination node if possible,
                    // otherwise from its start node.
                    var fromEnd = _planner.PlanRoute(graph, curSeg.ToNodeId, _goalNodeId, in profile, forward);
                    if (fromEnd.IsValid)
                    {
                        var combinedNodes = new int[fromEnd.NodeIds.Length + 1];
                        combinedNodes[0] = curSeg.FromNodeId;
                        Array.Copy(fromEnd.NodeIds, 0, combinedNodes, 1, fromEnd.NodeIds.Length);

                        var combinedSegs = new int[fromEnd.SegmentIds.Length + 1];
                        combinedSegs[0] = currentSegId;
                        Array.Copy(fromEnd.SegmentIds, 0, combinedSegs, 1, fromEnd.SegmentIds.Length);

                        _activePlan = new VehicleRoutePlan(
                            VehicleRouteStatus.Found,
                            combinedNodes,
                            combinedSegs,
                            curSeg.LengthMeters + fromEnd.TotalLengthMeters);
                        _activeSegmentIndex = 0;
                        _replanAttemptsUsed++;
                        replannedThisStep = true;
                    }
                }

                if (!replannedThisStep)
                {
                    var freshPlan = _planner.PlanRoute(graph, replanStartNode, _goalNodeId, in profile, forward);
                    _replanAttemptsUsed++;
                    if (freshPlan.IsValid)
                    {
                        _activePlan = freshPlan;
                        _activeSegmentIndex = 0;
                        replannedThisStep = true;
                    }
                    else
                    {
                        return new VehicleFollowCommand(
                            0f, 0f, 1f, 0f, VehicleFollowState.StoppedSafely, _activeSegmentIndex, _replanAttemptsUsed);
                    }
                }
            }
            else
            {
                return new VehicleFollowCommand(
                    0f, 0f, 1f, 0f, VehicleFollowState.StoppedSafely, _activeSegmentIndex, _replanAttemptsUsed);
            }
        }

        // Dynamic obstacle braking check.
        var speed = MathF.Max(0f, currentSpeedMetersPerSecond);
        var stoppingDistance = (speed * speed) / (2f * profile.MaxDecelerationMetersPerSecondSquared) + 1.5f;
        if (dynamicObstacleDistanceMeters is { } obsDist && obsDist <= stoppingDistance)
        {
            return new VehicleFollowCommand(
                0f, 0f, 1f, 0f, VehicleFollowState.StoppedSafely, _activeSegmentIndex, _replanAttemptsUsed);
        }

        // Compute pure-pursuit target on active segment.
        var activeSegId = _activePlan.SegmentIds[_activeSegmentIndex];
        graph.TryGetSegment(activeSegId, out var activeSeg);
        graph.TryGetNode(activeSeg.FromNodeId, out var fromNode);
        graph.TryGetNode(activeSeg.ToNodeId, out var toNode);

        var segVec = toNode.Position - fromNode.Position;
        var segLenSq = MathF.Max(1e-6f, segVec.LengthSquared());
        var projT = Math.Clamp(Vector3.Dot(position - fromNode.Position, segVec) / segLenSq, 0f, 1f);
        var lookaheadDist = MathF.Max(profile.MinTurningRadiusMeters * 0.6f, speed * 0.6f + 2f);
        var lookaheadT = Math.Clamp(projT + lookaheadDist / MathF.Max(0.1f, activeSeg.LengthMeters), 0f, 1f);
        var targetPoint = Vector3.Lerp(fromNode.Position, toNode.Position, lookaheadT);

        // Steering in XZ plane (right-handed +Y up; positive steer turns right).
        var flatFwd = new Vector3(forward.X, 0f, forward.Z);
        flatFwd = flatFwd.LengthSquared() > 1e-6f ? Vector3.Normalize(flatFwd) : -Vector3.UnitZ;
        var toTarget = new Vector3(targetPoint.X - position.X, 0f, targetPoint.Z - position.Z);
        var distToTarget = toTarget.Length();

        var steer = 0f;
        if (distToTarget > 1e-4f)
        {
            var dirToTarget = toTarget / distToTarget;
            var crossY = flatFwd.X * dirToTarget.Z - flatFwd.Z * dirToTarget.X;
            var dot = Math.Clamp(Vector3.Dot(flatFwd, dirToTarget), -1f, 1f);
            var signedAngle = MathF.Atan2(crossY, dot);
            // Right-handed +Y up: turning right rotates clockwise around +Y (positive crossY = flatFwd.X*dir.Z - flatFwd.Z*dir.X).
            var curvature = 2f * MathF.Sin(signedAngle) / MathF.Max(1f, distToTarget);
            steer = Math.Clamp(curvature * profile.MinTurningRadiusMeters, -1f, 1f);
        }

        // Speed limit from profile, segment max speed, curvature, and remaining distance to goal.
        var targetSpeed = MathF.Min(profile.MaxSpeedMetersPerSecond, activeSeg.MaxSpeedMetersPerSecond);
        if (float.IsFinite(activeSeg.MinCurveRadiusMeters))
        {
            var curveSpeed = MathF.Sqrt(profile.MaxLateralAccelerationMetersPerSecondSquared * activeSeg.MinCurveRadiusMeters);
            targetSpeed = MathF.Min(targetSpeed, curveSpeed);
        }

        if (_activeSegmentIndex == _activePlan.SegmentIds.Length - 1)
        {
            var distToGoal = MathF.Max(0f, DistanceXZ(position, toNode.Position) - arrivalRadiusMeters * 0.5f);
            var approachSpeed = MathF.Sqrt(2f * profile.MaxDecelerationMetersPerSecondSquared * distToGoal);
            targetSpeed = MathF.Min(targetSpeed, approachSpeed);
        }

        float throttle;
        float brake;
        if (speed > targetSpeed + 0.25f)
        {
            throttle = 0f;
            brake = Math.Clamp((speed - targetSpeed) / MathF.Max(1f, profile.MaxDecelerationMetersPerSecondSquared), 0.1f, 1f);
        }
        else
        {
            throttle = Math.Clamp((targetSpeed - speed) / MathF.Max(1f, targetSpeed), 0f, 1f);
            brake = 0f;
        }

        var state = replannedThisStep ? VehicleFollowState.Replanned : VehicleFollowState.Following;
        return new VehicleFollowCommand(steer, throttle, brake, targetSpeed, state, _activeSegmentIndex, _replanAttemptsUsed);
    }

    private static float DistanceXZ(Vector3 a, Vector3 b)
    {
        var dx = a.X - b.X;
        var dz = a.Z - b.Z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }
}
