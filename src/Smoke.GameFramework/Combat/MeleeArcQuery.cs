using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Combat;

/// <summary>
/// A frontal melee reach: a horizontal radius, an arc around the attack direction in XZ and a vertical tolerance,
/// so a strike reaches targets on the same layer but not those on a bridge above or a trench below. The caller
/// tests occlusion.
/// </summary>
public readonly struct MeleeArcQuery
{
    private readonly float _radiusSquared;
    private readonly float _halfArcCosine;
    private readonly float _verticalTolerance;
    private readonly Vector2 _direction;

    /// <param name="radius">Maximum horizontal distance in the caller's world units.</param>
    /// <param name="halfArcCosine">Cosine of the angle from the attack direction to the edge of the arc.</param>
    /// <param name="attackDirection">The attack direction; only its horizontal XZ part is used and it must not be vertical.</param>
    /// <param name="verticalTolerance">Largest absolute height difference between attacker and target.</param>
    public MeleeArcQuery(float radius, float halfArcCosine, Vector3 attackDirection, float verticalTolerance)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(radius);
        ArgumentOutOfRangeException.ThrowIfNotInRange(halfArcCosine, -1f, 1f);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(verticalTolerance);
        var horizontal = new Vector2(attackDirection.X, attackDirection.Z);
        var length = horizontal.Length();
        if (!float.IsFinite(length) || length < 1e-6f)
            throw new ArgumentException("The attack direction needs a finite horizontal component.", nameof(attackDirection));
        _radiusSquared = radius * radius;
        _halfArcCosine = halfArcCosine;
        _verticalTolerance = verticalTolerance;
        _direction = horizontal / length;
    }

    /// <summary>The unit attack direction in XZ, with Z in the Y component.</summary>
    public Vector2 Direction => _direction;

    /// <summary>Tests an offset from the attacker's feet to a target's feet.</summary>
    public bool Contains(Vector3 offset)
    {
        if (!(MathF.Abs(offset.Y) <= _verticalTolerance))
            return false;
        var horizontal = new Vector2(offset.X, offset.Z);
        var distanceSquared = horizontal.LengthSquared();
        if (!(distanceSquared <= _radiusSquared))
            return false;
        // A target overlapping the attacker has no meaningful direction and is always reached.
        return distanceSquared < 1e-8f || Vector2.Dot(_direction, horizontal) >= MathF.Sqrt(distanceSquared) * _halfArcCosine;
    }

    /// <summary>The squared horizontal distance for choosing the nearest of several reachable targets.</summary>
    public static float DistanceSquared(Vector3 offset) => offset.X * offset.X + offset.Z * offset.Z;
}
