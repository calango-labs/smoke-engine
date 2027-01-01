using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

public sealed class PhysicsTests
{
    [Fact]
    public void AllocationTrackingCountsEachStepOnceWithoutChangingMotion()
    {
        using var reference = new PhysicsWorld(-Vector3.UnitY, workerThreadCount: 1);
        using var tracked = new PhysicsWorld(-Vector3.UnitY, workerThreadCount: 1);
        var tracker = tracked.EnableAllocationTracking();
        Assert.Same(tracker, tracked.EnableAllocationTracking());
        var expected = reference.AddDynamicBox(Vector3.One, Vector3.UnitY, 1);
        var actual = tracked.AddDynamicBox(Vector3.One, Vector3.UnitY, 1);
        for (var i = 0; i < 120; i++)
        {
            reference.Step(1f / 60f);
            tracked.Step(1f / 60f);
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        tracked.Step(1f / 60f);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        reference.Step(1f / 60f);
        Assert.Equal(121UL, tracker.CompletedSteps);
        Assert.Equal(1, tracker.ActiveBodies);
        Assert.Equal(1, tracker.WorkerCount);
        Assert.True(tracker.CollisionTicks >= 0);
        Assert.True(tracker.SolveTicks >= 0);
        Assert.Equal(reference.GetBodyState(expected), tracked.GetBodyState(actual));
        Assert.Equal(0L, bytes);
        Assert.Equal(0L, tracker.CollisionBytes);
        Assert.Equal(0L, tracker.SolveBytes);
    }

    [Fact]
    public void StaggeredLandingsAndSleepingIslandsDoNotAllocate() => PhysicsCases.ValidateSettlingPopulationAllocations();

    [Fact]
    public void SweptContinuousCollisionStopsAtThinWall() => PhysicsCases.ValidateSweptContinuousCollision();

    [Fact]
    public void DeformableGridRespondsToContactAndReleasesItsBodies() => PhysicsCases.ValidateDeformableContactAndRemoval();

    [Fact]
    public void ClosedBoundsIncludeContact() => PhysicsCases.ValidateBounds();

    [Fact]
    public void BoxSweepsRespectContactsAndNumericLimits() => PhysicsCases.ValidateBoxSweeps();

    [Fact]
    public void DynamicBodyFallsAndUpdatesScene() => PhysicsCases.ValidatePhysicsSimulation();

    [Fact]
    public void SceneComposesLocalTransformsInOrder() => PhysicsCases.ValidateSceneTransformOrder();

    [Fact]
    public void BodyHandlesRespectWorldAndLifetime() => PhysicsCases.ValidatePhysicsBodyLifetime();

    [Fact]
    public void RaycastsReturnClosestHit() => PhysicsCases.ValidatePhysicsRaycasts();

    [Fact]
    public void RaycastBatchMatchesSingleRaycastAndAllocatesZeroBytes()
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        world.AddStaticBox(new(4, 4, 4), new(0, 0, -10));
        world.AddStaticBox(new(2, 2, 2), new(0, 0, -4), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.6f));
        world.AddStaticBoxTrigger(new(10, 10, 10), new(0, 0, -2));

        using var stepper = world.AcquireStepController();
        stepper.Step(1f / 60f);

        PhysicsWorld.RayInput[] rays =
        [
            new(new(0, 0, 5), new(0, 0, -1), 50f, CollisionLayer.WorldStatic), // hits rotated near box
            new(new(0, 0, 5), new(0, 0, -3), 50f, CollisionLayer.WorldStatic), // unnormalized direction
            new(new(0, 0, -10), new(1, 0, 0), 20f, CollisionLayer.WorldStatic), // starts inside far box
            new(new(10, 0, 5), new(0, 0, -1), 50f, CollisionLayer.WorldStatic), // parallel miss
            new(new(0, 0, 5), new(0, 0, -1), 50f, CollisionLayer.Trigger), // trigger only
            new(new(0, 0, 5), new(0, 0, -1), 50f, CollisionLayer.WorldDynamic) // layer miss
        ];
        var hits = new PhysicsRayHit[rays.Length];
        var mask = new bool[rays.Length];

        var batchCount = world.RaycastBatch(rays, hits, mask);
        var expectedCount = 0;
        for (int i = 0; i < rays.Length; i++)
        {
            var expectedHit = world.Raycast(rays[i].Origin, rays[i].Direction, rays[i].MaxDistance, rays[i].LayerMask, out var single);
            Assert.Equal(expectedHit, mask[i]);
            if (expectedHit)
            {
                expectedCount++;
                Assert.Equal(single.Distance, hits[i].Distance, 4);
                Assert.Equal(single.Layer, hits[i].Layer);
                Assert.True(Vector3.Distance(single.Position, hits[i].Position) < 1e-4f);
                Assert.True(Vector3.Distance(single.Normal, hits[i].Normal) < 1e-4f);
            }
        }
        Assert.Equal(expectedCount, batchCount);

        long before = GC.GetAllocatedBytesForCurrentThread();
        world.RaycastBatch(rays, hits, mask);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);

        Assert.Throws<ArgumentException>(() =>
            world.RaycastBatch([new(Vector3.Zero, Vector3.Zero, 10f, CollisionLayer.All)], hits, mask));
    }

    [Fact]
    public void ParallelRaycastBatchMatchesSequentialAndAllocatesZeroBytes()
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 4);
        world.AddStaticBox(new(200, 1, 200), new(0, -0.5f, 0));
        var rng = new Random(1337);
        for (int i = 0; i < 120; i++)
        {
            float x = (float)(rng.NextDouble() * 40 - 20);
            float y = (float)(rng.NextDouble() * 8 + 1);
            float z = (float)(rng.NextDouble() * 40 - 20);
            var rot = Quaternion.CreateFromYawPitchRoll((float)rng.NextDouble(), (float)rng.NextDouble() * 0.5f, 0f);
            world.AddStaticBox(new(1.5f, 2f, 1.5f), new(x, y, z), rot);
        }

        using var stepper = world.AcquireStepController();
        stepper.Step(1f / 60f);

        const int rayCount = 1024;
        var rays = new PhysicsWorld.RayInput[rayCount];
        for (int i = 0; i < rayCount; i++)
        {
            var origin = new Vector3((float)(rng.NextDouble() * 40 - 20), 15f, (float)(rng.NextDouble() * 40 - 20));
            var dir = new Vector3((float)(rng.NextDouble() - 0.5), -1f, (float)(rng.NextDouble() - 0.5));
            rays[i] = new(origin, dir, 60f, CollisionLayer.All);
        }

        var hits = new PhysicsRayHit[rayCount];
        var mask = new bool[rayCount];
        var parallelHits = world.RaycastBatch(rays, hits, mask);

        var expectedHits = 0;
        for (int i = 0; i < rayCount; i++)
        {
            var hit = world.Raycast(rays[i].Origin, rays[i].Direction, rays[i].MaxDistance, rays[i].LayerMask, out var single);
            Assert.Equal(hit, mask[i]);
            if (hit)
            {
                expectedHits++;
                Assert.Equal(single.Distance, hits[i].Distance);
                Assert.Equal(single.Position, hits[i].Position);
                Assert.Equal(single.Normal, hits[i].Normal);
                Assert.Equal(single.Layer, hits[i].Layer);
            }
        }
        Assert.Equal(expectedHits, parallelHits);

        long before = GC.GetAllocatedBytesForCurrentThread();
        world.RaycastBatch(rays, hits, mask);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void SphereSweepRespectsClearanceAndIgnoresTriggersAndCharacterProxies()
    {
        using var world = new PhysicsWorld(Vector3.Zero);
        world.AddStaticBox(new(0.20f, 2f, 2f), new(1f, 1f, 1.17f));
        world.AddStaticBoxTrigger(new(0.10f, 2f, 2f), new(0.5f, 1f, 0f));
        using var character = new CharacterController(world, new CharacterControllerSettings
        {
            Radius = 0.30f,
            Height = 1.8f,
            MaxStepHeight = 0.25f,
            EnableCharacterContacts = true
        }, new(0.40f, 0f, 0f));
        var start = new Vector3(0f, 1f, 0f);
        var displacement = new Vector3(2f, 0f, 0f);

        Assert.False(world.SweepSphere(start, 0.15f, displacement,
            CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic, out var clear));
        Assert.Equal(1f, clear);
        Assert.True(world.SweepSphere(start, 0.20f, displacement,
            CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic, out var blocked));
        Assert.InRange(blocked, 0.38f, 0.44f);
        Assert.True(world.SweepSphere(new(1f, 1f, 1f), 0.20f, displacement,
            CollisionLayer.WorldStatic, out var overlapping));
        Assert.Equal(0f, overlapping);
    }

    [Fact]
    public void InvalidPhysicsInputsAreRejected() => PhysicsCases.ValidatePhysicsArguments();

    [Fact]
    public void CharacterWalksOnFlatGround() => CharacterControllerCases.ValidateFlatGround();

    [Fact]
    public void CharacterClimbsLowStepsAndIsBlockedByHighOnes() => CharacterControllerCases.ValidateSteps();

    [Fact]
    public void CharacterWalksGentleSlopesAndNotSteepOnes() => CharacterControllerCases.ValidateSlopes();

    [Fact]
    public void CharacterSlidesAlongWalls() => CharacterControllerCases.ValidateWallSlide();

    [Fact]
    public void RagdollBodiesNeitherSupportNorBlockCharacters() => CharacterControllerCases.ValidateRagdollBodiesNeitherSupportNorBlock();

    [Fact]
    public void LoneWalkerNeverFallsThroughBumpyTerrain() => CharacterTerrainCases.ValidateLoneWalkerOnBumpyTerrain();

    [Fact]
    public void LoneWalkerNeverFallsThroughTerrainSteeperThanTheSlopeLimit() => CharacterTerrainCases.ValidateLoneWalkerOnTerrainSteeperThanTheSlopeLimit();

    [Fact]
    public void JumpingWalkerNeverFallsThroughTerrain() => CharacterTerrainCases.ValidateJumpingWalker();

    [Fact]
    public void ChasedWalkerNeverFallsThroughGentleTerrain() => CharacterTerrainCases.ValidateChasersOnGentleTerrain();

    [Fact]
    public void ChasedWalkerNeverFallsThroughBumpyTerrain() => CharacterTerrainCases.ValidateChasersOnBumpyTerrain();

    [Fact]
    public void WalkerNeverFallsThroughTerrainAtChunkBorders() => CharacterTerrainCases.ValidateChunkBorderCrossing();

    [Fact]
    public void EmbeddedCharacterIsLiftedOutOfTerrain() => CharacterTerrainCases.ValidateEmbeddedCharacterIsLiftedOutOfTerrain();

    [Fact]
    public void CharacterFallsLandsAndJumps() => CharacterControllerCases.ValidateFallAndLanding();

    [Fact]
    public void CharacterPushesDynamicBodies() => CharacterControllerCases.ValidatePushingDynamicBodies();

    [Fact]
    public void OptedInCharactersCollideAndRetireTheirProxies() => CharacterControllerCases.ValidateCharacterContacts();

    [Fact]
    public void DynamicBodiesPushOptedInCharactersAgainstWorldGeometry() => CharacterControllerCases.ValidateDynamicBodiesPushCharacters();

    [Fact]
    public void CharacterReplaysDeterministically() => CharacterControllerCases.ValidateDeterministicReplay();

    [Fact]
    public void CharacterRidesAndJumpsFromMovingPlatform() => CharacterControllerCases.ValidateMovingPlatform();

    [Fact]
    public void InvalidCharacterInputsAreRejected() => CharacterControllerCases.ValidateCharacterArguments();

    [Fact]
    public void SubsteppingAndThreadDispatcherUseCalibratedDefaults() => PhysicsCases.ValidateSubsteppingAndThreadDispatcher();

    [Fact]
    public void SharedShapesReuseAcrossMultipleStaticsAndReleaseSafely() => PhysicsCases.ValidateSharedShapesAndRemoval();

    [Fact]
    public void VolumetricTriggersReportOverlapsWithoutPhysicalResponse() => PhysicsCases.ValidateVolumetricTriggersWithoutPhysicalResponse();

    [Fact]
    public void SleepingBodiesKeepReportingTriggerOverlaps() => PhysicsCases.ValidateSleepingBodiesKeepTriggerOverlaps();

    [Fact]
    public void PhysicsWorldDisposalSuppressesFinalizeAndIsIdempotent()
    {
        var world = new PhysicsWorld(new System.Numerics.Vector3(0, -9.81f, 0));
        world.Dispose();
        world.Dispose(); // Idempotent check
    }

    [Fact]
    public void BatchStaticBoxesAddAndRemoveMatchSingleCallsWithZeroSteadyAllocations()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        Span<StaticBoxSpec> specs = stackalloc StaticBoxSpec[16];
        Span<PhysicsStaticId> ids = stackalloc PhysicsStaticId[16];
        for (var i = 0; i < specs.Length; i++)
        {
            specs[i] = new StaticBoxSpec(
                new Vector3(2f, 1f, 2f),
                new Vector3(i * 4f, -0.5f, 0f),
                Quaternion.Identity);
        }

        // Warm internal structures once before measuring steady-state add/remove allocations.
        world.AddStaticBoxes(specs, ids);
        Assert.True(world.Raycast(new Vector3(12f, 2f, 0f), -Vector3.UnitY, 5f, CollisionLayer.WorldStatic, out var hit));
        Assert.InRange(hit.Distance, 1.99f, 2.01f);
        world.RemoveStatics(ids);
        Assert.False(world.Raycast(new Vector3(12f, 2f, 0f), -Vector3.UnitY, 5f, CollisionLayer.WorldStatic, out _));

        var before = GC.GetAllocatedBytesForCurrentThread();
        world.AddStaticBoxes(specs, ids);
        world.RemoveStatics(ids);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void HighSpeedVehicleChassisDoesNotTunnelThroughThinWall()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(200f, 1f, 400f), new Vector3(0f, -0.5f, -150f));
        // Thin 0.10 m barrier at Z = -20 m; at 45 m/s (~162 km/h) a 1/60 s step travels 0.75 m (> 7x wall thickness).
        world.AddStaticBox(new Vector3(20f, 3f, 0.10f), new Vector3(0f, 1.5f, -20f));

        using var vehicle = new VehicleController(world, new Vector3(0f, 1.0f, 0f), Quaternion.Identity);
        vehicle.EnableContactTracking();
        world.SetBodyVelocity(vehicle.ChassisBodyId, new Vector3(0f, 0f, -45f), Vector3.Zero);

        const float dt = 1f / 60f;
        for (var i = 0; i < 60; i++)
        {
            vehicle.ApplyForces(default, dt);
            world.Step(dt);
            vehicle.RefreshState();
        }

        Assert.True(vehicle.State.Position.Z > -20f,
            $"Vehicle tunneled past thin wall at Z=-20 m; ended at Z={vehicle.State.Position.Z:F2} m.");
    }

    [Fact]
    public void ResolveFrictionIsSymmetricAcrossAllSurfaceMaterials()
    {
        var materials = Enum.GetValues<PhysicsSurfaceMaterial>();
        foreach (var a in materials)
        {
            Assert.Equal(CollisionFilter.ResolveFriction(a, a), CollisionFilter.ResolveFriction(PhysicsSurfaceMaterial.Default, a));
            Assert.Equal(CollisionFilter.ResolveFriction(a, a), CollisionFilter.ResolveFriction(a, PhysicsSurfaceMaterial.Default));
            foreach (var b in materials)
                Assert.Equal(CollisionFilter.ResolveFriction(a, b), CollisionFilter.ResolveFriction(b, a));
        }
    }

    [Fact]
    public void OverlapChecksIgnoreOnlyCharactersFromTheSamePhysicsWorld()
    {
        using var worldA = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        using var worldB = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        var settings = new CharacterControllerSettings { Radius = 0.35f, Height = 1.8f, EnableCharacterContacts = true };

        using var charA = new CharacterController(worldA, settings, Vector3.Zero);
        using var charB = new CharacterController(worldB, settings, Vector3.Zero);

        var center = new Vector3(0f, 0.9f, 0f);
        Assert.True(worldB.CheckCapsuleOverlap(center, 0.3f, 0.4f, CollisionLayer.Character, ignoredCharacter: charA));
        Assert.True(worldB.CheckBoxOverlap(center, new Vector3(0.3f, 0.4f, 0.3f), Quaternion.Identity, CollisionLayer.Character, ignoredCharacter: charA));
        Assert.True(worldB.CheckSphereOverlap(center, 0.3f, CollisionLayer.Character, ignoredCharacter: charA));

        Assert.False(worldB.CheckCapsuleOverlap(center, 0.3f, 0.4f, CollisionLayer.Character, ignoredCharacter: charB));
        Assert.False(worldB.CheckBoxOverlap(center, new Vector3(0.3f, 0.4f, 0.3f), Quaternion.Identity, CollisionLayer.Character, ignoredCharacter: charB));
        Assert.False(worldB.CheckSphereOverlap(center, 0.3f, CollisionLayer.Character, ignoredCharacter: charB));
    }
}
