using Smoke.Physics;
using System.Numerics;

namespace Smoke.World;

public readonly record struct DestructiblePropRecord(
    PhysicsStaticId StaticId,
    VehicleContactResistance Resistance,
    float BreakImpulseThreshold,
    int DebrisSlot);

/// <summary>
/// Tracks breakable static scene colliders (signs, wooden fences, crates) and removes them while launching
/// pooled debris fragments when struck above their impulse threshold.
/// </summary>
public sealed class DestructiblePropCoordinator
{
    private readonly Dictionary<int, DestructiblePropRecord> _propsByStaticHandle = [];

    public int Count => _propsByStaticHandle.Count;

    public void Register(in DestructiblePropRecord prop)
    {
        if (!prop.StaticId.IsValid)
            throw new ArgumentException("StaticId must be valid.", nameof(prop));
        _propsByStaticHandle[prop.StaticId.GetHashCode()] = prop;
    }

    public bool TryBreak(
        PhysicsWorld world,
        PhysicsStaticId staticId,
        Vector3 impactPoint,
        Vector3 impactDirection,
        float impulse,
        PooledDebrisController? debris = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (!staticId.IsValid)
            return false;

        var key = staticId.GetHashCode();
        if (!_propsByStaticHandle.TryGetValue(key, out var record) || record.StaticId != staticId)
            return false;
        if (impulse < record.BreakImpulseThreshold)
            return false;

        _propsByStaticHandle.Remove(key);
        world.RemoveStatic(staticId);
        if (debris is not null && record.DebrisSlot >= 0)
        {
            var dir = impactDirection.LengthSquared() > 1e-6f ? Vector3.Normalize(impactDirection) : Vector3.UnitZ;
            var launchVel = dir * Math.Clamp(impulse * 0.004f, 2f, 12f) + Vector3.UnitY * 2.5f;
            debris.TryLaunch(record.DebrisSlot, impactPoint + Vector3.UnitY * 0.35f, Quaternion.Identity,
                launchVel, new Vector3(1.8f, 3.2f, -1.4f), lifetimeSeconds: 10f);
        }
        return true;
    }

    public void Clear() => _propsByStaticHandle.Clear();
}
