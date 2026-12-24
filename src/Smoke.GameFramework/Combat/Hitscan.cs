using Smoke.Physics;
using System.Numerics;

namespace Smoke.Combat;

public readonly record struct HitscanResult(Vector3 Direction, Vector3 EndPoint, bool Hit, PhysicsRayHit Contact);

public static class Hitscan
{
    /// <summary>Traces from the muzzle, excluding the firing character.</summary>
    public static HitscanResult Trace(IRaycastSource world, Vector3 muzzle, Vector3 direction,
        Vector3 fallbackDirection, float range, CollisionLayer mask, CharacterController? shooter)
    {
        direction = Vector3.Normalize(direction.LengthSquared() > 1e-8f ? direction : fallbackDirection);
        var hit = world.Raycast(muzzle, direction, range, mask, shooter, out var contact);
        return new(direction, hit ? contact.Position : muzzle + direction * range, hit, contact);
    }
}
