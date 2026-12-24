using System.Numerics;

namespace Smoke.Animation;

/// <summary>
/// Pole positions for two-bone limbs from a bend direction carried with the body (the pelvis, the chest) instead of a
/// fixed world point, so the knee or elbow follows the limb as the body turns. The bend direction is the hint with the
/// part along the limb removed: it changes smoothly with the limb everywhere except where the limb lines up exactly with
/// the hint (a bend direction cannot be defined there, and any rule must switch sides as the limb passes through), so
/// choose a hint the limb stays well clear of.
/// </summary>
public static class LimbPole
{
    /// <summary>Below this share of the hint left perpendicular to the limb axis the hint is treated as lined up with the limb.</summary>
    private const float AlignedShare = 1e-3f;

    /// <summary>
    /// A pole point for the limb from <paramref name="root"/> to <paramref name="target"/> whose middle joint should bend
    /// toward <paramref name="hint"/> (a direction, not a point), one meter from <paramref name="root"/>. When the hint lines
    /// up with the limb the bend goes to the direction at right angles to the limb and to <paramref name="fallbackSide"/>
    /// (the body's side axis).
    /// </summary>
    public static Vector3 FromHint(Vector3 root, Vector3 target, Vector3 hint, Vector3 fallbackSide)
    {
        var axis = target - root;
        var length = axis.Length();
        if (length < 1e-5f || hint.LengthSquared() < 1e-10f)
            return root + (hint.LengthSquared() < 1e-10f ? Vector3.UnitZ * -1f : Vector3.Normalize(hint));
        axis /= length;
        hint = Vector3.Normalize(hint);

        var perpendicular = hint - Vector3.Dot(hint, axis) * axis;
        var share = perpendicular.Length();
        if (share >= AlignedShare)
            return root + perpendicular / share;

        var alternative = Vector3.Cross(fallbackSide, axis);
        if (alternative.LengthSquared() < 1e-8f)
            alternative = Vector3.Cross(Vector3.UnitY, axis);
        return root + Vector3.Normalize(alternative);
    }
}
