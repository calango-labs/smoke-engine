using Smoke.Extensions;
using System.Numerics;

namespace Smoke.World;

/// <summary>
/// The ground plan of solid static geometry (floors, slabs, walls) as oriented rectangles on X/Z, bucketed on a coarse grid so a
/// world-wide sampler can ask whether a point lies under one. Build it once at load; queries are read-only and thread-safe.
/// </summary>
public sealed class GroundFootprintCatalog
{
    private const float BucketMeters = 32f;
    private readonly List<Footprint> _footprints = [];
    private readonly Dictionary<long, List<int>> _buckets = [];

    private readonly record struct Footprint(Vector2 Center, Vector2 AxisX, Vector2 HalfExtents);

    public int Count => _footprints.Count;

    /// <summary>Adds the ground plan of a box: its center, half size and rotation, all in world space.</summary>
    public void AddBox(Vector3 center, Vector3 halfExtents, Quaternion rotation)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(center);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(halfExtents);
        // The footprint of a box tilted only about Y: its local X axis projected on the ground.
        var axis3 = Vector3.Transform(Vector3.UnitX, rotation);
        var axis = new Vector2(axis3.X, axis3.Z);
        axis = axis.LengthSquared() > 1e-6f ? Vector2.Normalize(axis) : Vector2.UnitX;
        var depth3 = Vector3.Transform(Vector3.UnitZ, rotation);
        var half = new Vector2(halfExtents.X * MathF.Abs(Vector2.Dot(new Vector2(axis3.X, axis3.Z), axis)) +
                               halfExtents.Z * MathF.Abs(Vector2.Dot(new Vector2(depth3.X, depth3.Z), axis)),
                               halfExtents.X * MathF.Abs(Cross(new Vector2(axis3.X, axis3.Z), axis)) +
                               halfExtents.Z * MathF.Abs(Cross(new Vector2(depth3.X, depth3.Z), axis)));
        var footprint = new Footprint(new Vector2(center.X, center.Z), axis, half);
        var index = _footprints.Count;
        _footprints.Add(footprint);
        var reach = half.Length();
        var minX = (int)MathF.Floor((footprint.Center.X - reach) / BucketMeters);
        var maxX = (int)MathF.Floor((footprint.Center.X + reach) / BucketMeters);
        var minZ = (int)MathF.Floor((footprint.Center.Y - reach) / BucketMeters);
        var maxZ = (int)MathF.Floor((footprint.Center.Y + reach) / BucketMeters);
        for (var bz = minZ; bz <= maxZ; bz++)
        {
            for (var bx = minX; bx <= maxX; bx++)
            {
                var key = Key(bx, bz);
                if (!_buckets.TryGetValue(key, out var list))
                    _buckets.Add(key, list = []);
                list.Add(index);
            }
        }
    }

    /// <summary>True when (<paramref name="x"/>, <paramref name="z"/>) lies within <paramref name="margin"/> metres of a footprint.</summary>
    public bool Covers(float x, float z, float margin = 0f)
    {
        if (!_buckets.TryGetValue(Key((int)MathF.Floor(x / BucketMeters), (int)MathF.Floor(z / BucketMeters)), out var list))
            return false;
        var point = new Vector2(x, z);
        foreach (var index in list)
        {
            var footprint = _footprints[index];
            var offset = point - footprint.Center;
            var along = MathF.Abs(Vector2.Dot(offset, footprint.AxisX));
            var across = MathF.Abs(Cross(offset, footprint.AxisX));
            if (along <= footprint.HalfExtents.X + margin && across <= footprint.HalfExtents.Y + margin)
                return true;
        }
        return false;
    }

    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    private static long Key(int x, int z) => ((long)x << 32) | (uint)z;
}
