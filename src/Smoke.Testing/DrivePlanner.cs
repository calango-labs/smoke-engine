using System.Numerics;

namespace Smoke.Testing;

/// <summary>A place on a planned drive. The vehicle gets there forwards when <paramref name="Gear"/> is 1 and backwards when it is -1.</summary>
internal readonly record struct DrivePoint(Vector2 Position, float Heading, int Gear, float Curvature, float Clearance);

/// <summary>Finds a way for a vehicle that cannot turn on the spot, reversing when it has to.</summary>
internal sealed class DrivePlanner
{
    public const float CellSize = 0.5f;
    private const int HeadingBins = 36;
    private const int MaxExpansions = 120_000;
    private const float StepLength = 1f;
    private static readonly float[] Steers = [0f, 0.25f, -0.25f, 0.5f, -0.5f, 1f, -1f];

    private readonly record struct Node(Vector2 Position, float Heading, float Cost, int Parent, int Gear, float Curvature, float Clearance);

    private readonly PriorityQueue<int, float> _open = new();
    private readonly List<Node> _nodes = [];
    private readonly DistanceField _field = new();
    private float[] _best = [];

    /// <summary>Plans into <paramref name="path"/>. The heading is 0 towards -Z and grows clockwise seen from above.</summary>
    public bool Plan(ObstacleMap map, Vector2 start, float heading, Vector2 goal, float goalRadius, DriveShape shape,
        float clearance, Func<Vector2, float> offRoute, List<DrivePoint> path)
    {
        path.Clear();
        var needed = shape.Width * 0.5f + clearance;
        if (!_field.Build(map, CellSize, goal, goalRadius, start, 4f * shape.TurningRadius + 10f, cell => map.ClearanceOf(cell) >= needed))
            return false;
        var first = map.CellAt(start);
        if (first < 0 || float.IsPositiveInfinity(_field[first]))
            return false;

        var states = map.Width * map.Height * HeadingBins;
        if (_best.Length < states)
            _best = new float[states];
        _best.AsSpan(0, states).Fill(float.PositiveInfinity);
        _nodes.Clear();
        _open.Clear();
        // After a bump, or beside a parked car, the vehicle starts closer than it may drive.
        var startClearance = Clearance(map, start, heading, in shape) - 0.03f;
        _nodes.Add(new(start, heading, 0f, -1, 0, 0f, startClearance));
        _open.Enqueue(0, 0f);

        for (var expansions = 0; expansions < MaxExpansions && _open.TryDequeue(out var index, out _); expansions++)
        {
            var node = _nodes[index];
            if (Vector2.Distance(node.Position, goal) <= goalRadius)
            {
                for (var i = index; i > 0; i = _nodes[i].Parent)
                    path.Add(new(_nodes[i].Position, _nodes[i].Heading, _nodes[i].Gear, _nodes[i].Curvature, _nodes[i].Clearance));
                path.Reverse();
                return path.Count > 0;
            }
            if (node.Cost > _best[StateOf(map, node.Position, node.Heading)])
                continue;
            for (var gear = 1; gear >= (shape.CanReverse ? -1 : 1); gear -= 2)
                foreach (var steer in Steers)
                    Extend(index, in node, gear, steer);
        }
        return false;

        void Extend(int index, in Node node, int gear, float steer)
        {
            var curvature = steer / PlannedRadius(in shape);
            var position = node.Position;
            var direction = node.Heading;
            var tightest = float.PositiveInfinity;
            for (var half = 0; half < 2; half++)
            {
                var travel = gear * StepLength * 0.5f;
                // The rear axle follows the curve, and the front swings out.
                position -= Direction(direction) * shape.RearAxle;
                position += Direction(direction + curvature * travel * 0.5f) * travel;
                direction += curvature * travel;
                position += Direction(direction) * shape.RearAxle;
                tightest = MathF.Min(tightest, Clearance(map, position, direction, in shape));
            }
            if (tightest < needed && !(tightest >= startClearance && Vector2.Distance(position, start) < 4f))
                return;
            var cell = map.CellAt(position);
            if (cell < 0 || float.IsPositiveInfinity(_field[cell]))
                return;
            var cost = node.Cost + StepLength * (gear > 0 ? 1f : 2.5f) +
                (node.Gear != 0 && node.Gear != gear ? 4f : 0f) +
                MathF.Abs(curvature - node.Curvature) * 0.8f +
                MathF.Max(0f, needed + 0.5f - tightest) +
                offRoute(position) * 0.06f;
            ref var best = ref _best[StateOf(map, position, direction)];
            if (cost >= best - 1e-4f)
                return;
            best = cost;
            _nodes.Add(new(position, direction, cost, index, gear, curvature, tightest));
            _open.Enqueue(_nodes.Count - 1, cost + 1.1f * MathF.Max(0f, _field[cell]));
        }

        // Tracking needs some steering left to correct with.
        static float PlannedRadius(in DriveShape shape) => shape.TurningRadius * 1.15f;
    }

    /// <summary>Half of the width plus the space between the body and the nearest obstacle.</summary>
    public static float Clearance(ObstacleMap map, Vector2 position, float heading, in DriveShape shape)
    {
        var reach = MathF.Max(0f, shape.Length * 0.5f - shape.Width * 0.35f);
        var direction = Direction(heading);
        var count = 1 + (int)MathF.Ceiling(2f * reach / (shape.Width * 0.5f));
        var clearance = float.PositiveInfinity;
        for (var i = 0; i < count; i++)
            clearance = MathF.Min(clearance, map.ClearanceAt(position + direction * (count == 1 ? 0f : reach * (2f * i / (count - 1f) - 1f))));
        // The circles along the centre line leave out the corners.
        var front = direction * (shape.Length * 0.5f);
        var side = new Vector2(-direction.Y, direction.X) * (shape.Width * 0.5f);
        var corners = MathF.Min(
            MathF.Min(map.ClearanceAt(position + front + side), map.ClearanceAt(position + front - side)),
            MathF.Min(map.ClearanceAt(position - front + side), map.ClearanceAt(position - front - side)));
        return MathF.Min(clearance, corners + shape.Width * 0.5f);
    }

    public static Vector2 Direction(float heading)
    {
        var (sin, cos) = MathF.SinCos(heading);
        return new(sin, -cos);
    }

    private static int StateOf(ObstacleMap map, Vector2 position, float heading)
    {
        var turn = heading / MathF.Tau;
        var bin = (int)((turn - MathF.Floor(turn)) * HeadingBins) % HeadingBins;
        return map.CellAt(position) * HeadingBins + bin;
    }
}

internal readonly record struct DriveShape(float Length, float Width, float TurningRadius, bool CanReverse)
{
    /// <summary>Distance from the centre back to the rear axle, where most cars have it.</summary>
    public float RearAxle => Length * 0.29f;
}
