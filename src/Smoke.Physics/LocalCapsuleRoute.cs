using System.Numerics;

namespace Smoke.Physics;

/// <summary>Short routes around solid bodies using the same capsule as locomotion.</summary>
public static class LocalCapsuleRoute
{
    private const int MaxPoints = 26;
    private const float Lookahead = 24f;

    public static bool TryFindWaypoint(CharacterController controller, Vector3 target,
        in WorldHeightmapDescriptor terrain, ReadOnlySpan<ushort> samples, out Vector3 waypoint,
        Vector2 preferredSide = default)
    {
        var start = controller.State.Position;
        var offset = Horizontal(target - start);
        if (offset.LengthSquared() > Lookahead * Lookahead)
            target = start + Lookahead * Vector3.Normalize(offset);
        target.Y = terrain.SampleHeightMeters(samples, target.X, target.Z);
        waypoint = target;
        if (!IsBlocked(controller, start, target, out var obstacle))
            return true;

        Span<RoutePoint> points = stackalloc RoutePoint[MaxPoints];
        points[0] = new RoutePoint(start, 0f, -1);
        points[1] = new RoutePoint(target, float.PositiveInfinity, -1);
        var count = 2;
        AddCorners(points, ref count, obstacle, start, controller.Settings.Radius, in terrain, samples);

        for (var iteration = 0; iteration < MaxPoints; iteration++)
        {
            var current = -1;
            var bestScore = float.PositiveInfinity;
            for (var i = 0; i < count; i++)
            {
                if (points[i].Closed)
                    continue;
                var score = points[i].Cost + Vector3.Distance(points[i].Position, target);
                if (score >= bestScore)
                    continue;
                bestScore = score;
                current = i;
            }

            if (current < 0)
                return false;
            if (current == 1)
            {
                while (points[current].Previous > 0)
                    current = points[current].Previous;
                waypoint = points[current].Position;
                return true;
            }

            ref var from = ref points[current];
            from.Closed = true;
            for (var i = 1; i < count; i++)
            {
                ref var to = ref points[i];
                if (to.Closed)
                    continue;
                var offsetToPoint = to.Position - from.Position;
                var cost = from.Cost + offsetToPoint.Length();
                if (current == 0)
                    cost += MathF.Max(0f, -Vector2.Dot(new Vector2(offsetToPoint.X, offsetToPoint.Z), preferredSide)) * 0.55f;
                if (cost >= to.Cost)
                    continue;
                if (IsBlocked(controller, from.Position, to.Position, out obstacle))
                {
                    // Grow the graph only around obstacles actually intersecting a candidate segment.
                    AddCorners(points, ref count, obstacle, start, controller.Settings.Radius, in terrain, samples);
                    continue;
                }

                to.Cost = cost;
                to.Previous = current;
            }
        }

        return false;
    }

    public static bool IsBlocked(CharacterController controller, Vector3 from, Vector3 to,
        out (Vector3 Min, Vector3 Max) bounds)
    {
        var lift = Vector3.UnitY * (controller.Settings.MaxStepHeight + 0.04f);
        return controller.TryGetPathObstacle(from + lift, to + lift, out bounds);
    }

    private static void AddCorners(Span<RoutePoint> points, ref int count, (Vector3 Min, Vector3 Max) bounds,
        Vector3 start, float radius, in WorldHeightmapDescriptor terrain, ReadOnlySpan<ushort> samples)
    {
        var margin = radius + 0.24f;
        for (var corner = 0; corner < 4 && count < points.Length; corner++)
        {
            var x = (corner & 1) == 0 ? bounds.Min.X - margin : bounds.Max.X + margin;
            var z = (corner & 2) == 0 ? bounds.Min.Z - margin : bounds.Max.Z + margin;
            var position = new Vector3(x, 0f, z);
            if (Horizontal(position - start).LengthSquared() > Lookahead * Lookahead)
                continue;

            var duplicate = false;
            for (var i = 0; i < count; i++)
                duplicate |= Horizontal(points[i].Position - position).LengthSquared() < 0.04f;
            if (duplicate)
                continue;

            position.Y = terrain.SampleHeightMeters(samples, x, z);
            points[count++] = new RoutePoint(position, float.PositiveInfinity, -1);
        }
    }

    private static Vector3 Horizontal(Vector3 value) => new(value.X, 0f, value.Z);

    private struct RoutePoint(Vector3 position, float cost, int previous)
    {
        public readonly Vector3 Position = position;
        public float Cost = cost;
        public int Previous = previous;
        public bool Closed;
    }
}
