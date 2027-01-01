using Smoke.Animation;
using Smoke.Characters;
using Smoke.Combat;
using Smoke.Physics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class PhysicalAnimationPlatformAllocations { }

public sealed class PhysicalAnimationIntegrationTests
{
    private static Skeleton CreateBranchedSkeleton()
    {
        // 6 joints, only 4 mapped to physics bodies (joint 1 is an unmapped intermediate spine, joint 5 is an unmapped tip).
        // 0: root -> 1: mid (unmapped) -> 2: upper -> 3: limbA -> 5: tipA (unmapped)
        //                                         -> 4: limbB
        string[] names = ["root", "mid", "upper", "limbA", "limbB", "tipA"];
        int[] parents = [-1, 0, 1, 2, 2, 3];
        JointTransform[] rest =
        [
            new(new Vector3(0f, 0.8f, 0f), Quaternion.Identity, Vector3.One),
            new(new Vector3(0f, 0.3f, 0f), Quaternion.Identity, Vector3.One),
            new(new Vector3(0f, 0.3f, 0f), Quaternion.Identity, Vector3.One),
            new(new Vector3(0.3f, 0f, 0f), Quaternion.Identity, Vector3.One),
            new(new Vector3(-0.3f, 0f, 0f), Quaternion.Identity, Vector3.One),
            new(new Vector3(0.25f, 0f, 0f), Quaternion.Identity, Vector3.One)
        ];
        Matrix4x4[] invBind = new Matrix4x4[6];
        Array.Fill(invBind, Matrix4x4.Identity);
        return new Skeleton(names, parents, rest, invBind);
    }

    [Fact]
    public void JointToBodyMappingAncestorResolutionAndRoundTripPoseBlendPreserveTransforms()
    {
        var skeleton = CreateBranchedSkeleton();
        // Map slots [0..3] -> joints [0 (root), 2 (upper), 3 (limbA), 4 (limbB)].
        var binder = new RagdollPoseBinder(skeleton, [0, 2, 3, 4]);

        // Direct lookups.
        Assert.True(binder.TryGetBodySlotForJoint(3, out var limbASlot));
        Assert.Equal(2, limbASlot);
        Assert.False(binder.TryGetBodySlotForJoint(5, out _));

        // Ancestor resolution: unmapped tipA (5) resolves to limbA (slot 2, 1 hop); unmapped mid (1) resolves to root (slot 0, 1 hop).
        Assert.True(binder.TryResolveNearestBodySlot(skeleton, 5, out var resolvedSlot, out var hops));
        Assert.Equal(2, resolvedSlot);
        Assert.Equal(1, hops);

        Assert.True(binder.TryResolveNearestBodySlot(skeleton, 1, out var midSlot, out var midHops));
        Assert.Equal(0, midSlot);
        Assert.Equal(1, midHops);

        // Calibrate body frames with non-zero center-of-mass offsets.
        Span<Matrix4x4> bodyToJoint = stackalloc Matrix4x4[4];
        Vector3[] offsets = [new(0f, 0.05f, 0f), new(0f, 0.1f, 0f), new(0.12f, 0f, 0f), new(-0.12f, 0f, 0f)];
        Quaternion[] refRots = [Quaternion.Identity, Quaternion.Identity, Quaternion.Identity, Quaternion.Identity];
        binder.CalibrateBodyFramesFromLocalOffsets(offsets, refRots, bodyToJoint);

        // Evaluate an articulated animated pose under a translated & rotated actor world transform.
        Span<JointTransform> localPose = stackalloc JointTransform[skeleton.JointCount];
        Span<Matrix4x4> modelOriginal = stackalloc Matrix4x4[skeleton.JointCount];
        Span<Matrix4x4> modelRoundTrip = stackalloc Matrix4x4[skeleton.JointCount];
        SkeletonPose.CopyRestPose(skeleton, localPose);
        localPose[2] = localPose[2] with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.4f) };
        localPose[3] = localPose[3] with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.6f) };
        SkeletonPose.ComputeModelTransforms(skeleton, localPose, modelOriginal);
        modelOriginal.CopyTo(modelRoundTrip);

        var actorWorld = Matrix4x4.CreateFromAxisAngle(Vector3.UnitY, 0.7f) * Matrix4x4.CreateTranslation(new Vector3(4f, 0f, -3f));

        // Round-trip: pose -> world body poses -> blend at weight 1.0 -> must match original model transforms!
        Span<RagdollWorldPose> worldBodies = stackalloc RagdollWorldPose[4];
        binder.ReadWorldBodyPoses(modelOriginal, actorWorld, bodyToJoint, worldBodies);
        binder.BlendWorldBodyPoses(skeleton, localPose, modelRoundTrip, actorWorld, bodyToJoint, worldBodies,
            globalWeight: 1f, perBodyWeights: default, affectRootJoints: true);

        for (var j = 0; j < skeleton.JointCount; j++)
        {
            Assert.True(Vector3.Distance(modelOriginal[j].Translation, modelRoundTrip[j].Translation) < 1e-3f,
                $"Joint {j} translation drifted on round-trip.");
        }

        // Weight 0 preserves pose identically across repeated evaluations (no drift).
        Span<Matrix4x4> modelZero = stackalloc Matrix4x4[skeleton.JointCount];
        modelOriginal.CopyTo(modelZero);
        worldBodies[2] = new RagdollWorldPose(worldBodies[2].Position + new Vector3(0f, 1f, 0f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, 1.2f));
        for (var iter = 0; iter < 10; iter++)
            binder.BlendWorldBodyPoses(skeleton, localPose, modelZero, actorWorld, bodyToJoint, worldBodies, 0f, default);
        Assert.Equal(modelOriginal[3].Translation, modelZero[3].Translation);

        // Partial per-body weights: only limbA (slot 2) blended, limbB (slot 3) stays unaffected, unmapped tipA follows limbA!
        Span<Matrix4x4> modelPartial = stackalloc Matrix4x4[skeleton.JointCount];
        modelOriginal.CopyTo(modelPartial);
        ReadOnlySpan<float> partialWeights = [0f, 0f, 1f, 0f];
        binder.BlendWorldBodyPoses(skeleton, localPose, modelPartial, actorWorld, bodyToJoint, worldBodies, 1f, partialWeights, affectRootJoints: false);

        Assert.True(Vector3.Distance(modelPartial[3].Translation, modelOriginal[3].Translation) > 0.5f);
        Assert.True(Vector3.Distance(modelPartial[5].Translation, modelOriginal[5].Translation) > 0.5f); // child tipA followed limbA
        Assert.True(Vector3.Distance(modelPartial[4].Translation, modelOriginal[4].Translation) < 1e-4f); // limbB untouched
        Assert.True(Vector3.Distance(modelPartial[0].Translation, modelOriginal[0].Translation) < 1e-4f); // root untouched
    }

    [Fact]
    public void VelocityEstimatorHandlesTranslationRotationHemisphereFlipTeleportAndClamp()
    {
        var estimator = new PoseVelocityEstimator(bodyCount: 2);
        Assert.False(estimator.HasHistory);

        const float dt = 1f / 60f;
        var startPoses = new RagdollWorldPose[]
        {
            new(new Vector3(0f, 1f, 0f), Quaternion.Identity),
            new(new Vector3(1f, 1f, 0f), Quaternion.Identity)
        };
        estimator.Observe(startPoses, dt);
        Assert.True(estimator.HasHistory);
        Assert.Equal(Vector3.Zero, estimator.LinearVelocities[0]);
        Assert.Equal(Vector3.Zero, estimator.AngularVelocities[0]);

        // Uniform translation (6 m/s in +X) + rotation (2 rad/s around +Y) with flipped-sign quaternion (-q)!
        var qNext = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 2f * dt);
        var nextPoses = new RagdollWorldPose[]
        {
            new(new Vector3(6f * dt, 1f, 0f), -qNext), // negated quaternion = same rotation!
            new(new Vector3(1f + 6f * dt, 1f, 0f), qNext)
        };
        estimator.Observe(nextPoses, dt);

        Assert.Equal(6f, estimator.LinearVelocities[0].X, precision: 2);
        Assert.Equal(2f, estimator.AngularVelocities[0].Y, precision: 2);
        Assert.Equal(2f, estimator.AngularVelocities[1].Y, precision: 2);

        // Teleport detection zeroes velocities instead of producing an explosion.
        var teleported = new RagdollWorldPose[]
        {
            new(new Vector3(50f, 1f, 0f), Quaternion.Identity),
            new(new Vector3(51f, 1f, 0f), Quaternion.Identity)
        };
        estimator.Observe(teleported, dt, teleportDistanceThreshold: 5f);
        Assert.Equal(Vector3.Zero, estimator.LinearVelocities[0]);
        Assert.Equal(Vector3.Zero, estimator.AngularVelocities[0]);

        // Rigid actor velocity helper computes v = vActor + w x r.
        Span<Vector3> lin = stackalloc Vector3[2];
        Span<Vector3> ang = stackalloc Vector3[2];
        PoseVelocityEstimator.ComputeRigidActorBodyVelocities(
            actorWorldPosition: Vector3.Zero,
            actorLinearVelocity: new Vector3(2f, 0f, 0f),
            actorAngularVelocity: new Vector3(0f, 3f, 0f),
            bodyWorldPoses: startPoses,
            lin, ang);
        // Body 1 is at (1, 1, 0): (0,3,0) x (1,1,0) = (0, 0, -3).
        Assert.Equal(2f, lin[1].X, precision: 3);
        Assert.Equal(-3f, lin[1].Z, precision: 3);
        Assert.Equal(3f, ang[1].Y, precision: 3);
    }

    [Fact]
    public void PhysicalInfluenceTrackAndPoseMatcherHandleEnvelopesReTriggerAndTies()
    {
        var track = new PhysicalInfluenceTrack(slotCount: 3);
        Assert.False(track.HasActiveWeights);

        track.Trigger(slot: 1, peakWeight: 0.8f, attackSeconds: 0.1f, holdSeconds: 0.2f, releaseSeconds: 0.2f);
        track.Step(0.05f);
        Assert.InRange(track.Weights[1], 0.35f, 0.45f);
        track.Step(0.10f); // crosses into hold
        Assert.Equal(0.8f, track.Weights[1], precision: 3);
        track.Step(0.25f); // halfway through release
        Assert.InRange(track.Weights[1], 0.35f, 0.45f);

        // Re-trigger during release starts smoothly from current weight without snapping to 0!
        var weightBeforeRetrigger = track.Weights[1];
        track.Trigger(slot: 1, peakWeight: 1f, attackSeconds: 0.1f, holdSeconds: 0f, releaseSeconds: 0.1f);
        Assert.Equal(weightBeforeRetrigger, track.Weights[1], precision: 4);

        // Large step finishes all phases cleanly to 0.
        track.Step(5f);
        Assert.Equal(0f, track.Weights[1]);
        Assert.False(track.HasActiveWeights);

        // PoseMatcher: identical, flipped-sign quaternion, masked comparison, deterministic lowest-index tie.
        var skeleton = CreateBranchedSkeleton();
        var query = skeleton.RestPose.ToArray();
        query[3] = query[3] with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.8f) };

        var cand0 = skeleton.RestPose.ToArray();
        var cand1 = query.ToArray();
        cand1[3] = cand1[3] with { Rotation = -cand1[3].Rotation }; // exact same rotation, negated quaternion!
        var cand2 = cand1.ToArray(); // tie with cand1!

        var packed = new JointTransform[skeleton.JointCount * 3];
        cand0.CopyTo(packed, 0);
        cand1.CopyTo(packed, skeleton.JointCount);
        cand2.CopyTo(packed, skeleton.JointCount * 2);

        Assert.True(PoseMatcher.TryFindBestCandidate(skeleton, query, packed, 3, out var bestIdx, out var bestDist));
        Assert.Equal(1, bestIdx); // lowest index wins tie between 1 and 2
        Assert.True(bestDist < 1e-4f);
    }

    [Fact]
    public void RigPoolAndRecoveryCoordinatorEnforceResetSpaceValidationAndCancellation()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(40f, 1f, 40f), new Vector3(0f, -0.5f, 0f));
        // Low ceiling at X = 6 to test blocked recovery rejection.
        world.AddStaticBox(new Vector3(3f, 0.5f, 3f), new Vector3(6f, 1.3f, 0f));

        var def = new ArticulatedRigDefinition(
            [ArticulatedBodyDescriptor.Box(new Vector3(0.4f, 0.3f, 0.3f), 10f, Vector3.Zero)],
            []);
        using var pool = new ArticulatedRigPool(world, def, capacity: 2, baseCollisionGroupId: 200);

        var statesA = new PhysicsBodyState[] { new(new Vector3(0f, 0.3f, 0f), Quaternion.Identity, new Vector3(5f, 0f, 0f), Vector3.Zero) };
        var statesB = new PhysicsBodyState[] { new(new Vector3(6f, 0.3f, 0f), Quaternion.Identity, Vector3.Zero, Vector3.Zero) };
        var statesC = new PhysicsBodyState[] { new(new Vector3(-3f, 0.3f, 0f), Quaternion.Identity, Vector3.Zero, Vector3.Zero) };

        Assert.True(pool.TryAcquire(ownerId: 1, statesA, def.AllBodiesMask, false, false, out var rig1));
        Assert.True(pool.TryAcquire(ownerId: 2, statesB, def.AllBodiesMask, false, false, out var rig2));
        Assert.Equal(2, pool.ActiveCount);

        Assert.Throws<ArgumentException>(() => pool.TryAcquire(3, [], def.AllBodiesMask, false, true, out _));
        Assert.True(pool.TryGetRig(1, out var retained));
        Assert.Same(rig1, retained);
        Assert.True(retained!.IsActive);

        // Pool saturated with allowEvictOldest=false -> returns false, no mutation.
        Assert.False(pool.TryAcquire(ownerId: 3, statesC, def.AllBodiesMask, false, allowEvictOldest: false, out _));
        Assert.True(pool.TryGetRig(1, out _));

        // Eviction reuses oldest slot (owner 1) with full reset (zero velocity inherited from owner 1!).
        Assert.True(pool.TryAcquire(ownerId: 3, statesC, def.AllBodiesMask, false, allowEvictOldest: true, out var rig3));
        Assert.False(pool.TryGetRig(1, out _));
        Assert.Equal(Vector3.Zero, rig3!.GetBodyState(0).LinearVelocity);

        // Recovery coordinator: test proxy disable, blocked space rejection, valid commit, and mid-recovery cancel.
        var ccSettings = new CharacterControllerSettings { Radius = 0.35f, Height = 1.8f, EnableCharacterContacts = true };
        using var controller = new CharacterController(world, ccSettings, new Vector3(6f, 0f, 0f));
        var coordinator = new PhysicalRecoveryCoordinator();

        coordinator.EnterPhysicalControl(controller);
        Assert.Equal(PhysicalRecoveryPhase.Physical, coordinator.Phase);

        // Under low ceiling (rig2 at X=6): recovery MUST fail and NOT move/re-enable controller.
        Assert.False(PhysicalRecoveryCoordinator.TryPrepareRecovery(
            world, rig2!, 0, Vector3.UnitZ, Vector3.UnitY, Vector3.UnitY, controller, out _));

        var offsets = new Vector3[17];
        offsets[16] = new Vector3(5f, 0f, 0f);
        Assert.True(PhysicalRecoveryCoordinator.TryPrepareRecovery(
            world, rig2!, 0, Vector3.UnitZ, Vector3.UnitY, Vector3.UnitY, controller, out var latePlan, offsets));
        Assert.Equal(16, latePlan.SelectedCandidateIndex);
        var oldPosition = controller.State.Position;
        world.AddStaticBox(Vector3.One, latePlan.ResolvedFeetPosition + Vector3.UnitY);
        Assert.False(coordinator.TryCommitRecoveryStart(controller, in latePlan, 0.3f));
        Assert.Equal(oldPosition, controller.State.Position);
        Assert.Equal(PhysicalRecoveryPhase.Physical, coordinator.Phase);

        // Open ground (rig3 at X=-3): recovery succeeds!
        Assert.True(PhysicalRecoveryCoordinator.TryPrepareRecovery(
            world, rig3, 0, Vector3.UnitZ, Vector3.UnitY, Vector3.UnitY, controller, out var plan));
        Assert.True(coordinator.TryCommitRecoveryStart(controller, in plan, blendDurationSeconds: 0.3f));
        Assert.Equal(PhysicalRecoveryPhase.RecoveringToAnimation, coordinator.Phase);
        Assert.True(Vector3.Distance(controller.State.Position, plan.ResolvedFeetPosition) < 1e-3f);

        // Mid-recovery cancellation cleanly returns to physical control.
        Assert.False(coordinator.StepRecovery(0.1f));
        coordinator.CancelRecoveryToPhysics(controller);
        Assert.Equal(PhysicalRecoveryPhase.Physical, coordinator.Phase);

        // ReleaseAll parks all rigs so zero bodies remain in PhysicsWorld.
        pool.ReleaseAll();
        Assert.Equal(0, pool.ActiveCount);
        Assert.False(world.Raycast(new Vector3(-3f, 2f, 0f), -Vector3.UnitY, 4f, CollisionLayer.Ragdoll, out _));
    }

    [Fact]
    public void EndToEndCombatHitscanToPartialPhysicalReactionAndRecovery()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(40f, 1f, 40f), new Vector3(0f, -0.5f, 0f));
        // Partial cover obstacle off to the side that should not block the clean shot.
        world.AddStaticBox(new Vector3(1f, 2f, 1f), new Vector3(-3f, 1f, -2f));

        var skeleton = CreateBranchedSkeleton();
        var binder = new RagdollPoseBinder(skeleton, [0, 2, 3, 4]);
        var rigDef = new ArticulatedRigDefinition(
            [
                ArticulatedBodyDescriptor.Box(new Vector3(0.3f, 0.3f, 0.25f), 12f, new Vector3(0f, 0.8f, 0f)),
                ArticulatedBodyDescriptor.Box(new Vector3(0.32f, 0.3f, 0.25f), 14f, new Vector3(0f, 1.4f, 0f)),
                ArticulatedBodyDescriptor.Capsule(0.06f, 0.24f, 2.5f, new Vector3(0.3f, 1.4f, 0f)),
                ArticulatedBodyDescriptor.Capsule(0.06f, 0.24f, 2.5f, new Vector3(-0.3f, 1.4f, 0f))
            ],
            [
                ArticulatedJointDescriptor.BallSocket(0, 1, new Vector3(0f, 0.3f, 0f), new Vector3(0f, -0.3f, 0f)),
                ArticulatedJointDescriptor.BallSocket(1, 2, new Vector3(0.18f, 0f, 0f), new Vector3(-0.12f, 0f, 0f)),
                ArticulatedJointDescriptor.BallSocket(1, 3, new Vector3(-0.18f, 0f, 0f), new Vector3(0.12f, 0f, 0f))
            ]);

        var ccSettings = new CharacterControllerSettings { Radius = 0.35f, Height = 1.8f, EnableCharacterContacts = true };
        using var targetController = new CharacterController(world, ccSettings, new Vector3(0f, 0f, -5f));

        // 1. Skeletal hitboxes bound to the skeleton (including unmapped tipA joint 5!).
        const int RegionLimbA = 101;
        var hitboxes = new SkeletalHitboxSet(targetId: 77,
        [
            SkeletalHitVolumeDescriptor.Sphere(1, jointIndex: 2, regionId: 100, Vector3.Zero, 0.25f),
            SkeletalHitVolumeDescriptor.Sphere(2, jointIndex: 5, regionId: RegionLimbA, Vector3.Zero, 0.2f, priority: 2)
        ]) { MovementProxy = targetController };

        var localPose = skeleton.RestPose.ToArray();
        var model = new Matrix4x4[skeleton.JointCount];
        var bodyToJoint = new Matrix4x4[4];
        Span<Vector3> zeroOffsets = [Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero];
        Span<Quaternion> idRots = [Quaternion.Identity, Quaternion.Identity, Quaternion.Identity, Quaternion.Identity];
        binder.CalibrateBodyFramesFromLocalOffsets(zeroOffsets, idRots, bodyToJoint);

        var actorWorld = Matrix4x4.CreateTranslation(targetController.State.Position);
        SkeletonPose.ComputeModelTransforms(skeleton, localPose, model);
        hitboxes.UpdateFromModelTransforms(model, in actorWorld);

        // 2. Fire localized hitscan at tipA (world position (0.55, 1.4, -5.0)).
        var shot = Hitscan.TraceLocalized(
            world,
            muzzle: new Vector3(0.55f, 1.4f, 0f),
            direction: -Vector3.UnitZ,
            fallbackDirection: -Vector3.UnitZ,
            range: 20f,
            worldOccluderMask: CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic,
            shooter: null,
            targets: [hitboxes],
            excludedTargetId: -1);

        Assert.Equal(LocalizedHitKind.SkeletalVolume, shot.Kind);
        Assert.Equal(RegionLimbA, shot.SkeletalHit.RegionId);
        Assert.Equal(5, shot.SkeletalHit.JointIndex);

        // 3. Resolve struck unmapped joint (5) -> nearest physical body slot (2 = limbA).
        Assert.True(binder.TryResolveNearestBodySlot(skeleton, shot.SkeletalHit.JointIndex, out var struckBodySlot, out var hops));
        Assert.Equal(2, struckBodySlot);
        Assert.Equal(1, hops);

        // 4. Initialize partial active ragdoll at animated pose: only struck limbA (body 2) is dynamic!
        var worldBodies = new RagdollWorldPose[4];
        binder.ReadWorldBodyPoses(model, actorWorld, bodyToJoint, worldBodies);
        var initialStates = new PhysicsBodyState[4];
        for (var i = 0; i < 4; i++)
            initialStates[i] = new PhysicsBodyState(worldBodies[i].Position, worldBodies[i].Orientation, Vector3.Zero, Vector3.Zero);

        using var rig = new ArticulatedBodyRig(world, rigDef, collisionGroupId: 300);
        var influence = new PhysicalInfluenceTrack(4);
        var limbAMask = rigDef.GetSubtreeMask(struckBodySlot);
        rig.Activate(initialStates, dynamicBodyMask: limbAMask, enableActiveDrive: true);

        var targetRots = new Quaternion[] { Quaternion.Identity, Quaternion.Identity, Quaternion.Identity, Quaternion.Identity };
        rig.SetTargetPose(targetRots, PhysicalDriveSettings.DefaultActive);

        // 5. Apply localized consumer-defined impulse at exact hit point.
        Assert.True(rig.TryApplyImpulseAtPoint(struckBodySlot, shot.Direction * 15f, shot.SkeletalHit.Position));
        influence.Trigger(struckBodySlot, peakWeight: 1f, attackSeconds: 0.02f, holdSeconds: 0.15f, releaseSeconds: 0.2f);

        // 6. Advance physics and blend physical pose with animated pose.
        const float dt = 1f / 60f;
        var liveStates = new PhysicsBodyState[4];
        var liveWorldBodies = new RagdollWorldPose[4];
        var blendedModel = new Matrix4x4[skeleton.JointCount];
        var maxDeflection = 0f;

        for (var step = 0; step < 30; step++)
        {
            rig.DriveKinematicBodies(initialStates, dt);
            world.Step(dt);
            influence.Step(dt);

            rig.ReadBodyStates(liveStates);
            for (var i = 0; i < 4; i++)
                liveWorldBodies[i] = new RagdollWorldPose(liveStates[i].Position, liveStates[i].Orientation);

            model.CopyTo(blendedModel);
            binder.BlendWorldBodyPoses(skeleton, localPose, blendedModel, actorWorld, bodyToJoint, liveWorldBodies,
                globalWeight: 1f, perBodyWeights: influence.Weights, affectRootJoints: false);

            var deflection = Vector3.Distance(blendedModel[3].Translation, model[3].Translation);
            if (deflection > maxDeflection)
                maxDeflection = deflection;

            // Unaffected limbB (joint 4) must remain completely animated!
            Assert.True(Vector3.Distance(blendedModel[4].Translation, model[4].Translation) < 1e-4f);
        }

        Assert.True(maxDeflection > 0.05f, $"Expected localized limb reaction, got maxDeflection={maxDeflection}");

        // 7. Complete release fade back to animated pose and release rig cleanly.
        influence.Step(1f);
        Assert.False(influence.HasActiveWeights);
        rig.Deactivate();
        Assert.False(rig.IsActive);
    }
}

[Collection(typeof(PhysicalAnimationPlatformAllocations))]
public sealed class PhysicalAnimationPlatformAllocationTests
{
    [Fact]
    public void AnimationAndRecoverySteadyStatePathsAllocateZeroManagedBytes()
    {
        string[] names = ["root", "mid", "tip"];
        int[] parents = [-1, 0, 1];
        JointTransform[] rest =
        [
            new(Vector3.Zero, Quaternion.Identity, Vector3.One),
            new(new Vector3(0f, 0.5f, 0f), Quaternion.Identity, Vector3.One),
            new(new Vector3(0f, 0.5f, 0f), Quaternion.Identity, Vector3.One)
        ];
        Matrix4x4[] invBind = [Matrix4x4.Identity, Matrix4x4.Identity, Matrix4x4.Identity];
        var skeleton = new Skeleton(names, parents, rest, invBind);

        var binder = new RagdollPoseBinder(skeleton, [0, 1]);
        var estimator = new PoseVelocityEstimator(2);
        var track = new PhysicalInfluenceTrack(2);

        var localPose = skeleton.RestPose.ToArray();
        var model = new Matrix4x4[3];
        var extractedLocal = new JointTransform[3];
        var bodyToJoint = new Matrix4x4[2];
        var restScratch = new Matrix4x4[3];
        var restBodies = new Matrix4x4[] { Matrix4x4.Identity, Matrix4x4.CreateTranslation(0f, 0.5f, 0f) };
        var worldBodies = new RagdollWorldPose[2];
        var packedCandidates = new JointTransform[6];
        rest.CopyTo(packedCandidates, 0);
        rest.CopyTo(packedCandidates, 3);

        binder.CalibrateBodyFrames(skeleton, restBodies, restScratch, bodyToJoint);
        SkeletonPose.ComputeModelTransforms(skeleton, localPose, model);
        binder.ReadWorldBodyPoses(model, Matrix4x4.Identity, bodyToJoint, worldBodies);
        estimator.Observe(worldBodies, 1f / 60f);
        track.Trigger(1, 1f, 0.05f, 0.1f, 0.1f);

        // Warm up exact measured path.
        for (var i = 0; i < 16; i++)
        {
            _ = binder.TryResolveNearestBodySlot(skeleton, 2, out _, out _);
            binder.ReadWorldBodyPoses(model, Matrix4x4.Identity, bodyToJoint, worldBodies);
            estimator.Observe(worldBodies, 1f / 60f);
            track.Step(1f / 60f);
            binder.BlendWorldBodyPoses(skeleton, localPose, model, Matrix4x4.Identity, bodyToJoint, worldBodies, 1f, track.Weights);
            RagdollPoseBinder.ExtractLocalPoseFromModelTransforms(skeleton, model, extractedLocal);
            _ = PoseMatcher.TryFindBestCandidate(skeleton, localPose, packedCandidates, 2, out _, out _);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 64; i++)
        {
            _ = binder.TryResolveNearestBodySlot(skeleton, 2, out _, out _);
            binder.ReadWorldBodyPoses(model, Matrix4x4.Identity, bodyToJoint, worldBodies);
            estimator.Observe(worldBodies, 1f / 60f);
            track.Step(1f / 60f);
            binder.BlendWorldBodyPoses(skeleton, localPose, model, Matrix4x4.Identity, bodyToJoint, worldBodies, 1f, track.Weights);
            RagdollPoseBinder.ExtractLocalPoseFromModelTransforms(skeleton, model, extractedLocal);
            _ = PoseMatcher.TryFindBestCandidate(skeleton, localPose, packedCandidates, 2, out _, out _);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void FootIkSolverTiltsFootTowardSlopeNormalAndLeavesFlatGroundUnchanged()
    {
        string[] names = ["Hips", "Thigh", "Shin", "Foot"];
        int[] parents = [-1, 0, 1, 2];
        JointTransform[] rest =
        [
            new(new Vector3(0f, 1.0f, 0f), Quaternion.Identity, Vector3.One),
            new(new Vector3(0f, -0.1f, 0f), Quaternion.Identity, Vector3.One),
            new(new Vector3(0f, -0.45f, 0f), Quaternion.Identity, Vector3.One),
            new(new Vector3(0f, -0.45f, 0f), Quaternion.Identity, Vector3.One)
        ];
        Matrix4x4[] invBind = [Matrix4x4.Identity, Matrix4x4.Identity, Matrix4x4.Identity, Matrix4x4.Identity];
        var skeleton = new Skeleton(names, parents, rest, invBind);
        var leg = new FootIkChain(1, 2, 3, new Vector3(0f, 0f, 0.5f));

        var zeroPose = skeleton.RestPose.ToArray();
        var zeroModel = new Matrix4x4[4];
        var zeroTarget = new FootIkGroundTarget(true, 0f, Vector3.Zero, FootSoleHeightOffset: 0.08f, Weight: 1f);
        FootIkSolver.SolveBiped(skeleton, zeroPose, zeroModel, 0, in leg, in zeroTarget, in leg, default);

        var flatPose = skeleton.RestPose.ToArray();
        var flatModel = new Matrix4x4[4];
        var flatTarget = new FootIkGroundTarget(true, 0f, Vector3.UnitY, FootSoleHeightOffset: 0.08f, Weight: 1f);
        FootIkSolver.SolveBiped(skeleton, flatPose, flatModel, 0, in leg, in flatTarget, in leg, default);
        var flatFootUp = Vector3.TransformNormal(Vector3.UnitY, flatModel[3]);

        var slopedNormal = Vector3.Normalize(new Vector3(0f, MathF.Cos(0.35f), MathF.Sin(0.35f)));
        var slopePose = skeleton.RestPose.ToArray();
        var slopeModel = new Matrix4x4[4];
        var slopeTarget = new FootIkGroundTarget(true, 0f, slopedNormal, FootSoleHeightOffset: 0.08f, Weight: 1f);
        FootIkSolver.SolveBiped(skeleton, slopePose, slopeModel, 0, in leg, in slopeTarget, in leg, default);
        var slopeFootUp = Vector3.TransformNormal(Vector3.UnitY, slopeModel[3]);

        Assert.Equal(zeroPose[3].Rotation, flatPose[3].Rotation);
        Assert.True(slopeFootUp.Z > flatFootUp.Z + 0.15f, $"Expected foot up vector to tilt toward slope normal, flat={flatFootUp}, slope={slopeFootUp}.");
    }

    [Fact]
    public void PoseInertializerDecaysScaleDiscontinuityWithZeroSteadyAllocations()
    {
        var inertializer = new PoseInertializer(1);
        JointTransform[] source = [new(Vector3.Zero, Quaternion.Identity, new Vector3(2f, 0.5f, 1.5f))];
        JointTransform[] prevSource = [new(Vector3.Zero, Quaternion.Identity, new Vector3(1.9f, 0.55f, 1.45f))];
        JointTransform[] target = [new(Vector3.Zero, Quaternion.Identity, Vector3.One)];
        JointTransform[] pose = [target[0]];

        inertializer.Begin(source, prevSource, target, target, stepSeconds: 1f / 60f, durationSeconds: 0.25f);
        inertializer.Apply(pose, 0f);
        Assert.InRange(pose[0].Scale.X, 1.999f, 2.001f);
        Assert.InRange(pose[0].Scale.Y, 0.499f, 0.501f);

        pose[0] = target[0];
        inertializer.Apply(pose, 0.1f);
        Assert.Equal(1f + PoseInertializer.Decay(1f, 6f, 0.1f, 0.25f), pose[0].Scale.X, 4);
        Assert.Equal(1f + PoseInertializer.Decay(-0.5f, -3f, 0.1f, 0.25f), pose[0].Scale.Y, 4);
        Assert.Equal(1f + PoseInertializer.Decay(0.5f, 3f, 0.1f, 0.25f), pose[0].Scale.Z, 4);

        pose[0] = target[0];
        inertializer.Apply(pose, 0.2f);
        Assert.False(inertializer.IsActive);
        Assert.Equal(Vector3.One, pose[0].Scale);

        // Rest-velocity overload decays monotonically toward target scale.
        inertializer.Begin(source, target, 0.25f);
        pose[0] = target[0];
        inertializer.Apply(pose, 0.1f);
        Assert.InRange(pose[0].Scale.X, 1.05f, 1.95f);
        Assert.InRange(pose[0].Scale.Y, 0.55f, 0.95f);

        // Zero allocations during Apply.
        inertializer.Begin(source, target, 0.5f);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 64; i++)
        {
            pose[0] = target[0];
            inertializer.Apply(pose, 0.005f);
        }
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
