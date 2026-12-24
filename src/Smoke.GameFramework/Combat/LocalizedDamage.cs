using System.Numerics;

namespace Smoke.Combat;

/// <summary>An ordered hit region in character space. Distances are relative to the supplied origin.</summary>
public readonly record struct HitRegion(
    float MinimumHeight, float MaximumHeight,
    float MinimumLateralDistance, float MaximumLateralDistance,
    float MinimumForwardDistance, float DamageMultiplier,
    ulong LeftPart = 0, ulong RightPart = 0, float DetachThreshold = float.PositiveInfinity,
    ulong BlockedByMissingParts = 0, bool FatalOnDetach = false);

public readonly record struct LocalizedHit(float Damage, ulong DetachedPart);

public static class LocalizedDamage
{
    /// <summary>Resolves the first matching region. A caller can put specific detach regions before broader damage regions.</summary>
    public static LocalizedHit Resolve(ReadOnlySpan<HitRegion> regions, ulong missingParts, float baseDamage,
        Vector3 contact, Vector3 origin, Vector2 facing)
    {
        var offset = contact - origin;
        var horizontal = new Vector2(offset.X, offset.Z);
        var side = Vector2.Dot(horizontal, new Vector2(-facing.Y, facing.X));
        var lateral = MathF.Abs(side);
        var forward = Vector2.Dot(horizontal, facing);

        foreach (ref readonly var region in regions)
        {
            if (offset.Y < region.MinimumHeight || offset.Y > region.MaximumHeight ||
                lateral < region.MinimumLateralDistance || lateral > region.MaximumLateralDistance ||
                forward < region.MinimumForwardDistance)
                continue;

            var part = side < 0f ? region.LeftPart : region.RightPart;
            if (part != 0 && baseDamage >= region.DetachThreshold &&
                (missingParts & (part | region.BlockedByMissingParts)) == 0)
                return new LocalizedHit(region.FatalOnDetach ? float.MaxValue : baseDamage * region.DamageMultiplier, part);

            return new LocalizedHit(baseDamage * region.DamageMultiplier, 0);
        }

        return new LocalizedHit(baseDamage, 0);
    }
}
