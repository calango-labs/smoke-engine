using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>Camera distances in world units for a mesh pose. The lower bound is inclusive and the upper bound is exclusive.</summary>
public readonly struct MeshDistanceRange : IEquatable<MeshDistanceRange>
{
    private readonly double _minimumSquared;
    private readonly double _maximumSquared;

    /// <param name="minimum">The nearest distance at which to draw the mesh.</param>
    /// <param name="maximum">The distance at which to stop drawing, or positive infinity.</param>
    public MeshDistanceRange(float minimum, float maximum = float.PositiveInfinity)
    {
        if (!float.IsFinite(minimum) || minimum < 0f)
            throw new ArgumentOutOfRangeException(nameof(minimum));
        if (!(maximum > minimum))
            throw new ArgumentOutOfRangeException(nameof(maximum));
        _minimumSquared = (double)minimum * minimum;
        _maximumSquared = float.IsPositiveInfinity(maximum) ? 0 : (double)maximum * maximum;
    }

    /// <summary>Tests whether both ranges have the same distance limits.</summary>
    public bool Equals(MeshDistanceRange other) =>
        _minimumSquared.Equals(other._minimumSquared) && _maximumSquared.Equals(other._maximumSquared);

    public override bool Equals(object? obj) => obj is MeshDistanceRange other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(_minimumSquared, _maximumSquared);

    /// <summary>Tests the camera distance to the instance origin. The default range accepts all distances.</summary>
    public bool Contains(Vector3 eye, Vector3 origin)
    {
        if (_minimumSquared == 0 && _maximumSquared == 0)
            return true;
        var x = (double)eye.X - origin.X;
        var y = (double)eye.Y - origin.Y;
        var z = (double)eye.Z - origin.Z;
        var squared = x * x + y * y + z * z;
        return squared >= _minimumSquared && (_maximumSquared == 0 || squared < _maximumSquared);
    }

    /// <summary>
    /// Evaluates a smooth [0, 1] fade factor across <paramref name="fadeBandMeters"/> inside the near/far bounds.
    /// </summary>
    public float EvaluateFadeFactor(Vector3 eye, Vector3 origin, float fadeBandMeters)
    {
        if (fadeBandMeters <= 0f || (_minimumSquared == 0 && _maximumSquared == 0))
            return 1f;

        var x = (double)eye.X - origin.X;
        var y = (double)eye.Y - origin.Y;
        var z = (double)eye.Z - origin.Z;
        var squared = x * x + y * y + z * z;
        var distance = MathF.Sqrt((float)squared);
        var factor = 1f;

        if (_minimumSquared > 0)
        {
            var minDist = MathF.Sqrt((float)_minimumSquared);
            if (distance < minDist)
                return 0f;
            if (distance < minDist + fadeBandMeters)
                factor *= (distance - minDist) / fadeBandMeters;
        }

        if (_maximumSquared > 0)
        {
            var maxDist = MathF.Sqrt((float)_maximumSquared);
            if (distance >= maxDist)
                return 0f;
            if (distance > maxDist - fadeBandMeters)
                factor *= (maxDist - distance) / fadeBandMeters;
        }

        return Math.Clamp(factor, 0f, 1f);
    }
}
