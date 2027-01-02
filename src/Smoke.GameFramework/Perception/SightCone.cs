using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Perception;

/// <summary>Range and horizontal field-of-view checks for a sight query. The caller tests occlusion.</summary>
public readonly struct SightCone
{
    private readonly float _rangeSquared;
    private readonly float _halfAngleCosine;

    /// <summary>Farthest distance seen.</summary>
    public float Range => MathF.Sqrt(_rangeSquared);
    /// <summary>Cosine of the angle between the facing direction and each side.</summary>
    public float HalfAngleCosine => _halfAngleCosine;

    private SightCone(float rangeSquared, float halfAngleCosine, bool _)
    {
        _rangeSquared = rangeSquared;
        _halfAngleCosine = halfAngleCosine;
    }

    /// <param name="range">Maximum distance in the caller's world units.</param>
    /// <param name="halfAngleCosine">Cosine of the angle from the forward axis to the edge of the field of view.</param>
    public SightCone(float range, float halfAngleCosine)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(range);
        ArgumentOutOfRangeException.ThrowIfNotInRange(halfAngleCosine, -1f, 1f);
        _rangeSquared = range * range;
        _halfAngleCosine = halfAngleCosine;
    }

    /// <summary>Returns a cone with the range scaled by a finite, non-negative multiplier and the same field of view.</summary>
    public SightCone WithRangeScale(float multiplier)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(multiplier);
        return new SightCone(_rangeSquared * multiplier * multiplier, _halfAngleCosine, false);
    }

    /// <summary>Tests a target offset on a plane. Facing must be a unit direction or zero to see in all directions.</summary>
    public bool Contains(Vector2 offset, Vector2 facing)
    {
        var distanceSquared = offset.LengthSquared();
        return distanceSquared <= _rangeSquared && IsInFieldOfView(offset, facing, distanceSquared);
    }

    /// <summary>Tests full 3D distance and horizontal field of view in a Y-up world.</summary>
    /// <param name="offset">The offset from the observer to the target.</param>
    /// <param name="facing">A horizontal unit direction in XZ, or zero to see in all directions.</param>
    public bool Contains(Vector3 offset, Vector2 facing)
    {
        if (!(offset.LengthSquared() <= _rangeSquared))
            return false;
        var horizontal = new Vector2(offset.X, offset.Z);
        return IsInFieldOfView(horizontal, facing, horizontal.LengthSquared());
    }

    private bool IsInFieldOfView(Vector2 offset, Vector2 facing, float distanceSquared) =>
        facing == Vector2.Zero || Vector2.Dot(facing, offset) >= MathF.Sqrt(distanceSquared) * _halfAngleCosine;
}
