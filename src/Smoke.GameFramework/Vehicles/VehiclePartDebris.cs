using Smoke.Physics;
using System.Numerics;

namespace Smoke.Vehicles;

/// <summary>Turns a newly detached physical part into a pooled body at the caller's authored pivot.</summary>
public static class VehiclePartDebris
{
    public static bool TryLaunch(PooledDebrisController pool, int slot, VehiclePart part, Vector3 localPivot,
        in VehicleImpactEvent impact, in VehicleState chassis)
    {
        if (slot < 0 || (impact.Outcome.NewlyDetachedParts & (1 << (int)part)) == 0)
            return false;
        var outward = impact.Contact.WorldOutwardNormal;
        var separation = Math.Clamp(impact.Contact.ClosingSpeed * 0.24f, 1.5f, 8f);
        var position = chassis.Position + Vector3.Transform(localPivot, chassis.Orientation);
        var angularVelocity = Vector3.Cross(outward, Vector3.UnitY) * 3f + Vector3.UnitY * 1.5f;
        return pool.TryLaunch(slot, position, chassis.Orientation,
            chassis.LinearVelocity + outward * separation + Vector3.UnitY, angularVelocity, lifetimeSeconds: 12f);
    }
}
