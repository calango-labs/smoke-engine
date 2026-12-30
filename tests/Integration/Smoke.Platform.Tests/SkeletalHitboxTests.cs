using Smoke.Animation;
using Smoke.Combat;
using Smoke.Physics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

// Keep the thread-local allocation measurements separate from concurrent integration workloads.
[CollectionDefinition(DisableParallelization = true)]
public sealed class SkeletalQueryMeasurements { }

[Collection(typeof(SkeletalQueryMeasurements))]
public sealed class SkeletalHitboxTests
{
    private const int RegionCore = 10;
    private const int RegionCrest = 20;
    private const int RegionAppendage = 30;

    [Fact]
    public void ClosestHitPrecedesPriorityAndEmptyBuffersReportTruncation()
    {
        var set = new SkeletalHitboxSet(1,
        [
            SkeletalHitVolumeDescriptor.Sphere(1, 0, RegionCore, Vector3.UnitZ, 0.5f),
            SkeletalHitVolumeDescriptor.Sphere(2, 0, RegionCore, Vector3.UnitZ * 1.000005f, 0.5f, priority: 2)
        ]);
        set.UpdateFromModelTransforms([Matrix4x4.Identity], Matrix4x4.Identity);
        Assert.True(SkeletalHitQuery.TryRaycast([set], Vector3.Zero, Vector3.UnitZ, 2f, out var hit));
        Assert.Equal(1, hit.VolumeId);
        Assert.Equal(0, SkeletalHitQuery.RaycastAll([set], Vector3.Zero, Vector3.UnitZ, 2f, [], out var truncated));
        Assert.True(truncated);
        var singular = Matrix4x4.Identity;
        singular.M31 = 1f;
        singular.M33 = 0f;
        set.UpdateFromModelTransforms([singular], Matrix4x4.Identity);
        Assert.False(set.HasActiveVolumes);
    }

    private static Skeleton CreateThreeJointChain()
    {
        // Arbitrary non-humanoid 3-joint chain: root (0) -> mid (1) -> tip (2).
        string[] names = ["root", "mid", "tip"];
        int[] parents = [-1, 0, 1];
        JointTransform[] rest =
        [
            new(Vector3.Zero, Quaternion.Identity, Vector3.One),
            new(new Vector3(0f, 1f, 0f), Quaternion.Identity, Vector3.One),
            new(new Vector3(0f, 1f, 0f), Quaternion.Identity, Vector3.One)
        ];
        Matrix4x4[] invBind = [Matrix4x4.Identity, Matrix4x4.Identity, Matrix4x4.Identity];
        return new Skeleton(names, parents, rest, invBind);
    }

    [Fact]
    public void VolumesFollowJointTranslationRotationHierarchyActorTransformAndScale()
    {
        var skeleton = CreateThreeJointChain();
        Span<JointTransform> pose = stackalloc JointTransform[skeleton.JointCount];
        Span<Matrix4x4> model = stackalloc Matrix4x4[skeleton.JointCount];
        SkeletonPose.CopyRestPose(skeleton, pose);

        // Rotate mid joint 90 degrees around Z so tip moves from (0,2,0) to (-1,1,0) in model space.
        pose[1] = pose[1] with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI * 0.5f) };
        SkeletonPose.ComputeModelTransforms(skeleton, pose, model);

        var descriptors = new[]
        {
            SkeletalHitVolumeDescriptor.Sphere(volumeId: 1, jointIndex: 2, regionId: RegionCrest,
                localOffset: new Vector3(0f, 0.5f, 0f), radius: 0.25f),
            SkeletalHitVolumeDescriptor.Capsule(volumeId: 2, jointIndex: 1, regionId: RegionCore,
                localOffset: Vector3.Zero, localRotation: Quaternion.Identity, radius: 0.2f, halfSegmentLength: 0.4f),
            SkeletalHitVolumeDescriptor.OrientedBox(volumeId: 3, jointIndex: 0, regionId: RegionAppendage,
                localOffset: new Vector3(0f, 0.2f, 0f), localRotation: Quaternion.Identity, halfExtents: new Vector3(0.3f, 0.2f, 0.15f))
        };

        var set = new SkeletalHitboxSet(targetId: 42, descriptors);
        var actorWorld = Matrix4x4.CreateScale(2f) * Matrix4x4.CreateTranslation(new Vector3(10f, 0f, -5f));
        set.UpdateFromModelTransforms(model, in actorWorld);

        Assert.True(set.HasActiveVolumes);

        // Tip local (0, 0.5, 0) rotated 90 deg around Z at mid (0,1,0) -> model (-1.5, 1.0, 0), scaled x2 + (10,0,-5) = (7, 2, -5).
        var tipVol = set.WorldVolumes[0];
        Assert.True(tipVol.Active);
        Assert.Equal(7f, tipVol.Center.X, precision: 3);
        Assert.Equal(2f, tipVol.Center.Y, precision: 3);
        Assert.Equal(-5f, tipVol.Center.Z, precision: 3);
        Assert.Equal(0.5f, tipVol.Dimensions.X, precision: 3); // radius scaled by 2

        // Ray directly into scaled tip sphere along -Z.
        SkeletalHitboxSet[] sets = [set];
        Assert.True(SkeletalHitQuery.TryRaycast(sets, new Vector3(7f, 2f, 0f), -Vector3.UnitZ, 20f, out var hit));
        Assert.Equal(42, hit.TargetId);
        Assert.Equal(RegionCrest, hit.RegionId);
        Assert.Equal(2, hit.JointIndex);
        Assert.Equal(1, hit.VolumeId);
        Assert.Equal(4.5f, hit.Distance, precision: 3);
        Assert.Equal(Vector3.UnitZ.Z, hit.Normal.Z, precision: 3);

        // Degenerate zero-scale actor safely marks volumes inactive without NaN.
        var zeroScale = Matrix4x4.CreateScale(0f);
        set.UpdateFromModelTransforms(model, in zeroScale);
        Assert.False(set.HasActiveVolumes);
        Assert.False(SkeletalHitQuery.TryRaycast(sets, new Vector3(7f, 2f, 0f), -Vector3.UnitZ, 20f, out _));
    }

    [Fact]
    public void RaycastHandlesEdgeCasesTiesDisablingAndZeroAllocations()
    {
        Span<Matrix4x4> identityModel = [Matrix4x4.Identity];

        var setA = new SkeletalHitboxSet(targetId: 100,
        [
            SkeletalHitVolumeDescriptor.Sphere(volumeId: 1, jointIndex: 0, regionId: RegionCore,
                localOffset: new Vector3(0f, 0f, -5f), radius: 1f, priority: 1),
            SkeletalHitVolumeDescriptor.OrientedBox(volumeId: 2, jointIndex: 0, regionId: RegionCrest,
                localOffset: new Vector3(0f, 0f, -5f), localRotation: Quaternion.Identity,
                halfExtents: new Vector3(1f, 1f, 1f), priority: 5), // exact same front face z = -4, higher priority!
            SkeletalHitVolumeDescriptor.Capsule(volumeId: 3, jointIndex: 0, regionId: RegionAppendage,
                localOffset: new Vector3(2f, 0f, -6f), localRotation: Quaternion.Identity,
                radius: 0.5f, halfSegmentLength: 0.5f, priority: 0)
        ]);
        setA.UpdateFromModelTransforms(identityModel, Matrix4x4.Identity);

        var setB = new SkeletalHitboxSet(targetId: 200,
        [
            SkeletalHitVolumeDescriptor.Sphere(volumeId: 10, jointIndex: 0, regionId: RegionCore,
                localOffset: new Vector3(0f, 0f, -9f), radius: 1f, priority: 10)
        ]);
        setB.UpdateFromModelTransforms(identityModel, Matrix4x4.Identity);

        SkeletalHitboxSet[] orderAB = [setA, setB];
        SkeletalHitboxSet[] orderBA = [setB, setA];

        // Closest + priority tie-breaking is deterministic regardless of set order.
        Assert.True(SkeletalHitQuery.TryRaycast(orderAB, Vector3.Zero, -Vector3.UnitZ, 20f, out var hitAB));
        Assert.True(SkeletalHitQuery.TryRaycast(orderBA, Vector3.Zero, -Vector3.UnitZ, 20f, out var hitBA));
        Assert.Equal(hitAB, hitBA);
        Assert.Equal(100, hitAB.TargetId);
        Assert.Equal(RegionCrest, hitAB.RegionId);
        Assert.Equal(2, hitAB.VolumeId);
        Assert.Equal(4f, hitAB.Distance, precision: 4);

        // Disable higher-priority volume -> falls back to sphere volume 1.
        Assert.True(setA.SetVolumeEnabled(2, false));
        Assert.True(SkeletalHitQuery.TryRaycast(orderAB, Vector3.Zero, -Vector3.UnitZ, 20f, out var afterDisable));
        Assert.Equal(1, afterDisable.VolumeId);
        Assert.Equal(RegionCore, afterDisable.RegionId);

        // Re-enable volume 2 and verify ray starting inside volume returns Distance == 0 and Normal == -dir.
        Assert.True(setA.SetVolumeEnabled(2, true));
        Assert.True(SkeletalHitQuery.TryRaycast(orderAB, new Vector3(0f, 0f, -5f), -Vector3.UnitZ, 20f, out var insideHit));
        Assert.Equal(0f, insideHit.Distance);
        Assert.Equal(Vector3.UnitZ, insideHit.Normal);

        // Tangential graze at x = 1.0 on unit sphere/box at z = -5.
        Assert.True(SkeletalHitQuery.TryRaycast(orderAB, new Vector3(1f, 0f, 0f), -Vector3.UnitZ, 20f, out var tangentHit));
        Assert.Equal(100, tangentHit.TargetId);

        // MaxDistance boundary strictly respected.
        Assert.False(SkeletalHitQuery.TryRaycast(orderAB, Vector3.Zero, -Vector3.UnitZ, 3.5f, out _));

        // Degenerate / NaN / zero direction safely returns false.
        Assert.False(SkeletalHitQuery.TryRaycast(orderAB, Vector3.Zero, Vector3.Zero, 20f, out _));
        Assert.False(SkeletalHitQuery.TryRaycast(orderAB, new Vector3(float.NaN, 0f, 0f), -Vector3.UnitZ, 20f, out _));

        // Broad aggregate bounds miss inner volumes without producing a false positive.
        Assert.False(SkeletalHitQuery.TryRaycast(orderAB, new Vector3(1.4f, 0.9f, 0f), -Vector3.UnitZ, 20f, out _));

        // Zero allocations after warmup on update + raycast.
        var actor = Matrix4x4.Identity;
        RunBatch(identityModel);
        var before = GC.GetAllocatedBytesForCurrentThread();
        RunBatch(identityModel);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        void RunBatch(ReadOnlySpan<Matrix4x4> pose)
        {
            for (var i = 0; i < 2000; i++)
            {
                setA.UpdateFromModelTransforms(pose, in actor);
                SkeletalHitQuery.TryRaycast(orderAB, Vector3.Zero, -Vector3.UnitZ, 20f, out _);
            }
        }
    }

    [Fact]
    public void StationarySweepRanksInitialContactsByPriorityAndPreservesOverlapDistances()
    {
        var set = new SkeletalHitboxSet(1,
        [
            SkeletalHitVolumeDescriptor.Sphere(1, 0, RegionCore, Vector3.UnitZ, 0.875f),
            SkeletalHitVolumeDescriptor.Sphere(2, 0, RegionCrest, Vector3.UnitZ, 0.75f, priority: 2)
        ]);
        set.UpdateFromModelTransforms([Matrix4x4.Identity], Matrix4x4.Identity);
        Span<SkeletalHitResult> hits = stackalloc SkeletalHitResult[1];
        Assert.Equal(1, SkeletalHitQuery.SweepSphere([set], Vector3.Zero, Vector3.Zero, 0.5f, hits, out var truncated));
        Assert.False(truncated);
        Assert.Equal(0f, hits[0].Distance);
        Assert.Equal(0f, hits[0].Fraction);
        Assert.Equal(2, hits[0].VolumeId);
        Assert.Equal(1, SkeletalHitQuery.OverlapSphere([set], Vector3.Zero, 0.5f, hits, out _, deduplicateByTarget: true));
        Assert.Equal(0.125f, hits[0].Distance);
        Assert.Equal(1, hits[0].VolumeId);
    }

    [Fact]
    public void OverlapAndSweepSphereDetectAllShapesAndDeduplicateMeleeContacts()
    {
        Span<Matrix4x4> identityModel = [Matrix4x4.Identity];
        var set = new SkeletalHitboxSet(targetId: 7,
        [
            SkeletalHitVolumeDescriptor.Sphere(1, 0, RegionCore, new Vector3(0f, 1f, -3f), 0.3f),
            SkeletalHitVolumeDescriptor.Capsule(2, 0, RegionAppendage, new Vector3(0.6f, 1f, -3f),
                Quaternion.Identity, radius: 0.15f, halfSegmentLength: 0.4f),
            SkeletalHitVolumeDescriptor.OrientedBox(3, 0, RegionCrest, new Vector3(-0.6f, 1f, -3f),
                Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.25f), new Vector3(0.25f, 0.25f, 0.25f))
        ]);
        set.UpdateFromModelTransforms(identityModel, Matrix4x4.Identity);
        SkeletalHitboxSet[] sets = [set];

        // Overlap sphere hits core and appendage.
        Span<SkeletalHitResult> overlapHits = stackalloc SkeletalHitResult[4];
        var overlapCount = SkeletalHitQuery.OverlapSphere(sets, new Vector3(0.3f, 1f, -3f), 0.35f, overlapHits, out var overlapTrunc);
        Assert.False(overlapTrunc);
        Assert.Equal(2, overlapCount);

        // Multi-step melee sweep across all three volumes of the same target.
        var tracker = new MeleeContactTracker(capacity: 8);
        Span<SkeletalHitResult> stepHits = stackalloc SkeletalHitResult[4];
        Span<SkeletalHitResult> accepted = stackalloc SkeletalHitResult[4];

        var c1 = SkeletalHitQuery.SweepSphere(sets, new Vector3(-1.5f, 1f, -3f), new Vector3(0f, 1f, -3f), 0.15f,
            stepHits, out _, deduplicateByTarget: false);
        Assert.True(c1 >= 1);
        var new1 = tracker.FilterNewContacts(stepHits[..c1], accepted, deduplicatePerRegion: false);
        Assert.Equal(1, new1);
        Assert.Equal(RegionCrest, accepted[0].RegionId);

        // Second step of the same swing hits more volumes on Target 7, but tracker blocks duplicate damage on Target 7!
        var c2 = SkeletalHitQuery.SweepSphere(sets, new Vector3(0f, 1f, -3f), new Vector3(1.5f, 1f, -3f), 0.15f,
            stepHits, out _, deduplicateByTarget: false);
        Assert.True(c2 >= 1);
        var new2 = tracker.FilterNewContacts(stepHits[..c2], accepted, deduplicatePerRegion: false);
        Assert.Equal(0, new2);

        // Resetting for a new swing with per-region deduplication allows distinct regions on the same target.
        tracker.Reset();
        var newPerRegion = tracker.FilterNewContacts(stepHits[..c2], accepted, deduplicatePerRegion: true);
        Assert.True(newPerRegion >= 2);
    }

    [Fact]
    public void LocalizedHitscanAndProjectileRespectWorldOcclusionCapsuleIndependenceAndFallbacks()
    {
        using var physics = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        // Wall at z = -6.
        physics.AddStaticBox(new Vector3(4f, 4f, 0.5f), new Vector3(0f, 1f, -6f), Quaternion.Identity);

        // Character controller at z = -3 (capsule radius 0.35), with an outstretched skeletal limb at x = 0.8 (outside capsule!).
        using var targetController = new CharacterController(physics,
            new CharacterControllerSettings { Radius = 0.35f, Height = 1.8f, EnableCharacterContacts = true }, new Vector3(0f, 0f, -3f));
        using var fallbackController = new CharacterController(physics,
            new CharacterControllerSettings { Radius = 0.4f, Height = 1.8f, EnableCharacterContacts = true }, new Vector3(3f, 0f, -3f));

        Span<Matrix4x4> identityModel = [Matrix4x4.Identity];
        var frontTarget = new SkeletalHitboxSet(targetId: 10,
        [
            SkeletalHitVolumeDescriptor.Sphere(1, 0, RegionCore, new Vector3(0f, 1f, -3f), 0.25f),
            SkeletalHitVolumeDescriptor.Sphere(2, 0, RegionAppendage, new Vector3(0.8f, 1f, -3f), 0.2f)
        ]) { MovementProxy = targetController };
        frontTarget.UpdateFromModelTransforms(identityModel, Matrix4x4.Identity);

        var occludedTarget = new SkeletalHitboxSet(targetId: 20,
        [
            SkeletalHitVolumeDescriptor.Sphere(1, 0, RegionCore, new Vector3(0f, 1f, -10f), 0.5f)
        ]);
        occludedTarget.UpdateFromModelTransforms(identityModel, Matrix4x4.Identity);

        SkeletalHitboxSet[] targets = [frontTarget, occludedTarget];
        var worldMask = CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic;

        // 1. Wall behind frontTarget does NOT override closer skeletal hit.
        var hitFront = Hitscan.TraceLocalized(physics, new Vector3(0f, 1f, 0f), -Vector3.UnitZ, -Vector3.UnitZ,
            25f, worldMask, shooter: null, targets);
        Assert.Equal(LocalizedHitKind.SkeletalVolume, hitFront.Kind);
        Assert.Equal(10, hitFront.SkeletalHit.TargetId);
        Assert.Equal(RegionCore, hitFront.SkeletalHit.RegionId);

        // 2. Outstretched limb outside character capsule is still hit cleanly.
        var hitLimb = Hitscan.TraceLocalized(physics, new Vector3(0.8f, 1f, 0f), -Vector3.UnitZ, -Vector3.UnitZ,
            25f, worldMask, shooter: null, targets);
        Assert.Equal(LocalizedHitKind.SkeletalVolume, hitLimb.Kind);
        Assert.Equal(RegionAppendage, hitLimb.SkeletalHit.RegionId);

        // 3. Excluding frontTarget shoots past it into the wall at z = -6, blocking occludedTarget at z = -10!
        var hitWall = Hitscan.TraceLocalized(physics, new Vector3(0f, 1f, 0f), -Vector3.UnitZ, -Vector3.UnitZ,
            25f, worldMask, shooter: null, targets, excludedTargetId: 10);
        Assert.Equal(LocalizedHitKind.WorldPhysics, hitWall.Kind);
        Assert.InRange(hitWall.Distance, 5.7f, 5.8f);

        // 4. Target without skeletal hitboxes (at x = 3, z = -3) is still hit via fallbackPhysicsMask.
        var hitFallback = Hitscan.TraceLocalized(physics, new Vector3(3f, 1f, 0f), -Vector3.UnitZ, -Vector3.UnitZ,
            25f, worldMask, shooter: null, targets, fallbackPhysicsMask: CollisionLayer.Character);
        Assert.Equal(LocalizedHitKind.WorldPhysics, hitFallback.Kind);
        Assert.True(hitFallback.PhysicsContact.IsCharacter);
        Assert.Same(fallbackController, hitFallback.PhysicsContact.Character);

        var behind = new SkeletalHitboxSet(30,
            [SkeletalHitVolumeDescriptor.Sphere(1, 0, RegionCore, new Vector3(3f, 1f, -5f), 0.25f)]);
        behind.UpdateFromModelTransforms(identityModel, Matrix4x4.Identity);
        var mixed = Hitscan.TraceLocalized(physics, new Vector3(3f, 1f, 0f), -Vector3.UnitZ, -Vector3.UnitZ,
            25f, worldMask, null, [behind], fallbackPhysicsMask: CollisionLayer.Character);
        Assert.Same(fallbackController, mixed.PhysicsContact.Character);
        var refined = Hitscan.TraceLocalized(physics, Vector3.UnitY, -Vector3.UnitZ, -Vector3.UnitZ,
            25f, worldMask, null, targets, fallbackPhysicsMask: CollisionLayer.Character);
        Assert.Equal(LocalizedHitKind.SkeletalVolume, refined.Kind);

        var inside = Hitscan.TraceLocalized(physics, new Vector3(0f, 1f, -3f), -Vector3.UnitZ, -Vector3.UnitZ,
            25f, worldMask, null, targets, fallbackPhysicsMask: CollisionLayer.Character);
        Assert.Equal(LocalizedHitKind.SkeletalVolume, inside.Kind);
        Assert.Equal(0f, inside.Distance);

        // 5. Fast projectile (60 m/s in a 0.1s step = 6m step) continuously hits frontTarget at z = -3 without tunneling!
        var flight = new ProjectileFlight(new Vector3(0f, 1f, 0f), new Vector3(0f, 0f, -60f), gravity: 0f, duration: 1f, groundY: 0f);
        Assert.True(flight.StepLocalized(0.1f, physics, thrower: null, worldMask, targets, out var projImpact));
        Assert.Equal(LocalizedHitKind.SkeletalVolume, projImpact.Kind);
        Assert.Equal(10, projImpact.SkeletalHit.TargetId);
        Assert.Equal(RegionCore, projImpact.SkeletalHit.RegionId);
        Assert.False(flight.IsInFlight);
    }

    [Fact]
    public void TraceLocalizedMixedPopulationSkipsSkeletalMovementCapsuleToHitFallbackBehindIt()
    {
        using var physics = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        var worldMask = CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic;

        // Shooter at Z = 0, Character A (skeletal) at Z = -3, Character B (fallback physical) at Z = -5, Wall at Z = -8.
        using var shooter = new CharacterController(physics,
            new CharacterControllerSettings { Radius = 0.35f, Height = 1.8f, EnableCharacterContacts = true }, new Vector3(0f, 0f, 0f));
        using var charA = new CharacterController(physics,
            new CharacterControllerSettings { Radius = 0.45f, Height = 1.8f, EnableCharacterContacts = true }, new Vector3(0f, 0f, -3f));
        using var charB = new CharacterController(physics,
            new CharacterControllerSettings { Radius = 0.45f, Height = 1.8f, EnableCharacterContacts = true }, new Vector3(0f, 0f, -5f));
        physics.AddStaticBox(new Vector3(4f, 4f, 0.5f), new Vector3(0f, 1f, -8f), Quaternion.Identity);

        Span<Matrix4x4> identity = [Matrix4x4.Identity];

        // Character A's movement capsule crosses the ray at X=0, Y=1, Z=-3, but its skeletal volume is offset to X=0.8 (misses ray!).
        var setA = new SkeletalHitboxSet(targetId: 100,
        [
            SkeletalHitVolumeDescriptor.Sphere(1, 0, RegionCore, new Vector3(0.8f, 1f, -3f), 0.2f)
        ]) { MovementProxy = charA };
        setA.UpdateFromModelTransforms(identity, Matrix4x4.Identity);

        // Variation: another skeletal target C behind B at Z = -6.5.
        var setC = new SkeletalHitboxSet(targetId: 300,
        [
            SkeletalHitVolumeDescriptor.Sphere(1, 0, RegionCore, new Vector3(0f, 1f, -6.5f), 0.3f)
        ]);
        setC.UpdateFromModelTransforms(identity, Matrix4x4.Identity);

        // 1. A's capsule is skipped -> hits B at Z = -5 (does NOT hit A's capsule, does NOT pass through B to wall).
        var hitBOnlyA = Hitscan.TraceLocalized(physics, new Vector3(0f, 1f, 0f), -Vector3.UnitZ, -Vector3.UnitZ,
            25f, worldMask, shooter, [setA], fallbackPhysicsMask: CollisionLayer.Character);
        Assert.Equal(LocalizedHitKind.WorldPhysics, hitBOnlyA.Kind);
        Assert.True(hitBOnlyA.PhysicsContact.IsCharacter);
        Assert.Same(charB, hitBOnlyA.PhysicsContact.Character);
        Assert.InRange(hitBOnlyA.Distance, 4.5f, 4.6f);

        // 2. With skeletal target C behind B: B is still the closest valid hit, regardless of target span order.
        var hitBOrderAC = Hitscan.TraceLocalized(physics, new Vector3(0f, 1f, 0f), -Vector3.UnitZ, -Vector3.UnitZ,
            25f, worldMask, shooter, [setA, setC], fallbackPhysicsMask: CollisionLayer.Character);
        var hitBOrderCA = Hitscan.TraceLocalized(physics, new Vector3(0f, 1f, 0f), -Vector3.UnitZ, -Vector3.UnitZ,
            25f, worldMask, shooter, [setC, setA], fallbackPhysicsMask: CollisionLayer.Character);
        Assert.Equal(LocalizedHitKind.WorldPhysics, hitBOrderAC.Kind);
        Assert.Same(charB, hitBOrderAC.PhysicsContact.Character);
        Assert.Equal(hitBOrderAC, hitBOrderCA);

        // 3. Multiple skipped movement capsules before a valid fallback target.
        using var charA2 = new CharacterController(physics,
            new CharacterControllerSettings { Radius = 0.45f, Height = 1.8f, EnableCharacterContacts = true }, new Vector3(0f, 0f, -4f));
        var setA2 = new SkeletalHitboxSet(targetId: 101,
        [
            SkeletalHitVolumeDescriptor.Sphere(1, 0, RegionCore, new Vector3(-0.8f, 1f, -4f), 0.2f)
        ]) { MovementProxy = charA2 };
        setA2.UpdateFromModelTransforms(identity, Matrix4x4.Identity);

        var hitAfterTwoSkipped = Hitscan.TraceLocalized(physics, new Vector3(0f, 1f, 0f), -Vector3.UnitZ, -Vector3.UnitZ,
            25f, worldMask, shooter, [setA, setA2, setC], fallbackPhysicsMask: CollisionLayer.Character);
        Assert.Equal(LocalizedHitKind.WorldPhysics, hitAfterTwoSkipped.Kind);
        Assert.Same(charB, hitAfterTwoSkipped.PhysicsContact.Character);

        // 4. Origin inside skipped movement capsule A still hits fallback B behind it.
        var fromInsideSkipped = Hitscan.TraceLocalized(physics, new Vector3(0f, 1f, -3f), -Vector3.UnitZ, -Vector3.UnitZ,
            25f, worldMask, shooter, [setA, setA2, setC], fallbackPhysicsMask: CollisionLayer.Character);
        Assert.Equal(LocalizedHitKind.WorldPhysics, fromInsideSkipped.Kind);
        Assert.Same(charB, fromInsideSkipped.PhysicsContact.Character);

        // 5. Clearing MovementProxy on disposal prevents stale retention.
        setA2.MovementProxy = null;
        charA2.Dispose();
        Assert.Null(setA2.MovementProxy);

        // 6. Zero allocations in steady state for mixed-population filtered hitscan.
        SkeletalHitboxSet[] mixedTargets = [setA, setC];
        for (var i = 0; i < 64; i++)
            _ = Hitscan.TraceLocalized(physics, new Vector3(0f, 1f, 0f), -Vector3.UnitZ, -Vector3.UnitZ,
                25f, worldMask, shooter, mixedTargets, fallbackPhysicsMask: CollisionLayer.Character);

        var ok = true;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 500; i++)
        {
            var r = Hitscan.TraceLocalized(physics, new Vector3(0f, 1f, 0f), -Vector3.UnitZ, -Vector3.UnitZ,
                25f, worldMask, shooter, mixedTargets, fallbackPhysicsMask: CollisionLayer.Character);
            ok &= ReferenceEquals(r.PhysicsContact.Character, charB);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(ok);
        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void TraceLocalizedHandlesWallBetweenTargetsRegionFilterDisabledVolumeAndExactRange()
    {
        using var physics = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        var worldMask = CollisionLayer.WorldStatic;
        // Wall at Z = -5 (thickness 0.5 -> front face at Z = -4.75).
        physics.AddStaticBox(new Vector3(4f, 4f, 0.5f), new Vector3(0f, 1f, -5f), Quaternion.Identity);

        Span<Matrix4x4> identity = [Matrix4x4.Identity];
        var front = new SkeletalHitboxSet(1,
        [
            SkeletalHitVolumeDescriptor.Sphere(1, 0, RegionCore, new Vector3(0f, 1f, -3f), 0.25f),
            SkeletalHitVolumeDescriptor.Sphere(2, 0, RegionCrest, new Vector3(0f, 1f, -3f), 0.25f, priority: 2)
        ]);
        front.UpdateFromModelTransforms(identity, Matrix4x4.Identity);

        var back = new SkeletalHitboxSet(2,
        [
            SkeletalHitVolumeDescriptor.Sphere(1, 0, RegionCore, new Vector3(0f, 1f, -7f), 0.25f)
        ]);
        back.UpdateFromModelTransforms(identity, Matrix4x4.Identity);

        SkeletalHitboxSet[] targets = [front, back];

        // Region filter selects RegionCore over higher-priority RegionCrest.
        var coreOnly = Hitscan.TraceLocalized(physics, new Vector3(0f, 1f, 0f), -Vector3.UnitZ, -Vector3.UnitZ,
            20f, worldMask, null, targets, requiredRegionId: RegionCore);
        Assert.Equal(LocalizedHitKind.SkeletalVolume, coreOnly.Kind);
        Assert.Equal(RegionCore, coreOnly.SkeletalHit.RegionId);
        Assert.Equal(2.75f / 20f, coreOnly.SkeletalHit.Fraction, precision: 4);

        // Disabling front target's volumes lets ray hit wall between front and back, blocking back target.
        front.SetRegionEnabled(RegionCore, false);
        front.SetRegionEnabled(RegionCrest, false);
        var hitWall = Hitscan.TraceLocalized(physics, new Vector3(0f, 1f, 0f), -Vector3.UnitZ, -Vector3.UnitZ,
            20f, worldMask, null, targets);
        Assert.Equal(LocalizedHitKind.WorldPhysics, hitWall.Kind);
        Assert.InRange(hitWall.Distance, 4.74f, 4.76f);

        // Exact max range hits front surface at 2.75m; slightly shorter misses.
        front.SetRegionEnabled(RegionCore, true);
        var exactHit = Hitscan.TraceLocalized(physics, new Vector3(0f, 1f, 0f), -Vector3.UnitZ, -Vector3.UnitZ,
            2.75f, worldMask, null, [front]);
        Assert.Equal(LocalizedHitKind.SkeletalVolume, exactHit.Kind);
        Assert.Equal(1f, exactHit.SkeletalHit.Fraction, precision: 4);

        var justShort = Hitscan.TraceLocalized(physics, new Vector3(0f, 1f, 0f), -Vector3.UnitZ, -Vector3.UnitZ,
            2.74f, worldMask, null, [front]);
        Assert.Equal(LocalizedHitKind.None, justShort.Kind);
    }

    [Fact]
    public void ProjectileFlightWithPositiveRadiusRespectsPhysicalSideWallOcclusionAndEdgeCases()
    {
        using var physics = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        var worldMask = CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic;

        // Side wall whose left face is at X = 0.2, spanning Z in [-5, -3].
        // A projectile traveling along X = 0 with sweepRadius = 0.35 has its center clear of the wall (0 < 0.2),
        // but its swept sphere clips the wall at X = 0.2 before reaching the skeletal target at Z = -7!
        physics.AddStaticBox(new Vector3(1.0f, 4f, 2.0f), new Vector3(0.7f, 1f, -4f), Quaternion.Identity);

        Span<Matrix4x4> identity = [Matrix4x4.Identity];
        var targetBehindWall = new SkeletalHitboxSet(50,
        [
            SkeletalHitVolumeDescriptor.Sphere(1, 0, RegionCore, new Vector3(0f, 1f, -7f), 0.3f)
        ]);
        targetBehindWall.UpdateFromModelTransforms(identity, Matrix4x4.Identity);
        SkeletalHitboxSet[] targets = [targetBehindWall];

        // 1. Positive radius projectile is occluded by the side wall before reaching the target behind it!
        var swept = new ProjectileFlight(new Vector3(0f, 1f, 0f), new Vector3(0f, 0f, -20f), gravity: 0f, duration: 1f, groundY: 0f);
        Assert.True(swept.StepLocalized(0.5f, physics, thrower: null, worldMask, targets, out var wallImpact, sweepRadius: 0.35f));
        Assert.Equal(LocalizedHitKind.WorldPhysics, wallImpact.Kind);
        Assert.InRange(wallImpact.PhysicsContact.Distance, 2.6f, 3.1f);
        Assert.False(swept.IsInFlight);

        // Repeated call after impact returns false.
        Assert.False(swept.StepLocalized(0.1f, physics, thrower: null, worldMask, targets, out _, sweepRadius: 0.35f));

        // 2. Zero-radius projectile passes cleanly past X = 0.2 and hits the skeletal target at Z = -7!
        var rayProj = new ProjectileFlight(new Vector3(0f, 1f, 0f), new Vector3(0f, 0f, -20f), gravity: 0f, duration: 1f, groundY: 0f);
        Assert.True(rayProj.StepLocalized(0.5f, physics, thrower: null, worldMask, targets, out var skeletalImpact, sweepRadius: 0f));
        Assert.Equal(LocalizedHitKind.SkeletalVolume, skeletalImpact.Kind);
        Assert.Equal(50, skeletalImpact.SkeletalHit.TargetId);
        Assert.Equal(6.7f / 10f, skeletalImpact.SkeletalHit.Fraction, precision: 3);

        // 3. Target in front of the side wall is still hit before the wall.
        var frontTarget = new SkeletalHitboxSet(51,
        [
            SkeletalHitVolumeDescriptor.Sphere(1, 0, RegionCore, new Vector3(0f, 1f, -1.5f), 0.25f)
        ]);
        frontTarget.UpdateFromModelTransforms(identity, Matrix4x4.Identity);
        var frontShot = new ProjectileFlight(new Vector3(0f, 1f, 0f), new Vector3(0f, 0f, -20f), gravity: 0f, duration: 1f, groundY: 0f);
        Assert.True(frontShot.StepLocalized(0.5f, physics, thrower: null, worldMask, [frontTarget, targetBehindWall], out var frontImpact, sweepRadius: 0.35f));
        Assert.Equal(LocalizedHitKind.SkeletalVolume, frontImpact.Kind);
        Assert.Equal(51, frontImpact.SkeletalHit.TargetId);
        Assert.InRange(frontImpact.SkeletalHit.Distance, 0.89f, 0.91f); // 1.5 - (0.25 + 0.35) = 0.90

        // 4. Projectile starting already overlapping the wall reports Distance == 0 immediately.
        var embedded = new ProjectileFlight(new Vector3(0.1f, 1f, -4f), new Vector3(0f, 0f, -10f), gravity: 0f, duration: 1f, groundY: 0f);
        Assert.True(embedded.StepLocalized(0.1f, physics, thrower: null, worldMask, targets, out var overlapImpact, sweepRadius: 0.35f));
        Assert.Equal(LocalizedHitKind.WorldPhysics, overlapImpact.Kind);
        Assert.Equal(0f, overlapImpact.PhysicsContact.Distance);

        // 5. Thrower exclusion works with positive sweepRadius.
        using var thrower = new CharacterController(physics,
            new CharacterControllerSettings { Radius = 0.35f, Height = 1.8f, EnableCharacterContacts = true }, new Vector3(0f, 0f, 0f));
        var selfCleared = new ProjectileFlight(new Vector3(0f, 1f, 0f), new Vector3(0f, 0f, -20f), gravity: 0f, duration: 1f, groundY: 0f);
        Assert.True(selfCleared.StepLocalized(0.5f, physics, thrower, CollisionLayer.WorldStatic | CollisionLayer.Character, [frontTarget], out var selfClearedImpact, sweepRadius: 0.35f));
        Assert.Equal(LocalizedHitKind.SkeletalVolume, selfClearedImpact.Kind);
        Assert.Equal(51, selfClearedImpact.SkeletalHit.TargetId);

        // 6. Plain IRaycastSource without ISphereSweepSource throws NotSupportedException for positive radius + physical mask.
        var rayOnlySource = new StubRaycastOnlySource();
        var unsupported = new ProjectileFlight(Vector3.Zero, -Vector3.UnitZ * 10f, gravity: 0f, duration: 1f, groundY: 0f);
        Assert.Throws<NotSupportedException>(() =>
            unsupported.StepLocalized(0.1f, rayOnlySource, thrower: null, worldMask, targets, out _, sweepRadius: 0.25f));

        Assert.Equal(0f, unsupported.Elapsed);
        Assert.Equal(Vector3.Zero, unsupported.Position);
        Assert.False(unsupported.StepLocalized(0.1f, rayOnlySource, null, worldMask, [], out _));
        Assert.Equal(-Vector3.UnitZ, unsupported.Position);

        // 7. Zero steady-state allocations for swept localized projectile step.
        for (var i = 0; i < 64; i++)
        {
            var w = new ProjectileFlight(new Vector3(0f, 1f, 0f), new Vector3(0f, 0f, -20f), gravity: 0f, duration: 1f, groundY: 0f);
            _ = w.StepLocalized(0.5f, physics, thrower, worldMask, targets, out _, sweepRadius: 0.35f);
        }
        var ok = true;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 500; i++)
        {
            var w = new ProjectileFlight(new Vector3(0f, 1f, 0f), new Vector3(0f, 0f, -20f), gravity: 0f, duration: 1f, groundY: 0f);
            ok &= w.StepLocalized(0.5f, physics, thrower, worldMask, targets, out var imp, sweepRadius: 0.35f)
                && imp.Kind == LocalizedHitKind.WorldPhysics;
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(ok);
        Assert.Equal(0L, allocated);
    }

    private sealed class StubRaycastOnlySource : IRaycastSource
    {
        public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, CollisionLayer layerMask,
            CharacterController? ignoredCharacter, out PhysicsRayHit hit)
        {
            hit = default;
            return false;
        }
    }

    [Fact]
    public void LongRangeAndFarOriginRaycastsAvoidCatastrophicCancellationAndHandleReflections()
    {
        Span<Matrix4x4> identity = [Matrix4x4.Identity];

        // 500m shot against a 0.2m sphere and 0.2m capsule at far world coordinates (10000, 0, 10000).
        var farBase = new Vector3(10_000f, 0f, 10_000f);
        var set = new SkeletalHitboxSet(77,
        [
            SkeletalHitVolumeDescriptor.Sphere(1, 0, RegionCore, farBase + new Vector3(0f, 1f, -500f), 0.2f),
            SkeletalHitVolumeDescriptor.Capsule(2, 0, RegionAppendage, farBase + new Vector3(2f, 1f, -500f), Quaternion.Identity, 0.2f, 0.4f)
        ]);
        set.UpdateFromModelTransforms(identity, Matrix4x4.Identity);

        // Center hit at 500m - 0.2m = 499.8m.
        Assert.True(SkeletalHitQuery.TryRaycast([set], farBase + new Vector3(0f, 1f, 0f), -Vector3.UnitZ, 600f, out var sphereHit));
        Assert.Equal(1, sphereHit.VolumeId);
        Assert.InRange(sphereHit.Distance, 499.79f, 499.81f);

        // Miss by 0.01m outside radius at 500m must NOT false-positive.
        Assert.False(SkeletalHitQuery.TryRaycast([set], farBase + new Vector3(0.21f, 1f, 0f), -Vector3.UnitZ, 600f, out _));

        // Capsule hit at 500m.
        Assert.True(SkeletalHitQuery.TryRaycast([set], farBase + new Vector3(2f, 1f, 0f), -Vector3.UnitZ, 600f, out var capHit));
        Assert.Equal(2, capHit.VolumeId);
        Assert.InRange(capHit.Distance, 499.79f, 499.81f);

        // Reflection transform (negative X scale) produces a valid active volume.
        var reflected = new SkeletalHitboxSet(78,
        [
            SkeletalHitVolumeDescriptor.OrientedBox(1, 0, RegionCore, new Vector3(1f, 0f, 0f), Quaternion.Identity, new Vector3(0.5f, 0.5f, 0.5f))
        ]);
        var reflectMatrix = Matrix4x4.CreateScale(-1f, 1f, 1f);
        reflected.UpdateFromModelTransforms(identity, in reflectMatrix);
        Assert.True(reflected.HasActiveVolumes);
        Assert.Equal(-1f, reflected.WorldVolumes[0].Center.X, precision: 4);
    }

    [Fact]
    public void SweepSphereAgainstObbCornerVoronoiRegionProducesNoFalsePositives()
    {
        Span<Matrix4x4> identity = [Matrix4x4.Identity];
        var set = new SkeletalHitboxSet(88,
        [
            SkeletalHitVolumeDescriptor.OrientedBox(1, 0, RegionCore, Vector3.Zero, Quaternion.Identity, Vector3.One)
        ]);
        set.UpdateFromModelTransforms(identity, Matrix4x4.Identity);

        Span<SkeletalHitResult> hits = stackalloc SkeletalHitResult[2];
        // Start inside expanded AABB [-2, 2]^3 at (1.8, 1.8, 0), outside rounded OBB (dist to corner (1,1,0) is sqrt(1.28) ~ 1.131 > 1.0).
        // Sweeping away (+X) must NOT hit!
        var awayCount = SkeletalHitQuery.SweepSphere([set], new Vector3(1.8f, 1.8f, 0f), new Vector3(3f, 1.8f, 0f), 1.0f, hits, out _);
        Assert.Equal(0, awayCount);

        // Sweeping diagonally past the corner outside radius 1.0 must NOT hit!
        var grazeMiss = SkeletalHitQuery.SweepSphere([set], new Vector3(2.5f, 1.0f, 0f), new Vector3(1.0f, 2.5f, 0f), 1.0f, hits, out _);
        Assert.Equal(0, grazeMiss);

        // Sweeping directly toward corner (1, 1, 0) from (1.8, 1.8, 0) hits at distance sqrt(1.28) - 1.0 ~ 0.13137.
        var cornerCount = SkeletalHitQuery.SweepSphere([set], new Vector3(1.8f, 1.8f, 0f), new Vector3(1.0f, 1.0f, 0f), 1.0f, hits, out _);
        Assert.Equal(1, cornerCount);
        Assert.InRange(hits[0].Distance, 0.130f, 0.133f);
    }

    [Fact]
    public void EnableDisableStateNeverReactivatesStaleOrInvalidGeometry()
    {
        Span<Matrix4x4> identity = [Matrix4x4.Identity];
        var set = new SkeletalHitboxSet(99,
        [
            SkeletalHitVolumeDescriptor.Sphere(1, 0, RegionCore, Vector3.UnitZ * -3f, 0.5f, enabled: false)
        ]);

        // Update while disabled -> never evaluated validly, so enabling before next update must NOT activate stale geometry.
        set.UpdateFromModelTransforms(identity, Matrix4x4.Identity);
        Assert.False(set.HasActiveVolumes);
        Assert.True(set.SetVolumeEnabled(1, true));
        Assert.False(set.HasActiveVolumes);

        // Update while enabled -> now validly evaluated.
        set.UpdateFromModelTransforms(identity, Matrix4x4.Identity);
        Assert.True(set.HasActiveVolumes);

        // Disable then re-enable before pose changes -> reactivates cleanly using current pose.
        Assert.True(set.SetVolumeEnabled(1, false));
        Assert.False(set.HasActiveVolumes);
        Assert.True(set.SetVolumeEnabled(1, true));
        Assert.True(set.HasActiveVolumes);
        Assert.True(SkeletalHitQuery.TryRaycast([set], Vector3.Zero, -Vector3.UnitZ, 10f, out _));
    }
}
