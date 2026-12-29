using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

public sealed class VehicleModularityTests
{
    private const float Dt = 1f / 60f;

    [Fact]
    public void EmptyWorldAndRigidBodiesAvoidVehicleAndOptionalTrackingState()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        Assert.Null(world._vehicleContactTracker);

        world.AddStaticBox(new Vector3(100f, 1f, 100f), new Vector3(0f, -0.5f, 0f));
        for (var i = 0; i < 8; i++)
            world.AddDynamicBox(new Vector3(1f), new Vector3(i * 1.5f, 2f, 0f), Quaternion.Identity, 10f);

        for (var step = 0; step < 30; step++)
            world.Step(Dt);

        Assert.Null(world._vehicleContactTracker);
    }

    [Fact]
    public void UntrackedVehicleDoesNotAttachContactTracker()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(100f, 1f, 100f), new Vector3(0f, -0.5f, 0f));

        using var vehicle = new VehicleController(world, new Vector3(0f, 1.2f, 0f), Quaternion.Identity);
        Assert.Null(world._vehicleContactTracker);

        var contacts = new VehicleContact[8];
        for (var step = 0; step < 60; step++)
        {
            vehicle.ApplyForces(new VehicleInput(0.5f, 0f, 0f), Dt);
            world.Step(Dt);
            vehicle.RefreshState();
            Assert.Equal(0, vehicle.DrainContacts(contacts));
        }

        Assert.Null(world._vehicleContactTracker);
    }

    [Fact]
    public void TrackerLifecycleMixedVehiclesRemovalAndReattachmentWork()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(200f, 1f, 200f), new Vector3(0f, -0.5f, 0f));

        // Start with an untracked vehicle.
        using var untracked = new VehicleController(world, new Vector3(-6f, 1.2f, 0f), Quaternion.Identity);
        Assert.Null(world._vehicleContactTracker);

        // Add first tracked vehicle.
        var trackedA = new VehicleController(world, new Vector3(0f, 1.2f, 0f), Quaternion.Identity);
        trackedA.EnableContactTracking();
        Assert.NotNull(world._vehicleContactTracker);

        // Idempotent repeat call keeps same tracker active.
        trackedA.EnableContactTracking();
        Assert.NotNull(world._vehicleContactTracker);

        // Add second tracked vehicle.
        var trackedB = new VehicleController(world, new Vector3(6f, 1.2f, 0f), Quaternion.Identity);
        trackedB.EnableContactTracking();
        Assert.NotNull(world._vehicleContactTracker);

        // Remove one tracked vehicle; tracker remains active.
        trackedA.Dispose();
        Assert.NotNull(world._vehicleContactTracker);

        // Remove last tracked vehicle while untracked vehicle remains; tracker detaches.
        trackedB.Dispose();
        Assert.Null(world._vehicleContactTracker);

        // Untracked vehicle continues operating cleanly.
        untracked.ApplyForces(new VehicleInput(0.4f, 0f, 0f), Dt);
        world.Step(Dt);
        untracked.RefreshState();
        Assert.Null(world._vehicleContactTracker);

        // Re-adding a tracked vehicle cleanly re-attaches a tracker.
        using var trackedC = new VehicleController(world, new Vector3(0f, 1.2f, 0f), Quaternion.Identity);
        trackedC.EnableContactTracking();
        Assert.NotNull(world._vehicleContactTracker);

        // Direct RemoveBody detaches tracker cleanly.
        world.RemoveBody(trackedC.ChassisBodyId);
        Assert.Null(world._vehicleContactTracker);
    }

    [Fact]
    public void BodyHandleReuseDoesNotLeakStaleContactState()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(200f, 1f, 200f), new Vector3(0f, -0.5f, 0f));

        // Drive a tracked vehicle into a dynamic box so its buffer records a contact, then remove without draining.
        world.AddDynamicBox(new Vector3(1f), new Vector3(0f, 0.6f, -4f), Quaternion.Identity, 10f);
        using (var first = new VehicleController(world, new Vector3(0f, 1.2f, 0f), Quaternion.Identity))
        {
            first.EnableContactTracking();
            for (var step = 0; step < 90; step++)
            {
                first.ApplyForces(new VehicleInput(1f, 0f, 0f), Dt);
                world.Step(Dt);
            }
        }

        Assert.Null(world._vehicleContactTracker);

        // New tracked vehicle reusing a handle slot starts with zero stale contacts.
        using var second = new VehicleController(world, new Vector3(20f, 1.2f, 20f), Quaternion.Identity);
        second.EnableContactTracking();
        var buf = new VehicleContact[16];
        Assert.Equal(0, second.DrainContacts(buf));
    }

    [Fact]
    public void WorldDisposalWithActiveVehiclesAndVehicleDisposeAfterWorldDisposeAreSafe()
    {
        var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(100f, 1f, 100f), new Vector3(0f, -0.5f, 0f));
        var vehicle = new VehicleController(world, new Vector3(0f, 1.2f, 0f), Quaternion.Identity);
        vehicle.EnableContactTracking();
        Assert.NotNull(world._vehicleContactTracker);

        world.Dispose();
        Assert.Null(world._vehicleContactTracker);
        // Should not throw when disposing vehicle after world disposal.
        vehicle.Dispose();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void SimultaneousVehicleCollisionsWorkAcrossWorkerCounts(int workers)
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: workers);
        world.AddStaticBox(new Vector3(200f, 1f, 200f), new Vector3(0f, -0.5f, 0f));

        using var v1 = new VehicleController(world, new Vector3(0f, 1.2f, 0f), Quaternion.Identity);
        v1.EnableContactTracking();
        using var v2 = new VehicleController(world, new Vector3(0f, 1.2f, -6f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI));
        v2.EnableContactTracking();
        var buf1 = new VehicleContact[16];
        var buf2 = new VehicleContact[16];
        var hits1 = 0;
        var hits2 = 0;

        for (var step = 0; step < 120; step++)
        {
            v1.ApplyForces(new VehicleInput(0.8f, 0f, 0f), Dt);
            v2.ApplyForces(new VehicleInput(0.8f, 0f, 0f), Dt);
            world.Step(Dt);
            v1.RefreshState();
            v2.RefreshState();
            hits1 += v1.DrainContacts(buf1);
            hits2 += v2.DrainContacts(buf2);
        }

        Assert.True(hits1 > 0 || hits2 > 0, "Expected head-on vehicle collision to report at least one contact.");
    }

    [Fact]
    public void TrackedVehicleInteractsWithCharacterAndRagdoll()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(200f, 1f, 200f), new Vector3(0f, -0.5f, 0f));
        var charSettings = new CharacterControllerSettings
        {
            Radius = 0.4f,
            Height = 1.8f,
            MaxStepHeight = 0.35f,
            MaxSlopeDegrees = 45f,
            GroundSnapDistance = 0.3f,
            JumpSpeed = 5f,
            EnableCharacterContacts = true
        };
        var character = new CharacterController(world, charSettings, new Vector3(0f, 0f, -4f));
        using var ragdoll = new RagdollRig(world, new Vector3(0f, 0.25f, -7f), Quaternion.Identity, collisionGroupId: 1);
        using var vehicle = new VehicleController(world, new Vector3(0f, 1.2f, 0f), Quaternion.Identity);
        vehicle.EnableContactTracking();
        var buf = new VehicleContact[16];
        var sawCharacterContact = false;
        var ragdollStartZ = ragdoll.GetBoneState(RagdollBone.Pelvis).Position.Z;

        for (var step = 0; step < 150; step++)
        {
            character.Step(default, Dt);
            vehicle.ApplyForces(new VehicleInput(1f, 0f, 0f), Dt);
            world.Step(Dt);
            ragdoll.StepReflexes(Dt);
            vehicle.RefreshState();
            var count = vehicle.DrainContacts(buf);
            for (var i = 0; i < count; i++)
            {
                if (ReferenceEquals(buf[i].Character, character))
                    sawCharacterContact = true;
            }
        }

        Assert.True(sawCharacterContact, "Tracked vehicle should report a character contact.");
        Assert.NotEqual(ragdollStartZ, ragdoll.GetBoneState(RagdollBone.Pelvis).Position.Z);
    }

    [Fact]
    public void RigidBodySteppingWithoutVehiclesAllocatesZeroBytesInSteadyState()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(200f, 1f, 200f), new Vector3(0f, -0.5f, 0f));
        var boxes = new PhysicsBodyId[32];
        static Vector3 Start(int i) => new((i % 8 - 3.5f) * 1.3f, 0.6f + (i / 8) * 1.2f, 0f);
        for (var i = 0; i < boxes.Length; i++)
            boxes[i] = world.AddDynamicBox(Vector3.One, Start(i), Quaternion.Identity, 10f);

        // The first drop starts with fresh bodies. Replaying after SetBodyPose also
        // exercises cached contacts and island transitions before measurement.
        void ResetAndStep(int steps)
        {
            for (var i = 0; i < boxes.Length; i++)
                world.SetBodyPose(boxes[i], Start(i), Quaternion.Identity, resetVelocity: true);
            for (var i = 0; i < steps; i++)
                world.Step(Dt);
        }

        for (var i = 0; i < 90; i++)
            world.Step(Dt);
        ResetAndStep(90);
        ResetAndStep(30);
        Assert.True(world.IsBodyAwake(boxes[^1]));

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 60; i++)
            world.Step(Dt);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0L, allocated);
        Assert.Null(world._vehicleContactTracker);
    }
}
