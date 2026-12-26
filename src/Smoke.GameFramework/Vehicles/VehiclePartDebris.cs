using Smoke.Physics;
using System.Numerics;

namespace Smoke.Vehicles;

/// <summary>Turns a newly detached physical part into a pooled body at the caller's authored pivot.</summary>
public static class VehiclePartDebris
{
    public static bool TryLaunch(PooledDebrisController pool, int slot, Vector3 localPivot,
        in VehicleContact contact, in VehicleState chassis, float lifetimeSeconds = 12f)
    {
        if (slot < 0)
            return false;
        var outward = contact.WorldOutwardNormal;
        var separation = Math.Clamp(contact.ClosingSpeed * 0.24f, 1.5f, 8f);
        var position = chassis.Position + Vector3.Transform(localPivot, chassis.Orientation);
        var angularVelocity = Vector3.Cross(outward, Vector3.UnitY) * 3f + Vector3.UnitY * 1.5f;
        return pool.TryLaunch(slot, position, chassis.Orientation,
            chassis.LinearVelocity + outward * separation + Vector3.UnitY, angularVelocity, lifetimeSeconds);
    }
}
