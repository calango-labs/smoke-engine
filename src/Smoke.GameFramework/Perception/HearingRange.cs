using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Perception;

/// <summary>Omnidirectional hearing range for a planar or spatial simulation. The caller handles sound occlusion.</summary>
public readonly struct HearingRange
{
    private readonly double _radiusSquared;

    /// <summary>Farthest distance heard.</summary>
    public float Radius => (float)Math.Sqrt(_radiusSquared);

    /// <param name="radius">Maximum audible distance in the caller's world units.</param>
    public HearingRange(float radius)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(radius);
        _radiusSquared = (double)radius * radius;
    }

    private HearingRange(double radiusSquared) => _radiusSquared = radiusSquared;

    /// <summary>Returns a range with the radius scaled by a finite, non-negative multiplier.</summary>
    public HearingRange WithRadiusScale(float multiplier)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(multiplier);
        return new HearingRange(_radiusSquared * multiplier * (double)multiplier);
    }

    /// <summary>Tests an offset from the listener to a sound on a plane.</summary>
    public bool Contains(Vector2 offset) => Squared(offset.X) + Squared(offset.Y) <= _radiusSquared;

    /// <summary>Tests an offset from the listener to a sound in three dimensions.</summary>
    public bool Contains(Vector3 offset) => Squared(offset.X) + Squared(offset.Y) + Squared(offset.Z) <= _radiusSquared;

    private static double Squared(float value) => (double)value * value;
}
