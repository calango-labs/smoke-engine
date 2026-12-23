using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Mathematics;

/// <summary>A closed axis-aligned box. Its default value is the single point at the origin.</summary>
public readonly record struct BoundingBox3
{
    public BoundingBox3(Vector3 min, Vector3 max)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(min);
        ArgumentOutOfRangeException.ThrowIfNotFinite(max);
        if (!IsAtMost(min, max))
            throw new ArgumentOutOfRangeException(nameof(max), "The maximum corner must be at or above the minimum on each axis.");

        Min = min;
        Max = max;
    }

    public Vector3 Min { get; }
    public Vector3 Max { get; }
    public Vector3 Center => (Min + Max) * 0.5f;
    public Vector3 Size => Max - Min;
    public Vector3 Extents => (Max - Min) * 0.5f;

    /// <summary>Creates the tightest axis-aligned box containing all supplied points.</summary>
    public static BoundingBox3 CreateFromPoints(ReadOnlySpan<Vector3> points)
    {
        if (points.IsEmpty)
            throw new ArgumentException("At least one point is required.", nameof(points));
        var min = points[0];
        var max = points[0];
        for (var i = 1; i < points.Length; i++)
        {
            min = Vector3.Min(min, points[i]);
            max = Vector3.Max(max, points[i]);
        }
        return new BoundingBox3(min, max);
    }

    /// <summary>Checks whether the point lies inside the box or on its boundary.</summary>
    public bool Contains(Vector3 point) => IsAtMost(Min, point) && IsAtMost(point, Max);

    /// <summary>Checks whether the two boxes share any points, including boundary contact.</summary>
    /// <summary>Squared minimum distance from a closed segment to this box, using a bounded convex search.</summary>
    public float DistanceSquared(Vector3 start, Vector3 end)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(start);
        ArgumentOutOfRangeException.ThrowIfNotFinite(end);
        var low = 0f;
        var high = 1f;
        for (var iteration = 0; iteration < 48; iteration++)
        {
            var first = low + (high - low) / 3f;
            var second = high - (high - low) / 3f;
            if (DistanceSquared(Vector3.Lerp(start, end, first)) <= DistanceSquared(Vector3.Lerp(start, end, second)))
                high = second;
            else
                low = first;
        }
        return MathF.Min(MathF.Min(DistanceSquared(start), DistanceSquared(end)),
            DistanceSquared(Vector3.Lerp(start, end, (low + high) * 0.5f)));
    }

    public bool Intersects(BoundingBox3 other) => IsAtMost(Min, other.Max) && IsAtMost(other.Min, Max);

    /// <summary>Moves both corners by the given displacement.</summary>
    public BoundingBox3 Translate(Vector3 displacement) => new(Min + displacement, Max + displacement);

    /// <summary>Returns the box expanded to include <paramref name="point"/>.</summary>
    public BoundingBox3 Encapsulate(Vector3 point) => new(Vector3.Min(Min, point), Vector3.Max(Max, point));

    /// <summary>Returns the box expanded to include <paramref name="other"/>.</summary>
    public BoundingBox3 Encapsulate(BoundingBox3 other) => new(Vector3.Min(Min, other.Min), Vector3.Max(Max, other.Max));

    /// <summary>Expands both sides of each axis by the non-negative half-delta.</summary>
    public BoundingBox3 Expand(Vector3 halfDelta) => new(Min - halfDelta, Max + halfDelta);

    /// <summary>Returns the axis-aligned box enclosing this box after applying <paramref name="transform"/>.</summary>
    public BoundingBox3 Transform(in Transform3 transform)
    {
        var center = transform.TransformPoint(Center);
        var scaledExtents = Extents * Vector3.Abs(transform.Scale);
        var rotation = Matrix4x4.CreateFromQuaternion(transform.Orientation);
        var worldExtents = new Vector3(
            MathF.Abs(rotation.M11) * scaledExtents.X + MathF.Abs(rotation.M21) * scaledExtents.Y + MathF.Abs(rotation.M31) * scaledExtents.Z,
            MathF.Abs(rotation.M12) * scaledExtents.X + MathF.Abs(rotation.M22) * scaledExtents.Y + MathF.Abs(rotation.M32) * scaledExtents.Z,
            MathF.Abs(rotation.M13) * scaledExtents.X + MathF.Abs(rotation.M23) * scaledExtents.Y + MathF.Abs(rotation.M33) * scaledExtents.Z);
        return new BoundingBox3(center - worldExtents, center + worldExtents);
    }

    /// <summary>Returns the squared Euclidean distance from <paramref name="point"/> to the box (0 when inside).</summary>
    public float DistanceSquared(Vector3 point)
    {
        var clamped = Vector3.Clamp(point, Min, Max);
        return Vector3.DistanceSquared(point, clamped);
    }

    private static bool IsAtMost(Vector3 value, Vector3 upperBound) =>
        value.X <= upperBound.X && value.Y <= upperBound.Y && value.Z <= upperBound.Z;
}
