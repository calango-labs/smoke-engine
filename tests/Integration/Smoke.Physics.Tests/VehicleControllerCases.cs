using System.Numerics;

namespace Smoke.Physics.Tests;

internal static class VehicleControllerCases
{
    public static void ValidateSuspensionSettlesOnFlatGround()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(200f, 1f, 200f), new Vector3(0f, -0.5f, 0f));

        using var vehicle = new VehicleController(world, new Vector3(0f, 1.2f, 0f), Quaternion.Identity);
        const float dt = 1f / 60f;
        VehicleState state = default;

        for (var i = 0; i < 180; i++)
        {
            vehicle.ApplyForces(new VehicleInput(0f, 0f, Brake: 0.5f), dt);
            world.Step(dt);
            state = vehicle.RefreshState();
        }

        if (state.GroundedWheelCount != VehicleController.WheelCount)
            throw new InvalidOperationException($"Expected all 4 wheels grounded after settling, got {state.GroundedWheelCount}.");
        if (state.Position.Y is < 0.45f or > 1.35f)
            throw new InvalidOperationException($"Unexpected settled vehicle height: {state.Position.Y:F3} m.");
        if (MathF.Abs(state.LinearVelocity.Y) > 0.15f)
            throw new InvalidOperationException($"Vehicle failed to settle vertically: vy={state.LinearVelocity.Y:F3}.");

        for (var w = 0; w < VehicleController.WheelCount; w++)
        {
            var wheel = state.Wheels[w];
            if (!wheel.IsGrounded || wheel.CompressionRatio <= 0.02f || wheel.CompressionRatio >= 0.98f)
                throw new InvalidOperationException($"Wheel {w} suspension compression out of equilibrium range: {wheel.CompressionRatio:F3}.");
        }
    }

    /// <summary>
    /// A vehicle at rest on a 12 degree slope, along it or across it, with no throttle stays where it settled: the
    /// brakes and tyres hold it against gravity instead of letting it creep downhill.
    /// </summary>
    public static void ValidateStoppedVehicleHoldsOnSlope(VehicleInput input, float yaw, bool crossSlope)
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        var tilt = 12f * MathF.PI / 180f;
        var slope = Quaternion.CreateFromAxisAngle(crossSlope ? Vector3.UnitZ : Vector3.UnitX, tilt);
        world.AddStaticBox(new Vector3(400f, 1f, 400f), new Vector3(0f, -0.5f, 0f), slope);

        var orientation = slope * Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
        using var vehicle = new VehicleController(world, Vector3.Transform(new Vector3(0f, 1.0f, 0f), slope), orientation);
        const float dt = 1f / 60f;

        for (var i = 0; i < 90; i++)
        {
            vehicle.ApplyForces(in input, dt);
            world.Step(dt);
        }

        var settled = vehicle.RefreshState();
        if (settled.GroundedWheelCount != VehicleController.WheelCount)
            throw new InvalidOperationException($"Expected 4 grounded wheels on the slope, got {settled.GroundedWheelCount}.");

        for (var i = 0; i < 300; i++)
        {
            vehicle.ApplyForces(in input, dt);
            world.Step(dt);
        }

        var held = vehicle.RefreshState();
        var drift = Vector3.Distance(held.Position, settled.Position);
        if (drift > 0.05f)
            throw new InvalidOperationException(
                $"Vehicle crept {drift:F3} m down the slope in 5 s (speed {held.LinearVelocity.Length():F3} m/s).");
    }

    /// <summary>From rest on the 12 degree slope, throttle still pulls the vehicle away (the standstill hold lets go).</summary>
    public static void ValidateVehiclePullsAwayOnSlope(float yaw)
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        var slope = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 12f * MathF.PI / 180f);
        world.AddStaticBox(new Vector3(400f, 1f, 400f), new Vector3(0f, -0.5f, 0f), slope);
        using var vehicle = new VehicleController(world, Vector3.Transform(new Vector3(0f, 1.0f, 0f), slope),
            slope * Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));
        const float dt = 1f / 60f;

        for (var i = 0; i < 90; i++)
        {
            vehicle.ApplyForces(default, dt);
            world.Step(dt);
        }

        var start = vehicle.RefreshState();
        var forward = Vector3.Transform(-Vector3.UnitZ, start.Orientation);
        for (var i = 0; i < 120; i++)
        {
            vehicle.ApplyForces(new VehicleInput(Throttle: 1f, Steer: 0f), dt);
            world.Step(dt);
        }

        var advanced = Vector3.Dot(vehicle.RefreshState().Position - start.Position, forward);
        if (advanced < 3f)
            throw new InvalidOperationException($"Vehicle advanced only {advanced:F2} m in 2 s of full throttle on the slope.");
    }

    public static void ValidateAccelerationSteeringAndBraking()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(400f, 1f, 400f), new Vector3(0f, -0.5f, 0f));

        using var vehicle = new VehicleController(world, new Vector3(0f, 0.95f, 0f), Quaternion.Identity);
        const float dt = 1f / 60f;

        // Settle
        for (var i = 0; i < 60; i++)
        {
            vehicle.ApplyForces(default, dt);
            world.Step(dt);
        }

        var startPos = vehicle.RefreshState().Position;

        // Accelerate straight forward (-Z)
        for (var i = 0; i < 120; i++)
        {
            vehicle.ApplyForces(new VehicleInput(Throttle: 1f, Steer: 0f), dt);
            world.Step(dt);
        }

        var accelerated = vehicle.RefreshState();
        if (accelerated.ForwardSpeedMetersPerSecond < 5.0f)
            throw new InvalidOperationException($"Vehicle failed to accelerate: speed={accelerated.ForwardSpeedMetersPerSecond:F2} m/s.");
        if (accelerated.Position.Z >= startPos.Z - 4.0f)
            throw new InvalidOperationException($"Vehicle did not advance along -Z: startZ={startPos.Z:F2}, nowZ={accelerated.Position.Z:F2}.");

        // Steer right (+X) while accelerating
        var preTurnX = accelerated.Position.X;
        for (var i = 0; i < 90; i++)
        {
            vehicle.ApplyForces(new VehicleInput(Throttle: 0.7f, Steer: 1.0f), dt);
            world.Step(dt);
        }

        var turned = vehicle.RefreshState();
        if (turned.Position.X <= preTurnX + 1.5f)
            throw new InvalidOperationException($"Vehicle failed to steer right (+X): preTurnX={preTurnX:F2}, turnedX={turned.Position.X:F2}.");

        // Brake with handbrake to near stop
        for (var i = 0; i < 120; i++)
        {
            vehicle.ApplyForces(new VehicleInput(Throttle: 0f, Steer: 0f, Brake: 1f, Handbrake: true), dt);
            world.Step(dt);
        }

        var stopped = vehicle.RefreshState();
        if (MathF.Abs(stopped.ForwardSpeedMetersPerSecond) > 0.6f)
            throw new InvalidOperationException($"Vehicle failed to brake to stop: speed={stopped.ForwardSpeedMetersPerSecond:F2} m/s.");
    }

    /// <summary>
    /// The motorbike settles on both wheels and stays upright: through a hard throttle, a full-lock turn at speed and
    /// a braked stop the chassis rolls less than 3 degrees, so the drawn lean is the only lean.
    /// </summary>
    public static void ValidateMotorbikeRidesUpright()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(400f, 1f, 400f), new Vector3(0f, -0.5f, 0f));
        using var bike = new VehicleController(world, new Vector3(0f, 0.75f, 0f), Quaternion.Identity, VehicleSettings.DefaultMotorbike);
        const float dt = 1f / 60f;
        var maxRoll = 0f;

        VehicleState Step(in VehicleInput input, int steps)
        {
            for (var i = 0; i < steps; i++)
            {
                bike.ApplyForces(in input, dt);
                world.Step(dt);
                var s = bike.RefreshState();
                maxRoll = MathF.Max(maxRoll, MathF.Abs(MathF.Asin(Math.Clamp(Vector3.Dot(s.Right, Vector3.UnitY), -1f, 1f))));
            }
            return bike.State;
        }

        var settled = Step(new VehicleInput(0f, 0f, Brake: 0.5f), 120);
        if (settled.GroundedWheelCount != 2)
            throw new InvalidOperationException($"Expected both motorbike wheels grounded, got {settled.GroundedWheelCount}.");
        for (var w = 0; w < bike.ActiveWheelCount; w++)
        {
            var wheel = settled.Wheels[w];
            if (wheel.CompressionRatio is <= 0.02f or >= 0.98f)
                throw new InvalidOperationException($"Motorbike wheel {w} compression out of range: {wheel.CompressionRatio:F3}.");
        }
        // The hubs hang about 0.336 m below the chassis centre at rest (the model's hub height).
        var hubDrop = settled.Position.Y - settled.Wheels[VehicleController.Rear].HubWorldPosition.Y;
        if (hubDrop is < 0.30f or > 0.37f)
            throw new InvalidOperationException($"Motorbike hub sits {hubDrop:F3} m below the chassis centre (expected ~0.336).");

        var start = settled.Position;
        var fast = Step(new VehicleInput(Throttle: 1f, Steer: 0f), 180);
        if (fast.ForwardSpeedMetersPerSecond < 9f || fast.Position.Z > start.Z - 15f)
            throw new InvalidOperationException($"Motorbike failed to accelerate: speed={fast.ForwardSpeedMetersPerSecond:F2} m/s, z={fast.Position.Z:F2}.");

        var preTurnX = fast.Position.X;
        var turned = Step(new VehicleInput(Throttle: 0.6f, Steer: 1f), 90);
        if (turned.Position.X <= preTurnX + 2f)
            throw new InvalidOperationException($"Motorbike failed to steer right: preTurnX={preTurnX:F2}, x={turned.Position.X:F2}.");

        var stopped = Step(new VehicleInput(0f, 0f, Brake: 1f), 180);
        if (MathF.Abs(stopped.ForwardSpeedMetersPerSecond) > 0.6f)
            throw new InvalidOperationException($"Motorbike failed to brake: speed={stopped.ForwardSpeedMetersPerSecond:F2} m/s.");
        if (maxRoll > 3f * MathF.PI / 180f)
            throw new InvalidOperationException($"Motorbike chassis rolled {maxRoll * 180f / MathF.PI:F2} degrees (expected under 3).");
        if (stopped.GroundedWheelCount != 2)
            throw new InvalidOperationException($"Motorbike ended with {stopped.GroundedWheelCount} grounded wheels.");
    }

    /// <summary>A parked motorbike on a 12 degree slope, along or across it, neither creeps nor tips over.</summary>
    public static void ValidateParkedMotorbikeHoldsOnSlope(bool crossSlope)
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        var slope = Quaternion.CreateFromAxisAngle(crossSlope ? Vector3.UnitZ : Vector3.UnitX, 12f * MathF.PI / 180f);
        world.AddStaticBox(new Vector3(400f, 1f, 400f), new Vector3(0f, -0.5f, 0f), slope);
        using var bike = new VehicleController(world, Vector3.Transform(new Vector3(0f, 0.75f, 0f), slope), slope,
            VehicleSettings.DefaultMotorbike);
        const float dt = 1f / 60f;
        var parked = new VehicleInput(0f, 0f, Brake: 0.4f, Handbrake: true);
        for (var i = 0; i < 90; i++)
        {
            bike.ApplyForces(in parked, dt);
            world.Step(dt);
        }

        var settled = bike.RefreshState();
        for (var i = 0; i < 300; i++)
        {
            bike.ApplyForces(in parked, dt);
            world.Step(dt);
        }

        var held = bike.RefreshState();
        var drift = Vector3.Distance(held.Position, settled.Position);
        if (held.GroundedWheelCount != 2 || drift > 0.08f)
            throw new InvalidOperationException($"Parked motorbike drifted {drift:F3} m with {held.GroundedWheelCount} wheels grounded.");
    }

    public static void ValidateZeroAllocationHotLoop()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(400f, 1f, 400f), new Vector3(0f, -0.5f, 0f));
        using var vehicle = new VehicleController(world, new Vector3(0f, 0.95f, 0f), Quaternion.Identity);
        const float dt = 1f / 60f;
        var input = new VehicleInput(Throttle: 0.6f, Steer: 0.25f);

        // Warmup
        for (var i = 0; i < 30; i++)
        {
            vehicle.ApplyForces(in input, dt);
            world.Step(dt);
            _ = vehicle.RefreshState();
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 300; i++)
        {
            vehicle.ApplyForces(in input, dt);
            world.Step(dt);
            _ = vehicle.RefreshState();
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        if (allocated != 0)
            throw new InvalidOperationException($"VehicleController hot loop allocated {allocated} bytes (expected 0).");
    }
}
