using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

public sealed class VehicleControllerTests
{
    [Fact]
    public void VehicleSuspensionSettlesOnFlatGround() =>
        VehicleControllerCases.ValidateSuspensionSettlesOnFlatGround();

    [Fact]
    public void VehicleAcceleratesSteersAndBrakes() =>
        VehicleControllerCases.ValidateAccelerationSteeringAndBraking();

    [Fact]
    public void VehicleHotLoopAllocatesZeroBytes() =>
        VehicleControllerCases.ValidateZeroAllocationHotLoop();

    public static TheoryData<string, float, bool> SlopeHoldCases => new()
    {
        // Empty and parked: what UtilityVehicle applies without a driver.
        { "parked", 0f, false },
        { "parked", 0f, true },
        // Occupied with no input.
        { "idle", 0f, false },
        { "idle", 0f, true },
        { "parked", MathF.PI, false },
        { "idle", MathF.PI, false },
    };

    [Theory]
    [MemberData(nameof(SlopeHoldCases))]
    public void AStoppedVehicleHoldsStillOnASlope(string input, float yaw, bool crossSlope) =>
        VehicleControllerCases.ValidateStoppedVehicleHoldsOnSlope(
            input == "parked" ? new VehicleInput(0f, 0f, Brake: 0.4f, Handbrake: true) : default, yaw, crossSlope);

    [Theory]
    [InlineData(0f)]
    [InlineData(MathF.PI)]
    public void AVehicleAtRestOnASlopePullsAwayUnderThrottle(float yaw) =>
        VehicleControllerCases.ValidateVehiclePullsAwayOnSlope(yaw);

    /// <summary>A push or a boost past the top speed wears off under throttle instead of lasting until the driver lifts.</summary>
    [Theory]
    [InlineData(1f, 1f)]
    [InlineData(0.3f, 1f)]
    [InlineData(1f, 0.5f)]
    [InlineData(-1f, 1f)]
    public void AVehicleAboveItsTopSpeedSlowsBackToItUnderThrottle(float throttle, float speedLimitScale)
    {
        var settings = VehicleSettings.DefaultUtility;
        var limit = (throttle > 0f ? settings.MaxForwardSpeedMetersPerSecond : settings.MaxReverseSpeedMetersPerSecond) * speedLimitScale;
        var (early, late) = DriveFrom(limit * 1.5f * MathF.Sign(throttle), throttle, 0f, speedLimitScale);

        Assert.InRange(early, limit * 1.05f, limit * 1.45f);
        Assert.InRange(late, limit * 0.9f, limit * 1.05f);
    }

    [Fact]
    public void FullThrottleDownhillSettlesNearTheTopSpeed()
    {
        var limit = VehicleSettings.DefaultUtility.MaxForwardSpeedMetersPerSecond;
        var (early, late) = DriveFrom(limit, 1f, 12f * MathF.PI / 180f, 1f);

        Assert.InRange(late, limit, limit * 1.25f);
        Assert.InRange(late, early, early + 5f);
    }

    /// <summary>Speed after 1 s and after 12 s of steady throttle, starting settled on the ground at the given speed.</summary>
    private static (float Early, float Late) DriveFrom(float forwardSpeed, float throttle, float downhillRadians, float speedLimitScale)
    {
        const float dt = 1f / 60f;
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        var slope = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -downhillRadians);
        var up = Vector3.Transform(Vector3.UnitY, slope);
        world.AddStaticBox(new Vector3(100f, 1f, 2000f), -0.5f * up, slope);
        using var vehicle = new VehicleController(world, up, slope);
        Span<VehicleWheelCondition> conditions = stackalloc VehicleWheelCondition[VehicleController.WheelCount];
        conditions.Fill(VehicleWheelCondition.Healthy with { SpeedLimitScale = speedLimitScale });

        for (var i = 0; i < 90; i++)
        {
            vehicle.ApplyForces(new VehicleInput(0f, 0f, Brake: 1f), dt);
            world.Step(dt);
        }
        world.SetBodyVelocity(vehicle.ChassisBodyId, Vector3.Transform(-Vector3.UnitZ, slope) * forwardSpeed, Vector3.Zero);

        var early = 0f;
        for (var i = 1; i <= 720; i++)
        {
            vehicle.ApplyForces(new VehicleInput(throttle, 0f), dt, 1f, 1f, conditions);
            world.Step(dt);
            if (i == 60)
                early = vehicle.RefreshState().LinearVelocity.Length();
        }
        var state = vehicle.RefreshState();
        Assert.Equal(VehicleController.WheelCount, state.GroundedWheelCount);
        return (early, state.LinearVelocity.Length());
    }

    [Fact]
    public void MotorbikeRidesTurnsAndBrakesUpright() =>
        VehicleControllerCases.ValidateMotorbikeRidesUpright();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AParkedMotorbikeHoldsStillOnASlope(bool crossSlope) =>
        VehicleControllerCases.ValidateParkedMotorbikeHoldsOnSlope(crossSlope);

    [Fact]
    public void AckermannSteeringTurnsInnerWheelTighterThanOuter()
    {
        VehicleController.ComputeAckermannAngles(0.35f, wheelbaseMeters: 2.8f, trackHalfWidthMeters: 0.85f, out var leftL, out var rightL);
        Assert.True(leftL > 0.35f && rightL > 0f && rightL < 0.35f && leftL > rightL,
            $"Left turn should angle inner left wheel tighter: left={leftL}, right={rightL}");

        VehicleController.ComputeAckermannAngles(-0.35f, wheelbaseMeters: 2.8f, trackHalfWidthMeters: 0.85f, out var leftR, out var rightR);
        Assert.InRange(MathF.Abs(leftR + rightL), 0f, 1e-6f);
        Assert.InRange(MathF.Abs(rightR + leftL), 0f, 1e-6f);
    }

    [Fact]
    public void VehicleActivatesTriggerZones()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(100f, 1f, 100f), new Vector3(0f, -0.5f, 0f));
        var trigger = world.AddStaticBoxTrigger(new Vector3(6f, 4f, 6f), new Vector3(0f, 1f, -6f), TriggerZoneKind.Generic, 42u);
        using var vehicle = new VehicleController(world, new Vector3(0f, 0.95f, 0f), Quaternion.Identity);

        var drive = new VehicleInput(Throttle: 1f, Steer: 0f);
        var seen = false;
        var overlaps = new TriggerOverlapEvent[16];
        for (var i = 0; i < 180 && !seen; i++)
        {
            vehicle.ApplyForces(in drive, 1f / 60f);
            world.Step(1f / 60f);
            _ = vehicle.RefreshState();
            var count = world.FillTriggerEvents(overlaps);
            for (var j = 0; j < count; j++)
            {
                if (overlaps[j].TriggerStaticId == trigger && overlaps[j].Body == vehicle.ChassisBodyId)
                    seen = true;
            }
        }

        Assert.True(seen, "Vehicle should trigger static volumetric trigger zones.");
    }

    [Fact]
    public void VehicleFreezesUnfreezesAndSleepsWhenParked()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        var floor = world.AddStaticBox(new Vector3(40f, 1f, 40f), new Vector3(0f, -0.5f, 0f));
        using var vehicle = new VehicleController(world, new Vector3(0f, 0.95f, 0f), Quaternion.Identity);

        var parked = default(VehicleInput);
        for (var i = 0; i < 120; i++)
        {
            vehicle.ApplyForces(in parked, 1f / 60f);
            world.Step(1f / 60f);
            _ = vehicle.RefreshState();
        }
        Assert.False(world.IsBodyAwake(vehicle.ChassisBodyId));

        // Remove ground and freeze: vehicle must stay suspended without falling.
        var settledY = vehicle.State.Position.Y;
        vehicle.SetFrozen(true);
        world.RemoveStatic(floor);
        for (var i = 0; i < 30; i++)
        {
            vehicle.ApplyForces(in parked, 1f / 60f);
            world.Step(1f / 60f);
            _ = vehicle.RefreshState();
        }
        Assert.InRange(MathF.Abs(vehicle.State.Position.Y - settledY), 0f, 1e-4f);

        // Unfreeze and drive: vehicle wakes and moves.
        vehicle.SetFrozen(false);
        var drive = new VehicleInput(Throttle: 0.8f, Steer: 0f);
        vehicle.ApplyForces(in drive, 1f / 60f);
        world.Step(1f / 60f);
        Assert.True(world.IsBodyAwake(vehicle.ChassisBodyId));
    }

    [Fact]
    public void DisabledCharacterProxyDoesNotCollideWithVehicleAndHighImpulseContactIsRetained()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 2);
        world.AddStaticBox(new Vector3(120f, 1f, 120f), new Vector3(0f, -0.5f, 0f));
        using var character = new CharacterController(world, new CharacterControllerSettings(), new Vector3(0f, 0f, -5f));
        character.SetContactProxyEnabled(false);

        using var vehicle = new VehicleController(world, new Vector3(0f, 0.95f, 0f), Quaternion.Identity);
        vehicle.EnableContactTracking();
        var drive = new VehicleInput(Throttle: 1f, Steer: 0f);
        var contacts = new VehicleContact[24];
        var characterContacted = false;
        for (var i = 0; i < 90; i++)
        {
            vehicle.ApplyForces(in drive, 1f / 60f);
            world.Step(1f / 60f);
            _ = vehicle.RefreshState();
            var count = vehicle.DrainContacts(contacts);
            for (var c = 0; c < count; c++)
            {
                if (contacts[c].Character == character)
                    characterContacted = true;
            }
        }
        Assert.False(characterContacted, "Disabled character contact proxy should not register vehicle contacts.");

        // Place 28 obstacles ahead: 27 light pass-through posts + 1 heavy rigid wall so buffer (>24) must retain the rigid wall.
        for (var i = 0; i < 27; i++)
        {
            var x = -2.6f + (i % 9) * 0.65f;
            var z = -14f - (i / 9) * 0.6f;
            world.AddStaticBox(new Vector3(0.15f, 2f, 0.15f), new Vector3(x, 1f, z), Quaternion.Identity,
                CollisionFilter.DefaultStatic with { VehicleResistance = VehicleContactResistance.PassThroughLight });
        }
        var wall = world.AddStaticBox(new Vector3(12f, 3f, 1f), new Vector3(0f, 1.5f, -16f));

        var sawWall = false;
        for (var i = 0; i < 120 && !sawWall; i++)
        {
            vehicle.ApplyForces(in drive, 1f / 60f);
            world.Step(1f / 60f);
            _ = vehicle.RefreshState();
            var count = vehicle.DrainContacts(contacts);
            for (var c = 0; c < count; c++)
            {
                if (contacts[c].OtherStatic == wall)
                    sawWall = true;
            }
        }
        Assert.True(sawWall, "Heavy wall contact should not be dropped/evicted by lower-impulse pass-through contacts.");
    }

    [Fact]
    public void FlippedMotorbikeAndFourWheelVehicleRecoverAndVehicleFlingsRagdoll()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(120f, 1f, 120f), new Vector3(0f, -0.5f, 0f));

        // 1. Nearly inverted motorbike recovers upright (180-degree dead-zone fix).
        using var bike = new VehicleController(world, new Vector3(-6f, 0.75f, 0f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 2.9f), VehicleSettings.DefaultMotorbike);
        var idle = default(VehicleInput);
        for (var i = 0; i < 120; i++)
        {
            bike.ApplyForces(in idle, 1f / 60f);
            world.Step(1f / 60f);
            _ = bike.RefreshState();
        }
        var bikeUp = Vector3.Transform(Vector3.UnitY, bike.State.Orientation);
        Assert.True(bikeUp.Y > 0.7f, $"Motorbike should recover from near-inverted tilt (up.Y={bikeUp.Y:F2}).");

        // 2. Flipped 4W vehicle detects flip and recovers via ApplyRolloverRecovery.
        using var car = new VehicleController(world, new Vector3(6f, 0.95f, 0f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI));
        Assert.True(car.IsFlipped);
        for (var i = 0; i < 150; i++)
        {
            car.ApplyRolloverRecovery(1f / 60f);
            car.ApplyForces(in idle, 1f / 60f);
            world.Step(1f / 60f);
            _ = car.RefreshState();
        }
        Assert.False(car.IsFlipped, "4W vehicle should recover upright after rollover recovery.");

        // 3. Vehicle flings ragdoll bone instead of passing through or bouncing violently.
        var ragdollBone = world.AddDynamicBox(new Vector3(0.5f, 0.9f, 0.5f), new Vector3(0f, 0.65f, -6f), 25f,
            CollisionFilter.ForRagdoll(10u));
        using var striker = new VehicleController(world, new Vector3(0f, 0.95f, 0f), Quaternion.Identity);
        striker.EnableContactTracking();
        var drive = new VehicleInput(Throttle: 1f, Steer: 0f);
        for (var i = 0; i < 90; i++)
        {
            striker.ApplyForces(in drive, 1f / 60f);
            world.Step(1f / 60f);
            _ = striker.RefreshState();
        }
        var bonePos = world.GetBodyState(ragdollBone).Position;
        Assert.True(bonePos.Z < -6.5f || bonePos.Y > 0.9f, $"Ragdoll bone should be flung by vehicle (pos={bonePos}).");
    }

    [Fact]
    public void CompoundChassisWheelSweepAndDebrisFadeScaleWorkCleanly()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(80f, 1f, 80f), new Vector3(0f, -0.5f, 0f));

        ReadOnlySpan<(Vector3 Size, Vector3 LocalOffset, float Mass)> parts =
        [
            (new Vector3(1.9f, 0.5f, 4.5f), new Vector3(0f, -0.15f, 0f), 1400f),
            (new Vector3(1.6f, 0.5f, 1.8f), new Vector3(0f, 0.35f, -0.4f), 350f)
        ];
        var compound = world.AddDynamicCompoundBox(parts, new Vector3(0f, 2f, 0f), Quaternion.Identity, continuousCollision: true);
        for (var i = 0; i < 60; i++)
            world.Step(1f / 60f);
        Assert.True(world.GetBodyState(compound).Position.Y < 1.2f);
        world.RemoveBody(compound);

        var sweepSettings = VehicleSettings.DefaultUtility with { UseWheelSweep = true };
        using var sweepVehicle = new VehicleController(world, new Vector3(0f, 0.95f, 0f), Quaternion.Identity, sweepSettings);
        var drive = new VehicleInput(Throttle: 0.5f, Steer: 0f);
        for (var i = 0; i < 30; i++)
        {
            sweepVehicle.ApplyForces(in drive, 1f / 60f);
            world.Step(1f / 60f);
            _ = sweepVehicle.RefreshState();
        }
        Assert.Equal(4, sweepVehicle.State.GroundedWheelCount);

        using var debris = new PooledDebrisController(world, [new Vector3(0.4f, 0.4f, 0.4f)], mass: 8f);
        Assert.True(debris.TryLaunch(0, new Vector3(0f, 1f, 0f), Quaternion.Identity, Vector3.UnitY, Vector3.Zero, lifetimeSeconds: 2.0f));
        Assert.Equal(1f, debris.GetFadeScale(0, fadeDurationSeconds: 1.5f));
        debris.Step(1.25f);
        Assert.InRange(debris.GetFadeScale(0, fadeDurationSeconds: 1.5f), 0.49f, 0.51f);
        debris.Step(0.8f);
        Assert.Equal(0f, debris.GetFadeScale(0, fadeDurationSeconds: 1.5f));
    }

    [Fact]
    public void VehicleGlidesSmoothlyWhenScrapingStaticWallLaterally()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(120f, 1f, 200f), new Vector3(0f, -0.5f, -40f));
        // Long rigid wall along the left side (X = -1.6 m inner face at -1.1 m).
        world.AddStaticBox(new Vector3(1f, 3f, 160f), new Vector3(-1.6f, 1.5f, -40f));

        // Slight inward yaw toward the wall so the vehicle presses laterally while accelerating forward.
        var slightInwardYaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.14f);
        using var vehicle = new VehicleController(world, new Vector3(0.15f, 0.95f, 0f), slightInwardYaw);
        vehicle.EnableContactTracking();
        var drive = new VehicleInput(Throttle: 1f, Steer: 0f);
        world.SetLinearVelocity(vehicle.ChassisBodyId, Vector3.Transform(-Vector3.UnitZ * 10f, slightInwardYaw));

        for (var i = 0; i < 120; i++)
        {
            vehicle.ApplyForces(in drive, 1f / 60f);
            world.Step(1f / 60f);
            _ = vehicle.RefreshState();
        }

        Assert.True(vehicle.State.Position.Z < -12f,
            $"Vehicle should glide forward along the wall instead of snagging (z={vehicle.State.Position.Z:F2}).");
        Assert.True(vehicle.State.LinearVelocity.Z < -3f,
            $"Vehicle should retain forward velocity during lateral scrape (vz={vehicle.State.LinearVelocity.Z:F2}).");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void VehicleFrontalImpactsAt22MetersPerSecondAllocateZeroBytes(int workerThreadCount)
    {
        const float dt = 1f / 60f;
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: workerThreadCount);
        using var chassis = new VehicleController(world, Vector3.Zero, Quaternion.Identity);
        chassis.EnableContactTracking();
        var halfLength = chassis.Settings.ChassisSize.Z * 0.5f;
        var wall = world.AddStaticBox(new Vector3(3f, 3f, 1f), new Vector3(0f, 0f, -halfLength - 0.7f), Quaternion.Identity);
        var contacts = new VehicleContact[16];

        // Warm up physics step, narrow-phase callbacks, and contact draining.
        for (var i = 0; i < 32; i++)
        {
            chassis.SetPose(Vector3.Zero, Quaternion.Identity, resetVelocity: true);
            world.SetLinearVelocity(chassis.ChassisBodyId, -Vector3.UnitZ * 22f);
            world.Step(dt);
            Assert.True(chassis.DrainContacts(contacts) > 0);
        }

        var totalContacts = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 120; i++)
        {
            chassis.SetPose(Vector3.Zero, Quaternion.Identity, resetVelocity: true);
            world.SetLinearVelocity(chassis.ChassisBodyId, -Vector3.UnitZ * 22f);
            world.Step(dt);
            totalContacts += chassis.DrainContacts(contacts);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        world.RemoveStatic(wall);
        Assert.Equal(120, totalContacts);
        Assert.Equal(0L, allocated);
    }
}
