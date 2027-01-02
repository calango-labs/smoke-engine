using Smoke.Physics;
using System.Globalization;
using System.Numerics;

namespace Smoke.Testing;

/// <summary>An obstacle seen from above: a rectangle with round corners, in X and Z.</summary>
internal readonly record struct Footprint(Vector2 Center, Vector2 Axis, Vector2 Half, float Radius, float Top, Vector2 Velocity, string? Name, string Kind)
{
    public float Distance(Vector2 point)
    {
        var offset = point - Center;
        var gap = new Vector2(MathF.Abs(Vector2.Dot(offset, Axis)), MathF.Abs(offset.Y * Axis.X - offset.X * Axis.Y)) - Half;
        return Vector2.Max(gap, Vector2.Zero).Length() + MathF.Min(MathF.Max(gap.X, gap.Y), 0f) - Radius;
    }

    public float Reach => Half.Length() + Radius;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{Name ?? Kind} of {2f * (Half.X + Radius):0.0} x {2f * (Half.Y + Radius):0.0} m at ({Center.X:0.0}, {Center.Y:0.0})");
}

/// <summary>Collects what stands in the way of a body at one height, and the distance to it from any place nearby.</summary>
internal sealed class ObstacleMap : IColliderGeometryVisitor
{
    private const float MaxDistance = 3f;
    private const float LookAheadSeconds = 1.5f;
    private const float WalkableTilt = 0.77f;

    private readonly List<Footprint> _previous = [];
    private readonly List<PlayerObstacle> _extra = [];
    private Vector2 _self;
    private float _bottom;
    private float _top;
    private float[] _clearance = [];
    private Vector2 _origin;
    private float _cell;

    public List<Footprint> Obstacles { get; } = [];
    public bool HasMoving { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    public void Collect<TGame>(TGame game, PlayerControls<TGame> controls, in PlayerPose pose, float range, float elapsedSeconds)
        where TGame : Game
    {
        _previous.Clear();
        _previous.AddRange(Obstacles);
        Obstacles.Clear();
        _self = new(pose.Position.X, pose.Position.Z);
        _bottom = pose.Position.Y + controls.StepHeight;
        _top = pose.Position.Y + controls.Height;
        controls.Physics?.Invoke(game).VisitColliderGeometry(this, pose.Position, range, range);

        HasMoving = false;
        for (var i = 0; i < Obstacles.Count && elapsedSeconds > 0f; i++)
        {
            var velocity = FindVelocity(Obstacles[i], elapsedSeconds);
            if (velocity.LengthSquared() < 0.01f)
                continue;
            Obstacles[i] = Obstacles[i] with { Velocity = velocity };
            HasMoving = true;
        }

        _extra.Clear();
        controls.Obstacles?.Invoke(game, _extra);
        foreach (var extra in _extra)
        {
            if (extra.Center.Y + extra.HalfExtents.Y <= _bottom || extra.Center.Y - extra.HalfExtents.Y >= _top)
                continue;
            var (sin, cos) = MathF.SinCos(extra.Yaw);
            var velocity = new Vector2(extra.Velocity.X, extra.Velocity.Z);
            Obstacles.Add(new(new(extra.Center.X, extra.Center.Z), new(cos, -sin), new(extra.HalfExtents.X, extra.HalfExtents.Z), 0f,
                extra.Center.Y + extra.HalfExtents.Y, velocity, extra.Name, "obstacle"));
            HasMoving |= velocity.LengthSquared() >= 0.01f;
        }
    }

    /// <param name="skip">Leaves out what the player waits for instead of going around it.</param>
    public void Measure(Vector2 min, Vector2 max, float cell, Predicate<Footprint>? skip = null)
    {
        _origin = min;
        _cell = cell;
        Width = (int)MathF.Ceiling((max.X - min.X) / cell) + 1;
        Height = (int)MathF.Ceiling((max.Y - min.Y) / cell) + 1;
        if (_clearance.Length < Width * Height)
            _clearance = new float[Width * Height];
        _clearance.AsSpan(0, Width * Height).Fill(MaxDistance);
        foreach (var obstacle in Obstacles)
        {
            if (skip?.Invoke(obstacle) == true)
                continue;
            // What moves occupies the places it reaches soon.
            var travel = obstacle.Velocity * LookAheadSeconds;
            var stops = 1 + (int)MathF.Ceiling(travel.Length() / 0.75f);
            for (var stop = 0; stop < stops; stop++)
                Stamp(obstacle with { Center = obstacle.Center + travel * (stop / MathF.Max(1f, stops - 1f)) });
        }
    }

    public Vector2 CellCenter(int index) => _origin + new Vector2(index % Width, index / Width) * _cell;

    public int CellAt(Vector2 point)
    {
        var x = (int)MathF.Round((point.X - _origin.X) / _cell);
        var y = (int)MathF.Round((point.Y - _origin.Y) / _cell);
        return x < 0 || y < 0 || x >= Width || y >= Height ? -1 : y * Width + x;
    }

    public float ClearanceOf(int cell) => _clearance[cell];

    /// <summary>Distance to the nearest obstacle, or a negative number outside the measured area.</summary>
    public float ClearanceAt(Vector2 point)
    {
        var x = (point.X - _origin.X) / _cell;
        var y = (point.Y - _origin.Y) / _cell;
        if (!(x >= 0f && y >= 0f && x < Width - 1 && y < Height - 1))
            return -1f;
        var index = (int)y * Width + (int)x;
        var near = float.Lerp(_clearance[index], _clearance[index + 1], x - (int)x);
        var far = float.Lerp(_clearance[index + Width], _clearance[index + Width + 1], x - (int)x);
        return float.Lerp(near, far, y - (int)y);
    }

    public Footprint? Nearest(Vector2 point, float within)
    {
        Footprint? nearest = null;
        foreach (var obstacle in Obstacles)
        {
            var distance = obstacle.Distance(point);
            if (distance >= within)
                continue;
            within = distance;
            nearest = obstacle;
        }
        return nearest;
    }

    void IColliderGeometryVisitor.Box(Vector3 center, Quaternion orientation, Vector3 halfSize, bool isStatic, bool isTrigger)
    {
        var x = Vector3.Transform(Vector3.UnitX, orientation) * halfSize.X;
        var y = Vector3.Transform(Vector3.UnitY, orientation) * halfSize.Y;
        var z = Vector3.Transform(Vector3.UnitZ, orientation) * halfSize.Z;
        var rise = MathF.Abs(x.Y) + MathF.Abs(y.Y) + MathF.Abs(z.Y);
        // A fixed slab that leans a little is a ramp to go up, not a wall.
        var tilt = halfSize.Y > 0f ? MathF.Abs(y.Y) / halfSize.Y : 1f;
        if (isTrigger || (isStatic && tilt is < 0.9995f and > WalkableTilt))
            return;
        var longest = Flat(x).LengthSquared() >= Flat(z).LengthSquared() ? Flat(x) : Flat(z);
        if (Flat(y).LengthSquared() > longest.LengthSquared())
            longest = Flat(y);
        var axis = longest.LengthSquared() > 1e-10f ? Vector2.Normalize(longest) : Vector2.UnitX;
        var side = new Vector2(-axis.Y, axis.X);
        Add(center, rise, axis, new(Extent(axis), Extent(side)), 0f, isStatic, isStatic ? "static box" : "moving box");

        float Extent(Vector2 direction) => MathF.Abs(Vector2.Dot(Flat(x), direction)) +
            MathF.Abs(Vector2.Dot(Flat(y), direction)) + MathF.Abs(Vector2.Dot(Flat(z), direction));
    }

    void IColliderGeometryVisitor.Capsule(Vector3 center, Quaternion orientation, float radius, float halfLength, bool isCharacter)
    {
        var along = Vector3.Transform(Vector3.UnitY, orientation) * halfLength;
        var flat = Flat(along);
        var length = flat.Length();
        Add(center, MathF.Abs(along.Y) + radius, length > 1e-5f ? flat / length : Vector2.UnitX, new(length, 0f), radius, false,
            isCharacter ? "character" : "capsule");
    }

    void IColliderGeometryVisitor.Sphere(Vector3 center, float radius) =>
        Add(center, radius, Vector2.UnitX, Vector2.Zero, radius, false, "sphere");

    void IColliderGeometryVisitor.TerrainTriangle(Vector3 a, Vector3 b, Vector3 c)
    {
        var low = MathF.Min(a.Y, MathF.Min(b.Y, c.Y));
        var high = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
        var normal = Vector3.Cross(b - a, c - a);
        if (high <= _bottom || low >= _top || MathF.Abs(normal.Y) > WalkableTilt * normal.Length())
            return;
        Wall(a, b);
        Wall(b, c);
        Wall(c, a);

        void Wall(Vector3 from, Vector3 to)
        {
            var offset = Flat(to - from) * 0.5f;
            var length = offset.Length();
            if (length > 1e-4f)
                Add((from + to) * 0.5f + Vector3.UnitY * ((low + high - from.Y - to.Y) * 0.5f), (high - low) * 0.5f, offset / length, new(length, 0.02f), 0f, true, "mesh wall");
        }
    }

    private void Add(Vector3 center, float rise, Vector2 axis, Vector2 half, float radius, bool isStatic, string kind)
    {
        if (center.Y + rise <= _bottom || center.Y - rise >= _top)
            return;
        var footprint = new Footprint(Flat(center), axis, half, radius, center.Y + rise, default, null, kind);
        // The body that stands where the player stands is the player.
        if (isStatic || footprint.Distance(_self) > 0f)
            Obstacles.Add(footprint);
    }

    private Vector2 FindVelocity(in Footprint obstacle, float seconds)
    {
        var best = 2f;
        var velocity = Vector2.Zero;
        foreach (var before in _previous)
        {
            var distance = Vector2.Distance(before.Center, obstacle.Center);
            if (before.Kind != obstacle.Kind || distance >= best || MathF.Abs(before.Reach - obstacle.Reach) > 0.05f)
                continue;
            best = distance;
            velocity = (obstacle.Center - before.Center) / seconds;
        }
        return velocity;
    }

    private void Stamp(in Footprint obstacle)
    {
        var reach = new Vector2(obstacle.Reach + MaxDistance);
        var low = (obstacle.Center - reach - _origin) / _cell;
        var high = (obstacle.Center + reach - _origin) / _cell;
        var lastX = (int)MathF.Min(Width - 1, high.X);
        var lastY = (int)MathF.Min(Height - 1, high.Y);
        for (var y = (int)MathF.Max(0f, low.Y); y <= lastY; y++)
            for (var x = (int)MathF.Max(0f, low.X); x <= lastX; x++)
            {
                ref var clearance = ref _clearance[y * Width + x];
                clearance = MathF.Min(clearance, obstacle.Distance(_origin + new Vector2(x, y) * _cell));
            }
    }

    private static Vector2 Flat(Vector3 value) => new(value.X, value.Z);
}

/// <summary>Shortest way over the cells of an <see cref="ObstacleMap"/> to a goal, from every cell that reaches it.</summary>
internal sealed class DistanceField
{
    private readonly PriorityQueue<int, float> _open = new();
    private float[] _distance = [];

    public float this[int cell] => _distance[cell];

    /// <summary>Returns false when no free cell lies within <paramref name="goalRadius"/> of the goal.</summary>
    public bool Build(ObstacleMap map, float cellSize, Vector2 goal, float goalRadius, Vector2 start, float extra, Func<int, bool> isFree)
    {
        var count = map.Width * map.Height;
        if (_distance.Length < count)
            _distance = new float[count];
        _distance.AsSpan(0, count).Fill(float.PositiveInfinity);
        _open.Clear();
        for (var i = 0; i < count; i++)
        {
            if (Vector2.Distance(map.CellCenter(i), goal) > goalRadius || !isFree(i))
                continue;
            _distance[i] = 0f;
            _open.Enqueue(i, 0f);
        }
        if (_open.Count == 0)
            return false;

        var first = map.CellAt(start);
        var limit = float.PositiveInfinity;
        while (_open.TryDequeue(out var cell, out var distance) && distance <= limit)
        {
            if (distance > _distance[cell])
                continue;
            if (cell == first)
                limit = distance + extra;
            var x = cell % map.Width;
            var y = cell / map.Width;
            for (var i = 0; i < 9; i++)
            {
                var (nextX, nextY) = (x + i % 3 - 1, y + i / 3 - 1);
                if (i == 4 || nextX < 0 || nextY < 0 || nextX >= map.Width || nextY >= map.Height)
                    continue;
                var next = nextY * map.Width + nextX;
                var length = distance + cellSize * (i % 2 == 0 ? 1.41421356f : 1f);
                // The start may touch something. Every other cell has to be free.
                if (length >= _distance[next] || (next != first && !isFree(next)))
                    continue;
                _distance[next] = length;
                _open.Enqueue(next, length);
            }
        }
        return true;
    }
}
