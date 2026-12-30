using Smoke.Animation;
using Smoke.Combat;
using Smoke.Physics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class SkeletalHitboxTests
{
    private const int RegionCore = 10;
    private const int RegionCrest = 20;
    private const int RegionAppendage = 30;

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
        setA.UpdateFromModelTransforms(identityModel, in actor);
        SkeletalHitQuery.TryRaycast(orderAB, Vector3.Zero, -Vector3.UnitZ, 20f, out _);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 2000; i++)
        {
            setA.UpdateFromModelTransforms(identityModel, in actor);
            SkeletalHitQuery.TryRaycast(orderAB, Vector3.Zero, -Vector3.UnitZ, 20f, out _);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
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
        ]);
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

        // 5. Fast projectile (60 m/s in a 0.1s step = 6m step) continuously hits frontTarget at z = -3 without tunneling!
        var flight = new ProjectileFlight(new Vector3(0f, 1f, 0f), new Vector3(0f, 0f, -60f), gravity: 0f, duration: 1f, groundY: 0f);
        Assert.True(flight.StepLocalized(0.1f, physics, thrower: null, worldMask, targets, out var projImpact));
        Assert.Equal(LocalizedHitKind.SkeletalVolume, projImpact.Kind);
        Assert.Equal(10, projImpact.SkeletalHit.TargetId);
        Assert.Equal(RegionCore, projImpact.SkeletalHit.RegionId);
        Assert.False(flight.IsInFlight);
    }
}
