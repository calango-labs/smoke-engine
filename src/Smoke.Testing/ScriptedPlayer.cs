using Smoke.Navigation;
using Smoke.AI;
using System.Globalization;
using System.Numerics;

namespace Smoke.Testing;

/// <summary>Walks and drives a headless game to a destination by using only player input.</summary>
/// <remarks>
/// The game says where the player is and turns an intention into keys, mouse or gamepad, so the controls and the camera can be any.
/// The player goes around obstacles, also those placed after the script was written. When it cannot arrive it throws a
/// <see cref="SimulationExpectationException"/> that says where it was, what was near and why it stopped.
/// Run it on the thread that steps <paramref name="session"/>.
/// </remarks>
public sealed class ScriptedPlayer<TGame>(GameTestSession<TGame> session) where TGame : Game
{
    private const float SteerSeconds = 0.2f;
    private const float LookSeconds = 0.2f;
    private const float StallSeconds = 1.5f;
    private const int MaxStalls = 3;
    private const float WalkCell = 0.2f;
    private const float WalkAhead = 12f;

    private readonly ObstacleMap _map = new();
    private readonly DistanceField _field = new();
    private readonly DrivePlanner _planner = new();
    private readonly List<DrivePoint> _path = [];
    private readonly List<Footprint> _unseen = [];
    private readonly Vector3[] _corners = new Vector3[256];

    /// <summary>How to walk in this game. Needed by <see cref="WalkTo"/>.</summary>
    public WalkControls<TGame>? Walk { get; init; }

    /// <summary>How to drive in this game. Needed by <see cref="DriveTo"/>.</summary>
    public DriveControls<TGame>? Drive { get; init; }

    /// <summary>Walks until the body is within <paramref name="arriveDistance"/> of the destination.</summary>
    /// <param name="destination">A point on the ground.</param>
    /// <param name="arriveDistance">Horizontal distance that counts as arrived.</param>
    /// <param name="maxSeconds">Simulated time allowed.</param>
    /// <param name="until">Ends the walk early when it returns true, for example because an enemy came close.</param>
    /// <returns>True on arrival, or false when <paramref name="until"/> ended the walk.</returns>
    /// <exception cref="SimulationExpectationException">There is no way, the player is stuck or the time is over.</exception>
    public bool WalkTo(Vector3 destination, float arriveDistance = 0.5f, float maxSeconds = 60f, Func<TGame, bool>? until = null)
    {
        var controls = Walk ?? throw new InvalidOperationException("Set Walk before walking.");
        var trip = new Trip("walk", destination, maxSeconds, (float)session.Clock.FixedStepSeconds);
        var stall = new MotionStallDetector();
        var lookSteps = Math.Max(1, (int)MathF.Round(LookSeconds / trip.StepSeconds));
        Vector3? waypoint = null;
        _unseen.Clear();
        _map.Obstacles.Clear();

        for (var step = 0; ; step++)
        {
            var pose = controls.Pose(session.Game);
            trip.Look(pose.Position);
            if (Flat(pose.Position - destination).Length() <= arriveDistance && MathF.Abs(pose.Position.Y - destination.Y) < controls.Height)
                return Finish(() => controls.Apply(session, default), true);
            if (until?.Invoke(session.Game) == true)
                return Finish(() => controls.Apply(session, default), false);
            if (trip.Elapsed >= maxSeconds)
                throw Fail(trip, SimulationWaitFailureKind.Timeout, "the time is over", () => controls.Apply(session, default));

            if (step % lookSteps == 0 || waypoint is { } reached && Flat(reached - pose.Position).Length() < 0.25f)
            {
                waypoint = FindWaypoint(controls, trip, in pose, arriveDistance, step == 0 ? 0f : LookSeconds, out var reason);
                if (waypoint is null && trip.Waited > (_map.HasMoving ? controls.MaxWaitSeconds : 2f * LookSeconds))
                    throw Fail(trip, SimulationWaitFailureKind.NoPath, reason, () => controls.Apply(session, default));
            }

            var direction = waypoint is { } next ? Flat(next - pose.Position) : Vector2.Zero;
            direction = direction.LengthSquared() > 1e-8f ? Vector2.Normalize(direction) : Vector2.Zero;
            trip.Waited = waypoint is null ? trip.Waited + trip.StepSeconds : 0f;
            controls.Apply(session, new(new(direction.X, 0f, direction.Y)));
            session.StepFrame(trip.StepSeconds);

            var moved = Flat(controls.Pose(session.Game).Position - pose.Position) / trip.StepSeconds;
            if (!stall.Observe(direction, moved, trip.StepSeconds, 0.01f, 0.15f, StallSeconds))
                continue;
            if (!trip.Stall(pose.Position))
                throw Fail(trip, SimulationWaitFailureKind.NoProgress, "the player is stuck", () => controls.Apply(session, default));
            // Something in front that nobody reported. Look for a way around it.
            _unseen.Add(new(Flat(pose.Position) + direction * (controls.Radius + 0.35f), direction, new(0.3f), 0f, pose.Position.Y + controls.Height, default,
                null, "something unseen"));
            waypoint = null;
        }
    }

    /// <summary>Drives along the route and stops within <paramref name="arriveDistance"/> of the destination.</summary>
    /// <param name="destination">A point on the ground.</param>
    /// <param name="route">Points to pass by on the way, such as the middle of a lane or the nodes of a <see cref="VehicleRoutePlan"/>. The player
    /// leaves the line to go around obstacles and comes back.</param>
    /// <param name="arriveDistance">Horizontal distance that counts as arrived.</param>
    /// <param name="maxSeconds">Simulated time allowed.</param>
    /// <param name="until">Ends the drive early when it returns true.</param>
    /// <returns>True when the vehicle stands at the destination, or false when <paramref name="until"/> ended the drive.</returns>
    /// <exception cref="SimulationExpectationException">There is no way, the vehicle is stuck or the time is over.</exception>
    public bool DriveTo(Vector3 destination, ReadOnlySpan<Vector3> route = default, float arriveDistance = 2f, float maxSeconds = 120f,
        Func<TGame, bool>? until = null)
    {
        var controls = Drive ?? throw new InvalidOperationException("Set Drive before driving.");
        var trip = new Trip("drive", destination, maxSeconds, (float)session.Clock.FixedStepSeconds);
        var shape = new DriveShape(controls.Length, controls.Width, controls.MinTurningRadius, controls.MaxReverseSpeed > 0f);
        var line = new RouteLine(controls.Pose(session.Game).Position, route, destination);
        var stall = new MotionStallDetector();
        var lookSteps = Math.Max(1, (int)MathF.Round(LookSeconds / trip.StepSeconds));
        var at = 0;
        var isLastPart = false;
        var mustPlan = true;
        _path.Clear();
        _unseen.Clear();
        _map.Obstacles.Clear();

        for (var step = 0; ; step++)
        {
            var pose = controls.Pose(session.Game);
            var position = Flat(pose.Position);
            var heading = MathF.Atan2(pose.Forward.X, -pose.Forward.Z);
            trip.Look(pose.Position);
            line.Advance(position);
            var hasArrived = Vector2.Distance(position, Flat(destination)) <= arriveDistance;
            if (hasArrived && MathF.Abs(pose.Speed) < 0.5f)
                return Finish(() => controls.Apply(session, default), true);
            if (until?.Invoke(session.Game) == true)
                return Finish(() => controls.Apply(session, default), false);
            if (trip.Elapsed >= maxSeconds)
                throw Fail(trip, SimulationWaitFailureKind.Timeout, "the time is over", () => controls.Apply(session, default));

            if (!hasArrived && (mustPlan || step % lookSteps == 0))
            {
                var ahead = Math.Clamp(pose.Speed * pose.Speed / (2f * controls.Deceleration) + 20f, 30f, 60f);
                Look(controls, in pose, line, ahead, step == 0 ? 0f : LookSeconds, shape, heading, trip.Waited);
                if (_path.Count > 0)
                    at = NearestIndex(position, at);
                if (mustPlan || _path.Count == 0 || IsBlocked(at, position, heading, in shape, controls.Clearance) ||
                    Vector2.Distance(position, _path[at].Position) > 1.6f || (!isLastPart && _path.Count - at < ahead * 0.6f))
                {
                    at = 0;
                    mustPlan = !TryPlan(position, heading, line, ahead, arriveDistance, in shape, controls.Clearance, out isLastPart);
                    if (mustPlan)
                        _path.Clear();
                }
                if (mustPlan && trip.Waited > (_map.HasMoving ? controls.MaxWaitSeconds : 2f * LookSeconds))
                {
                    var blocker = line.FindBlocker(_map, shape.Width * 0.5f + controls.Clearance / 3f, ahead + 10f);
                    throw Fail(trip, SimulationWaitFailureKind.NoPath, blocker is null
                        ? "the vehicle does not fit through or cannot turn here" : $"{blocker} blocks the way", () => controls.Apply(session, default));
                }
            }

            var intent = hasArrived || _path.Count == 0
                ? new DriveIntent(0f, Throttle(0f, pose.Speed), 0f)
                : Track(controls, in shape, position, heading, pose.Speed, trip.Waited, ref at);
            var yields = !hasArrived && _map.HasMoving && _path.Count > 0 && intent.TargetSpeed == 0f && MathF.Abs(pose.Speed) < 0.5f;
            trip.Waited = mustPlan || yields ? trip.Waited + trip.StepSeconds : 0f;
            controls.Apply(session, intent);
            session.StepFrame(trip.StepSeconds);

            var wanted = DrivePlanner.Direction(heading) * MathF.Sign(intent.TargetSpeed) * (MathF.Abs(intent.TargetSpeed) > 0.4f ? 1f : 0f);
            var moved = Flat(controls.Pose(session.Game).Position - pose.Position) / trip.StepSeconds;
            if (!stall.Observe(wanted, moved, trip.StepSeconds, 0.01f, 0.1f, StallSeconds))
                continue;
            if (!trip.Stall(pose.Position))
                throw Fail(trip, SimulationWaitFailureKind.NoProgress, "the vehicle is stuck", () => controls.Apply(session, default));
            var bumper = position + wanted * (shape.Length * 0.5f + 0.35f);
            if (_map.ClearanceAt(bumper) > 0.3f)
                _unseen.Add(new(bumper, wanted, new(0.25f, shape.Width * 0.5f), 0f, pose.Position.Y + controls.Height, default, null, "something unseen"));
            mustPlan = true;
        }
    }

    private Vector3? FindWaypoint(WalkControls<TGame> controls, Trip trip, in PlayerPose pose, float arriveDistance, float elapsed, out string reason)
    {
        reason = "";
        var destination = trip.Destination;
        var mesh = controls.Navigation?.Invoke(session.Game);
        ReadOnlySpan<Vector3> corners = [destination];
        if (mesh is not null)
        {
            var result = mesh.PlanPath(pose.Position, destination, _corners, new(1f, 2f, 1f));
            if (!result.HasPath)
            {
                reason = result.Status == NavMeshPathStatus.StartProjectionFailed
                    ? "the player is not on the navigation mesh" : "the destination is not on the navigation mesh";
                return null;
            }
            const NavMeshPathFlags cut = NavMeshPathFlags.IterationBudgetExhausted | NavMeshPathFlags.CorridorTruncated |
                NavMeshPathFlags.DestinationBufferTooSmall | NavMeshPathFlags.InternalBufferTooSmall;
            corners = _corners.AsSpan(0, result.Count);
            var end = corners[^1];
            if ((result.Flags & cut) == 0 && Flat(end - destination).Length() > arriveDistance + 0.1f)
            {
                reason = string.Create(CultureInfo.InvariantCulture, $"the navigation mesh ends at ({end.X:0.0}, {end.Y:0.0}, {end.Z:0.0})");
                return null;
            }
        }

        _map.Collect(session.Game, controls, in pose, WalkAhead + 10f, elapsed);
        _map.Obstacles.AddRange(_unseen);
        if (mesh is not null)
        {
            // The path already goes around whatever the mesh was built with.
            var ground = pose.Position.Y;
            var step = controls.StepHeight;
            _map.Obstacles.RemoveAll(obstacle => obstacle.Kind != "something unseen" && !IsNewToMesh(mesh, in obstacle, ground, step));
        }

        var start = Flat(pose.Position);
        var needed = controls.Radius * 0.95f;
        var target = start;
        var (min, max) = (start, start);
        var left = WalkAhead;
        var isBlocked = false;
        Vector3? direct = null;
        for (var i = 0; i < corners.Length && left > 0f; i++)
        {
            var corner = Flat(corners[i]);
            var length = Vector2.Distance(target, corner);
            if (length < 0.02f)
                continue;
            var end = length > left ? Vector2.Lerp(target, corner, left / length) : corner;
            isBlocked |= FindBlocker(target, end, needed) is not null;
            left -= length;
            target = end;
            (min, max) = (Vector2.Min(min, end), Vector2.Max(max, end));
            if (direct is null && Vector2.Distance(start, corner) > 0.25f)
                direct = corners[i];
        }
        if (!isBlocked)
            return direct ?? destination;

        var isFinal = Vector2.Distance(target, Flat(destination)) <= arriveDistance;
        // Room for the way around something wide.
        var margin = new Vector2(10f);
        _map.Measure(min - margin, max + margin, WalkCell);
        var height = pose.Position.Y;
        var walkable = new sbyte[_map.Width * _map.Height];
        if (!_field.Build(_map, WalkCell, target, isFinal ? arriveDistance * 0.8f : 2.5f, start, 2f, IsFree))
        {
            reason = $"{_map.Nearest(target, float.PositiveInfinity)} covers the way";
            return null;
        }
        var cell = _map.CellAt(start);
        if (float.IsPositiveInfinity(_field[cell]))
        {
            reason = $"{FindBlocker(start, target, needed) ?? _map.Nearest(start, float.PositiveInfinity)} blocks the way";
            return null;
        }

        // Follow the field down, and cut across as far as a straight line stays free.
        var best = cell;
        while (_field[cell] > 0f)
        {
            var next = cell;
            for (var i = 0; i < 9; i++)
            {
                var (x, y) = (cell % _map.Width + i % 3 - 1, cell / _map.Width + i / 3 - 1);
                if (x >= 0 && y >= 0 && x < _map.Width && y < _map.Height && _field[y * _map.Width + x] < _field[next])
                    next = y * _map.Width + x;
            }
            if (next == cell)
                break;
            cell = next;
            if (best == _map.CellAt(start) || IsLineFree(start, _map.CellCenter(cell)))
                best = cell;
            else
                break;
        }
        var waypoint = _map.CellCenter(best);
        return new(waypoint.X, height, waypoint.Y);

        bool IsFree(int index)
        {
            if (_map.ClearanceOf(index) < needed)
                return false;
            if (mesh is null)
                return true;
            if (walkable[index] == 0)
            {
                var point = _map.CellCenter(index);
                walkable[index] = mesh.TryFindNearestPoint(new(point.X, height, point.Y), new(0.12f, 1.5f, 0.12f), out var near) &&
                    Vector2.Distance(Flat(near), point) < 0.15f ? (sbyte)1 : (sbyte)-1;
            }
            return walkable[index] > 0;
        }

        bool IsLineFree(Vector2 from, Vector2 to)
        {
            var count = 1 + (int)(Vector2.Distance(from, to) / (WalkCell * 0.5f));
            for (var i = 1; i <= count; i++)
                if (!IsFree(_map.CellAt(Vector2.Lerp(from, to, i / (float)count))))
                    return false;
            return true;
        }
    }

    private static bool IsNewToMesh(NavMeshQuery mesh, in Footprint obstacle, float ground, float stepHeight)
    {
        var side = new Vector2(-obstacle.Axis.Y, obstacle.Axis.X);
        for (var i = 0; i < 9; i++)
        {
            var point = obstacle.Center + obstacle.Axis * (obstacle.Half.X * (i % 3 - 1) * 0.6f) + side * (obstacle.Half.Y * (i / 3 - 1) * 0.6f);
            if (mesh.TryFindNearestPoint(new(point.X, ground, point.Y), new(0.1f, 1f, 0.1f), out var near) &&
                near.Y < obstacle.Top - stepHeight && obstacle.Distance(Flat(near)) <= 0f)
                return true;
        }
        return false;
    }

    private Footprint? FindBlocker(Vector2 from, Vector2 to, float needed)
    {
        var count = 1 + (int)(Vector2.Distance(from, to) / 0.2f);
        for (var i = 1; i <= count; i++)
            if (_map.Nearest(Vector2.Lerp(from, to, i / (float)count), needed) is { } blocker)
                return blocker;
        return null;
    }

    private void Look(DriveControls<TGame> controls, in PlayerPose pose, RouteLine line, float ahead, float elapsed, DriveShape shape, float heading, float waited)
    {
        var margin = new Vector2(MathF.Max(10f, 2.5f * controls.MinTurningRadius) + controls.Length);
        var (min, max) = line.Bounds(ahead + 10f);
        min = Vector2.Min(min, Flat(pose.Position)) - margin;
        max = Vector2.Max(max, Flat(pose.Position)) + margin;
        _map.Collect(session.Game, controls, in pose, MathF.Min(ahead + 10f + margin.X, (max - min).Length()), elapsed);
        _map.Obstacles.AddRange(_unseen);
        var position = Flat(pose.Position);
        _map.Measure(min, max, DrivePlanner.CellSize, waited < controls.MaxWaitSeconds ? obstacle => YieldsTo(controls, in obstacle, in shape, position, heading) : null);
    }

    private bool TryPlan(Vector2 position, float heading, RouteLine line, float ahead, float arriveDistance, in DriveShape shape,
        float clearance, out bool isLastPart)
    {
        isLastPart = false;
        // A tight place is passed with less room, and a closed one is not.
        foreach (var margin in (ReadOnlySpan<float>)[clearance, clearance / 3f])
        {
            for (var distance = ahead; distance < ahead + 10f; distance += 2f)
            {
                var target = line.PointAhead(distance, out isLastPart);
                if (_planner.Plan(_map, position, heading, target, isLastPart ? arriveDistance * 0.6f : 2f, shape, margin, line.DistanceTo, _path))
                    return true;
                if (isLastPart)
                    break;
            }
        }
        return false;
    }

    private bool IsBlocked(int from, Vector2 position, float heading, in DriveShape shape, float clearance)
    {
        var current = DrivePlanner.Clearance(_map, position, heading, in shape);
        for (var i = from; i < _path.Count; i++)
        {
            var found = DrivePlanner.Clearance(_map, _path[i].Position, _path[i].Heading, in shape);
            if (found < MathF.Min(shape.Width * 0.5f + clearance / 3f, _path[i].Clearance) - 0.06f &&
                (found < current - 0.06f || Vector2.Distance(_path[i].Position, position) > 4f))
                return true;
        }
        return false;
    }

    private int NearestIndex(Vector2 position, int from)
    {
        var nearest = from;
        for (var i = from + 1; i < _path.Count && i < from + 12 && _path[i].Gear == _path[from].Gear; i++)
            if (Vector2.DistanceSquared(_path[i].Position, position) < Vector2.DistanceSquared(_path[nearest].Position, position))
                nearest = i;
        return nearest;
    }

    private DriveIntent Track(DriveControls<TGame> controls, in DriveShape shape, Vector2 position, float heading, float speed, float waited, ref int at)
    {
        at = NearestIndex(position, at);
        var gear = _path[at].Gear;
        var end = at;
        while (end + 1 < _path.Count && _path[end + 1].Gear == gear)
            end++;
        var endDirection = DrivePlanner.Direction(_path[end].Heading) * gear;
        var left = at == end ? Vector2.Dot(_path[end].Position - position, endDirection) : Vector2.Distance(position, _path[end].Position);
        if (at == end && left < 0.3f && end + 1 < _path.Count)
        {
            if (MathF.Abs(speed) < 0.4f)
                at = end + 1;
            return new(0f, Throttle(0f, speed), 0f);
        }

        var target = gear > 0 ? controls.MaxSpeed : controls.MaxReverseSpeed;
        target = MathF.Min(target, MathF.Sqrt(2f * controls.Deceleration * MathF.Max(0.15f, left)));
        for (var i = at; i <= end; i++)
        {
            var limit = MathF.Sqrt(controls.LateralAcceleration / MathF.Max(1e-3f, MathF.Abs(_path[i].Curvature)));
            if (_path[i].Clearance < shape.Width * 0.5f + controls.Clearance)
                limit = MathF.Min(limit, 3f);
            target = MathF.Min(target, MathF.Sqrt(limit * limit + 2f * controls.Deceleration * (i - at)));
        }

        if (gear > 0 && _map.HasMoving && waited < controls.MaxWaitSeconds)
            target = MathF.Min(target, YieldSpeed(controls, in shape, position, heading, MathF.Max(0f, speed), at, end));

        // Take the curve of the path, a little early because the wheels need time to turn, and correct what is off.
        var tangent = DrivePlanner.Direction(_path[at].Heading);
        var rear = position - DrivePlanner.Direction(heading) * shape.RearAxle;
        var pathRear = _path[at].Position - tangent * shape.RearAxle;
        var along = Vector2.Dot(rear - pathRear, tangent);
        var bend = _path[along * gear > 0f ? Math.Min(at + 1, end) : at].Curvature;
        var pathHeading = _path[at].Heading + bend * along;
        var onPath = pathRear + DrivePlanner.Direction(_path[at].Heading + bend * along * 0.5f) * along;
        var aside = Vector2.Dot(rear - onPath, new(-tangent.Y, tangent.X));
        var turned = MathF.IEEERemainder(heading - pathHeading, MathF.Tau);
        var early = at + (int)MathF.Round(MathF.Abs(along) * (along * gear > 0f ? 1f : -1f) + 0.5f + SteerSeconds * MathF.Abs(speed));
        var curvature = early > end ? 0f : _path[Math.Max(at, early)].Curvature;
        var settle = 1.2f + 0.35f * MathF.Abs(speed);
        curvature -= aside / (settle * settle) + 2f * gear * turned / settle;
        var steer = Math.Clamp(curvature * shape.TurningRadius, -1f, 1f);
        target *= gear;
        return new(steer, Throttle(target, speed), target);
    }

    /// <summary>The speed that stops before what crosses the path, or no limit when the vehicle gets through before or after it.</summary>
    private float YieldSpeed(DriveControls<TGame> controls, in DriveShape shape, Vector2 position, float heading, float speed, int at, int end)
    {
        var horizon = YieldHorizon(controls);
        var needed = shape.Width * 0.5f + controls.Clearance;
        var limit = float.PositiveInfinity;
        foreach (var obstacle in _map.Obstacles)
        {
            if (!YieldsTo(controls, in obstacle, in shape, position, heading))
                continue;
            var stop = -1;
            var meets = false;
            for (var i = at; i <= end && !meets; i++)
            {
                var distance = (float)(i - at);
                if (distance > horizon * controls.MaxSpeed)
                    break;
                if (stop < 0 && Crosses(in obstacle, _path[i].Position, _path[i].Heading, in shape, needed, 0f, horizon))
                    stop = i;
                meets = stop >= 0 && Crosses(in obstacle, _path[i].Position, _path[i].Heading, in shape, needed,
                    TravelTime(distance, speed, 3f, controls.MaxSpeed) - 0.5f, TravelTime(distance, speed, 1f, MathF.Max(speed, 4f)) + 0.7f);
            }
            if (meets)
                limit = MathF.Min(limit, MathF.Sqrt(2f * controls.Deceleration * MathF.Max(0f, stop - at - 1.5f)));
        }
        return limit;

        static float TravelTime(float distance, float speed, float acceleration, float top)
        {
            var toTop = MathF.Max(0f, top - speed) / acceleration;
            var covered = (speed + top) * 0.5f * toTop;
            return distance > covered ? toTop + (distance - covered) / top
                : (MathF.Sqrt(speed * speed + 2f * acceleration * distance) - speed) / acceleration;
        }
    }

    private static float YieldHorizon(DriveControls<TGame> controls) => controls.MaxSpeed / controls.Deceleration + 1.5f;

    /// <summary>Waiting helps against what crosses the way, and not against what comes to where the vehicle is.</summary>
    private static bool YieldsTo(DriveControls<TGame> controls, in Footprint obstacle, in DriveShape shape, Vector2 position, float heading) =>
        obstacle.Velocity != Vector2.Zero &&
        !Crosses(in obstacle, position, heading, in shape, shape.Width * 0.5f + controls.Clearance / 3f, 0f, YieldHorizon(controls));

    private static bool Crosses(in Footprint obstacle, Vector2 position, float heading, in DriveShape shape, float needed, float from, float to)
    {
        from = MathF.Max(0f, from);
        var axis = DrivePlanner.Direction(heading) * MathF.Max(0f, shape.Length - shape.Width) * 0.5f;
        var steps = 1 + (int)MathF.Ceiling(obstacle.Velocity.Length() * MathF.Max(0f, to - from) / 0.5f);
        for (var step = 0; step <= steps; step++)
        {
            var travel = obstacle.Velocity * (from + (to - from) * step / steps);
            for (var part = -2; part <= 2; part++)
                if (obstacle.Distance(position + axis * (part * 0.5f) - travel) < needed)
                    return true;
        }
        return false;
    }

    private static float Throttle(float target, float speed) =>
        MathF.Abs(target) < 0.05f && MathF.Abs(speed) < 0.2f ? 0f : Math.Clamp((target - speed) * 0.7f, -1f, 1f);

    private static bool Finish(Action release, bool result)
    {
        release();
        return result;
    }

    private SimulationExpectationException Fail(Trip trip, SimulationWaitFailureKind kind, string reason, Action release)
    {
        release();
        var position = trip.Position;
        var nearest = _map.Nearest(Flat(position), 10f);
        var nearby = nearest is { } near
            ? string.Create(CultureInfo.InvariantCulture, $"{near}, {MathF.Max(0f, near.Distance(Flat(position))):0.0} m from the centre") : "none";
        var code = kind switch
        {
            SimulationWaitFailureKind.NoPath => "no_path",
            SimulationWaitFailureKind.NoProgress => "stuck",
            _ => "timeout"
        };
        var away = Vector3.Distance(position, trip.Destination);
        var message = string.Create(CultureInfo.InvariantCulture,
            $"Could not {trip.Verb} to {Text(trip.Destination)}: {code}, {reason}. The player is at {Text(position)}, {away:0.0} m away, after {trip.Elapsed:0.0} s. Nearest obstacle: {nearby}.");
        var issue = new SimulationIssue($"scripted_{trip.Verb}_{code}", SimulationIssueSeverity.Error, message, Details: new Dictionary<string, SimulationDetailValue>(StringComparer.Ordinal)
        {
            ["reason"] = SimulationDetailValue.FromString(code),
            ["position"] = SimulationDetailValue.FromString(Text(position)),
            ["destination"] = SimulationDetailValue.FromString(Text(trip.Destination)),
            ["distance"] = SimulationDetailValue.FromDouble(away),
            ["obstacle"] = SimulationDetailValue.FromString(nearest?.ToString() ?? "none"),
            ["simulatedSeconds"] = SimulationDetailValue.FromDouble(trip.Elapsed)
        });
        session.RecordIssue(issue);
        return new(trip.Verb, Text(position), trip.StepSeconds, session.FrameIndex, session.SimulationStep,
            (int)MathF.Ceiling(trip.MaxSeconds / trip.StepSeconds), trip.MaxSeconds, issue, message, kind);
    }

    private static string Text(Vector3 value) => string.Create(CultureInfo.InvariantCulture, $"({value.X:0.0}, {value.Y:0.0}, {value.Z:0.0})");

    private static Vector2 Flat(Vector3 value) => new(value.X, value.Z);

    private sealed class Trip(string verb, Vector3 destination, float maxSeconds, float stepSeconds)
    {
        private int _steps = -1;
        private int _stalls;
        private Vector3 _stalledAt;

        public string Verb => verb;
        public Vector3 Destination => destination;
        public float MaxSeconds => maxSeconds;
        public float StepSeconds => stepSeconds;
        public Vector3 Position { get; private set; }
        public float Waited { get; set; }
        public float Elapsed => _steps * stepSeconds;

        public void Look(Vector3 position)
        {
            _steps++;
            Position = position;
        }

        /// <summary>Counts a stall. Returns false when the player gets nowhere despite trying again.</summary>
        public bool Stall(Vector3 position)
        {
            _stalls = Vector3.Distance(position, _stalledAt) > 3f ? 1 : _stalls + 1;
            _stalledAt = position;
            return _stalls < MaxStalls;
        }
    }

    /// <summary>The line through the route, and how far along it the vehicle is.</summary>
    private sealed class RouteLine
    {
        private readonly List<Vector2> _points;
        private int _segment;
        private float _along;

        public RouteLine(Vector3 start, ReadOnlySpan<Vector3> route, Vector3 destination)
        {
            _points = [Flat(start)];
            foreach (var point in route)
                Add(Flat(point));
            Add(Flat(destination));
            if (_points.Count == 1)
                _points.Add(_points[0] + new Vector2(1e-3f, 0f));
        }

        private void Add(Vector2 point)
        {
            if (Vector2.DistanceSquared(point, _points[^1]) > 1e-4f)
                _points.Add(point);
        }

        public void Advance(Vector2 position)
        {
            var best = float.PositiveInfinity;
            var (segment, along) = (_segment, _along);
            var passed = -_along;
            for (var i = _segment; i < _points.Count - 1 && passed < 40f; i++)
            {
                var length = Vector2.Distance(_points[i], _points[i + 1]);
                var t = Math.Clamp(Vector2.Dot(position - _points[i], (_points[i + 1] - _points[i]) / length), i == _segment ? MathF.Min(_along, length) : 0f, length);
                var distance = Vector2.Distance(position, Vector2.Lerp(_points[i], _points[i + 1], t / length));
                passed += length;
                // A route that crosses itself keeps to the part that comes first.
                if (distance >= best - 0.5f)
                    continue;
                best = distance;
                (segment, along) = (i, t);
            }
            (_segment, _along) = (segment, along);
        }

        public Vector2 PointAhead(float distance, out bool isEnd)
        {
            var left = distance + _along;
            for (var i = _segment; i < _points.Count - 1; i++)
            {
                var length = Vector2.Distance(_points[i], _points[i + 1]);
                if (left < length)
                {
                    isEnd = false;
                    return Vector2.Lerp(_points[i], _points[i + 1], left / length);
                }
                left -= length;
            }
            isEnd = true;
            return _points[^1];
        }

        public (Vector2 Min, Vector2 Max) Bounds(float distance)
        {
            var min = PointAhead(0f, out _);
            var max = min;
            for (var at = 2f; at <= distance; at += 2f)
            {
                var point = PointAhead(at, out var isEnd);
                min = Vector2.Min(min, point);
                max = Vector2.Max(max, point);
                if (isEnd)
                    break;
            }
            return (min, max);
        }

        public float DistanceTo(Vector2 position)
        {
            var best = float.PositiveInfinity;
            for (var i = _segment; i < _points.Count - 1 && i < _segment + 24; i++)
            {
                var offset = _points[i + 1] - _points[i];
                var t = Math.Clamp(Vector2.Dot(position - _points[i], offset) / offset.LengthSquared(), 0f, 1f);
                best = MathF.Min(best, Vector2.Distance(position, _points[i] + offset * t));
            }
            return best;
        }

        public Footprint? FindBlocker(ObstacleMap map, float needed, float distance)
        {
            for (var at = 0f; at <= distance; at += 0.5f)
            {
                var point = PointAhead(at, out var isEnd);
                if (map.Nearest(point, needed) is { } blocker)
                    return blocker;
                if (isEnd)
                    break;
            }
            return null;
        }
    }
}
