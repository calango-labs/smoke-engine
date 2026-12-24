using Smoke.World;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Vehicles;

/// <summary>Water retained by a vehicle after the surrounding surface has receded.</summary>
public readonly record struct VehicleFlooding(bool Hydrolocked, float CabinFill);

/// <summary>Four independent displaced volumes and velocity-dependent resistance in still water.</summary>
public struct VehicleWater
{
    private float _intakeTime;
    private Vector4 _gripLoss;
    public readonly float WheelGripLoss(int index) => _gripLoss[index];
    public VehicleFlooding Flooding { get; private set; }
    public float WheelDepth { get; private set; }
    public float Immersion { get; private set; }
    public float IntakeDepth { get; private set; }
    public float GripLoss { get; private set; }
    public bool RiderUnseated { get; private set; }
    public bool Deep => RiderUnseated || Immersion > 0.65f;
    public bool CanStart => !Flooding.Hydrolocked && (IntakeDepth <= 0 || _intakeTime > 0);

    public void Restore(VehicleFlooding flooding)
    {
        this = default;
        Flooding = flooding;
    }

    public void Repair() => Flooding = Flooding with { Hydrolocked = false };

    public void Step(PhysicsWorld world, VehicleController vehicle, WaterDepthGrid water,
        float dt, bool running, int cargoCount)
    {
        var pose = vehicle.State;
        var settings = vehicle.Settings;
        bool bike = vehicle.ActiveWheelCount == 2;
        float mass = settings.ChassisMassKg;
        float gravity = MathF.Max(0, -world.Gravity.Y);
        var center = pose.Position;
        var intake = center + pose.Forward * (bike ? 0.14f : 1.45f) + pose.Up * (bike ? -0.14f : 0.12f);
        IntakeDepth = water.Depth(intake.X, intake.Z, intake.Y);
        _intakeTime = running && IntakeDepth > 0 ? _intakeTime + dt : 0;
        if (_intakeTime >= 0.22f)
            Flooding = Flooding with { Hydrolocked = true };

        float tireDepth = 0;
        float speed = new Vector2(pose.LinearVelocity.X, pose.LinearVelocity.Z).Length();
        float gripLoss = 0;
        _gripLoss = default;
        for (int i = 0; i < vehicle.ActiveWheelCount; i++)
        {
            var wheel = pose.Wheels[i];
            var bottom = wheel.IsGrounded ? wheel.ContactPoint
                : center + Vector3.Transform(vehicle.LocalWheelOffset(i), pose.Orientation)
                    - pose.Up * (settings.SuspensionRestLength + settings.WheelRadius);
            float localDepth = water.Depth(bottom.X, bottom.Z, bottom.Y);
            tireDepth += localDepth;
            float coverage = Math.Clamp(localDepth / (2 * settings.WheelRadius), 0, 1);
            _gripLoss[i] = Math.Min(0.88f, coverage * (bike ? 0.73f : 0.52f) + Math.Min(0.28f, coverage * speed * 0.026f));
            gripLoss += _gripLoss[i];
        }
        WheelDepth = tireDepth / vehicle.ActiveWheelCount;
        float wet = Math.Clamp(WheelDepth / (2 * settings.WheelRadius), 0, 1);
        GripLoss = gripLoss / vehicle.ActiveWheelCount;
        bool wasUnseated = RiderUnseated;
        RiderUnseated = bike && (WheelDepth >= 0.59f || WheelDepth * speed > 3.6f && WheelDepth > 0.26f ||
            wasUnseated && WheelDepth > 0.25f);
        if (RiderUnseated && !wasUnseated && pose.Up.Y > 0.8f)
        {
            // Once the wheels lose support the rider cannot balance the bike. Tip toward the lower side.
            float side = pose.Right.Y > 0 ? -1 : 1;
            world.ApplyAngularImpulse(vehicle.ChassisBodyId, pose.Forward * (side * mass * 0.08f));
        }

        // A sealed cab displaces more than the truck's weight for a short time. Flooding
        // vents that trapped air. The open frame of the motorbike never floats.
        float displacement = bike ? 0.17f : float.Lerp(1.46f, 0.21f, Flooding.CabinFill) / (1 + 0.035f * cargoCount);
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
            if (fraction == 0 && wet == 0) continue;
            var velocity = pose.LinearVelocity + Vector3.Cross(pose.AngularVelocity, arm);
            var horizontal = new Vector3(velocity.X, 0, velocity.Z);
            float drag = wet * (bike ? 0.33f : 0.13f) + fraction * (bike ? 1.65f : 0.72f);
            float damping = drag * (0.9f + horizontal.Length() * 0.31f);
            var impulse = -horizontal * Math.Min(0.35f, damping * dt);
            impulse.Y = gravity * displacement * fraction * dt - velocity.Y * Math.Min(0.32f, 3.8f * fraction * dt);
            if (impulse.LengthSquared() > 1e-12f)
                world.ApplyImpulseAtPoint(vehicle.ChassisBodyId, impulse * (mass * 0.25f), point);
        }
        Immersion = sum * 0.25f;
        if (!bike)
        {
            float fillRate = Immersion > 0.48f ? (Immersion - 0.48f) * 0.64f : Immersion < 0.1f ? -0.075f : 0;
            Flooding = Flooding with { CabinFill = Math.Clamp(Flooding.CabinFill + dt * fillRate, 0, 1) };
        }
    }
}
