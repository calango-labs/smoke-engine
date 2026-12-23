using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Mathematics;

/// <summary>A closed 3D sphere.</summary>
public readonly record struct BoundingSphere
{
    public BoundingSphere(Vector3 center, float radius)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(center);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(radius);
        Center = center;
        Radius = radius;
    }

    public Vector3 Center { get; }
    public float Radius { get; }

    public bool Contains(Vector3 point) => Vector3.DistanceSquared(Center, point) <= Radius * Radius;

    public bool Intersects(BoundingSphere other)
    {
        var sum = Radius + other.Radius;
        return Vector3.DistanceSquared(Center, other.Center) <= sum * sum;
    }

    public bool Intersects(BoundingBox3 box) => box.DistanceSquared(Center) <= Radius * Radius;
}

/// <summary>A 3D ray with origin and unit direction.</summary>
public readonly record struct Ray3
{
    public Ray3(Vector3 origin, Vector3 direction)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(origin);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonZero(direction);
        Origin = origin;
        Direction = Vector3.Normalize(direction);
    }

    public Vector3 Origin { get; }
    public Vector3 Direction { get; }

    public Vector3 GetPoint(float distance) => Origin + Direction * distance;
}

/// <summary>An upright capsule defined by feet position, total height, and radius in a Y-up world.</summary>
public readonly record struct UprightCapsule
{
    public UprightCapsule(Vector3 feetPosition, float height, float radius)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(feetPosition);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(radius);
        ArgumentOutOfRangeException.ThrowIfNotFinite(height);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 2f * radius);
        FeetPosition = feetPosition;
        Height = height;
        Radius = radius;
    }

    public Vector3 FeetPosition { get; }
    public float Height { get; }
    public float Radius { get; }

    /// <summary>Tests whether two upright capsules overlap.</summary>
    public bool Overlaps(in UprightCapsule other, float clearance = 0f)
    {
        var dx = FeetPosition.X - other.FeetPosition.X;
        var dz = FeetPosition.Z - other.FeetPosition.Z;
        var sum = Radius + other.Radius + clearance;
        var horizontalSquared = dx * dx + dz * dz;
        if (horizontalSquared >= sum * sum)
            return false;

        var bottomA = FeetPosition.Y + Radius;
        var topA = FeetPosition.Y + Height - Radius;
        var bottomB = other.FeetPosition.Y + other.Radius;
        var topB = other.FeetPosition.Y + other.Height - other.Radius;
        var dy = topA < bottomB ? bottomB - topA : topB < bottomA ? bottomA - topB : 0f;
        return horizontalSquared + dy * dy < sum * sum;
    }
}
