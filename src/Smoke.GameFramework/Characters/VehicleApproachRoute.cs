using System.Numerics;

namespace Smoke.Characters;

/// <summary>
/// The walk to the driver door: up to four points (start, at most two corners of the vehicle, the door spot), so a
/// player on the far side walks around the vehicle instead of through it. A value type for the zero-allocation
/// frame loop.
/// </summary>
public struct ApproachPath
{
    public const int MaxPoints = 4;

    private Vector3 _p0, _p1, _p2, _p3;

    public int Count { get; private set; }

    /// <summary>Horizontal length of the walk in metres.</summary>
    public float Length { get; private set; }

    public readonly Vector3 this[int index] => index switch
    {
        0 => _p0,
        1 => _p1,
        2 => _p2,
        3 => _p3,
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    public readonly Vector3 End => Count > 0 ? this[Count - 1] : default;

    /// <summary>A straight walk from <paramref name="start"/> to <paramref name="end"/>.</summary>
    public static ApproachPath Straight(Vector3 start, Vector3 end)
    {
        var path = new ApproachPath();
        path.Add(start);
        path.Add(end);
        return path;
    }

    public void Add(Vector3 point)
    {
        if (Count >= MaxPoints)
            throw new InvalidOperationException("An approach path holds at most four points.");
        if (Count > 0)
            Length += HorizontalDistance(this[Count - 1], point);
        switch (Count)
        {
            case 0: _p0 = point; break;
            case 1: _p1 = point; break;
            case 2: _p2 = point; break;
            default: _p3 = point; break;
        }
        Count++;
    }

    /// <summary>Point <paramref name="distance"/> metres along the path (clamped to its ends).</summary>
    public readonly Vector3 PointAt(float distance)
    {
        if (Count == 0)
            return default;
        for (var i = 1; i < Count; i++)
        {
            var a = this[i - 1];
            var b = this[i];
            var segment = HorizontalDistance(a, b);
            if (distance <= segment || i == Count - 1)
                return segment > 1e-5f ? Vector3.Lerp(a, b, Math.Clamp(distance / segment, 0f, 1f)) : b;
            distance -= segment;
        }
        return this[Count - 1];
    }

    private static float HorizontalDistance(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z));
}

/// <summary>
/// Plans the walk to a spot beside a vehicle in its chassis frame (centre at the origin, box half extents on X and Z):
/// the shortest route that keeps clear of the body, through the corners of a clearance box around it when the
/// straight line would cross the vehicle. Obstacles beside the vehicle (walls, fences) come in as blocked legs between
/// the route's candidate points (<see cref="Nodes"/>), which the caller tests against the world.
/// </summary>
public static class VehicleApproachRoute
{
    /// <summary>The route may not pass closer than this to the body.</summary>
    public const float BodyClearanceMeters = 0.2f;

    /// <summary>How far outside the body the route turns the corners.</summary>
    public const float CornerClearanceMeters = 0.6f;

    /// <summary>Candidate points of a route: the start, the target and the four corners round the vehicle.</summary>
    public const int NodeCount = 6;

    /// <summary>Writes the candidate points (start, target, then the corners) into <paramref name="nodes"/>.</summary>
    public static void Nodes(Vector2 start, Vector2 target, Vector2 halfExtents, Span<Vector2> nodes)
    {
        if (nodes.Length < NodeCount)
            throw new ArgumentException("The span needs room for six points.", nameof(nodes));
        var corner = halfExtents + new Vector2(CornerClearanceMeters);
        nodes[0] = start;
        nodes[1] = target;
        nodes[2] = new Vector2(-corner.X, -corner.Y);
        nodes[3] = new Vector2(corner.X, -corner.Y);
        nodes[4] = new Vector2(corner.X, corner.Y);
        nodes[5] = new Vector2(-corner.X, corner.Y);
    }

    /// <summary>Bit of the leg between candidate points <paramref name="a"/> and <paramref name="b"/> in a blocked-leg mask.</summary>
    public static ulong LegBit(int a, int b) => 1ul << (Math.Min(a, b) * NodeCount + Math.Max(a, b));

    /// <summary>Whether the leg between candidate points <paramref name="a"/> and <paramref name="b"/> would cross the vehicle itself.</summary>
    public static bool LegCrossesBody(ReadOnlySpan<Vector2> nodes, int a, int b, Vector2 halfExtents) =>
        CrossesBox(nodes[a], nodes[b], halfExtents + new Vector2(BodyClearanceMeters));

    /// <summary>
    /// Writes the route from <paramref name="start"/> to <paramref name="target"/> into <paramref name="route"/>
    /// (2 to 4 points, chassis frame XZ) and returns the point count, avoiding the legs set in
    /// <paramref name="blockedLegs"/> (<see cref="LegBit"/>). Returns 0 when obstacles leave no way round.
    /// </summary>
    public static int Plan(Vector2 start, Vector2 target, Vector2 halfExtents, Span<Vector2> route, ulong blockedLegs = 0)
    {
        if (route.Length < ApproachPath.MaxPoints)
            throw new ArgumentException("The route needs room for four points.", nameof(route));

        Span<Vector2> node = stackalloc Vector2[NodeCount];
        Nodes(start, target, halfExtents, node);
        const int Nodes6 = NodeCount;

        // Dijkstra over six nodes; an edge is usable when it does not cross the body.
        Span<float> cost = stackalloc float[Nodes6];
        Span<int> previous = stackalloc int[Nodes6];
        Span<bool> done = stackalloc bool[Nodes6];
        cost.Fill(float.PositiveInfinity);
        previous.Fill(-1);
        cost[0] = 0f;
        for (var round = 0; round < Nodes6; round++)
        {
            var current = -1;
            for (var i = 0; i < Nodes6; i++)
            {
                if (!done[i] && float.IsFinite(cost[i]) && (current < 0 || cost[i] < cost[current]))
                    current = i;
            }
            if (current < 0 || current == 1)
                break;
            done[current] = true;
            for (var next = 0; next < Nodes6; next++)
            {
                if (done[next] || (blockedLegs & LegBit(current, next)) != 0 || LegCrossesBody(node, current, next, halfExtents))
                    continue;
                var candidate = cost[current] + Vector2.Distance(node[current], node[next]);
                if (candidate < cost[next])
                {
                    cost[next] = candidate;
                    previous[next] = current;
                }
            }
        }

        if (previous[1] < 0)
        {
            if (blockedLegs != 0)
                return 0;
            // Unreachable without obstacles only when the start lies within the clearance box: walk straight.
            route[0] = start;
            route[1] = target;
            return 2;
        }

        Span<int> reversed = stackalloc int[Nodes6];
        var count = 0;
        for (var n = 1; n >= 0; n = previous[n])
            reversed[count++] = n;
        for (var i = 0; i < count; i++)
            route[i] = node[reversed[count - 1 - i]];
        return count;
    }

    /// <summary>Whether segment <paramref name="a"/>–<paramref name="b"/> enters the box centred at the origin.</summary>
    public static bool CrossesBox(Vector2 a, Vector2 b, Vector2 halfExtents)
    {
        var d = b - a;
        float enter = 0f, exit = 1f;
        if (!Slab(a.X, d.X, halfExtents.X, ref enter, ref exit) || !Slab(a.Y, d.Y, halfExtents.Y, ref enter, ref exit))
            return false;
        return enter < exit;
    }

    private static bool Slab(float origin, float direction, float half, ref float enter, ref float exit)
    {
        if (MathF.Abs(direction) < 1e-6f)
            return MathF.Abs(origin) < half;
        var t0 = (-half - origin) / direction;
        var t1 = (half - origin) / direction;
        if (t0 > t1)
            (t0, t1) = (t1, t0);
        enter = MathF.Max(enter, t0);
        exit = MathF.Min(exit, t1);
        return enter < exit;
    }
}
