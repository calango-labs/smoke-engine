using Smoke.World;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Vehicles;

/// <summary>Applies buoyancy and drag at four chassis points and returns mean immersion.</summary>
public static class VehicleBuoyancy
{
    public static float Apply(PhysicsWorld world, VehicleController vehicle, WaterDepthGrid water,
        float dt, float displacement, float wheelDrag, float immersionDrag)
    {
        var pose = vehicle.State;
        var settings = vehicle.Settings;
        var center = pose.Position;
        var mass = settings.ChassisMassKg;
        var gravity = MathF.Max(0, -world.Gravity.Y);
        float sum = 0;
        for (int i = 0; i < 4; i++)
        {
            float side = (i & 1) == 0 ? -1 : 1;
            float end = i < 2 ? 1 : -1;
            var arm = pose.Right * (side * settings.ChassisSize.X * 0.39f)
                + pose.Forward * (end * settings.ChassisSize.Z * 0.34f);
            var point = center + arm;
            float bottom = point.Y - settings.ChassisSize.Y * 0.5f;
            float depth = water.Depth(point.X, point.Z, bottom);
            float fraction = Math.Clamp(depth / settings.ChassisSize.Y, 0, 1);
            sum += fraction;
            if (fraction == 0 && wheelDrag == 0) continue;
            var velocity = pose.LinearVelocity + Vector3.Cross(pose.AngularVelocity, arm);
            var horizontal = new Vector3(velocity.X, 0, velocity.Z);
            float drag = wheelDrag + fraction * immersionDrag;
            float damping = drag * (0.9f + horizontal.Length() * 0.31f);
            var impulse = -horizontal * Math.Min(0.35f, damping * dt);
            impulse.Y = gravity * displacement * fraction * dt - velocity.Y * Math.Min(0.32f, 3.8f * fraction * dt);
            if (impulse.LengthSquared() > 1e-12f)
                world.ApplyImpulseAtPoint(vehicle.ChassisBodyId, impulse * (mass * 0.25f), point);
        }
        return sum * 0.25f;
    }
}
