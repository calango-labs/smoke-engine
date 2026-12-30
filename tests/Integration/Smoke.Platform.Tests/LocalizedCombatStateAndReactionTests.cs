using Smoke.Animation;
using Smoke.Characters;
using Smoke.Combat;
using Smoke.Core;
using Smoke.Hosting;
using Smoke.Interaction;
using Smoke.Physics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class LocalizedCombatStateAndReactionTests
{
    private const int RegionA = 1;
    private const int RegionB = 2;

    [Fact]
    public void LoopingMarkersFollowClockAcrossWholeAndPartialCycles()
    {
        var sync = new InteractionSyncCoordinator(loop: true);
        sync.AddParticipant(new SyncParticipantConfig(1, 1f, 0.5f));
        sync.Start();
        ReadOnlySpan<float> markers = [0f, 0.5f, 1f];
        Span<SyncMarkerEvent> events = stackalloc SyncMarkerEvent[8];
        Assert.Equal(6, sync.StepWithMarkers(2f, markers, events));
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(i / 3, events[i].CycleIndex);
            Assert.Equal(i % 3, events[i].MarkerIndex);
        }
        Assert.Equal(1, sync.StepWithMarkers(0.25f, markers, events));
        Assert.Equal(2, events[0].CycleIndex);
        Assert.Equal(3, sync.StepWithMarkers(1f, markers, events));
        Assert.Equal(3, events[2].CycleIndex);
        Assert.Equal(0, events[2].MarkerIndex);
    }

    [Fact]
    public void PostureRecoversOnlyForTimeBeyondDelay()
    {
        var singleStep = new PostureMeter(100f, 500_000, 40f);
        singleStep.ApplyImpact(50f, -Vector3.UnitZ, Vector3.UnitZ, new SimulationTime(0));
        singleStep.StepRecovery(750_000, new SimulationTime(750_000));
        Assert.Equal(40f, singleStep.CurrentBuildup, precision: 4);

        // Subdivision independence: 3 steps of 0.25s produce identical remaining buildup.
        var multiStep = new PostureMeter(100f, 500_000, 40f);
        multiStep.ApplyImpact(50f, -Vector3.UnitZ, Vector3.UnitZ, new SimulationTime(0));
        multiStep.StepRecovery(250_000, new SimulationTime(250_000));
        multiStep.StepRecovery(250_000, new SimulationTime(500_000));
        multiStep.StepRecovery(250_000, new SimulationTime(750_000));
        Assert.Equal(singleStep.CurrentBuildup, multiStep.CurrentBuildup, precision: 4);

        // Regressive timestamp does not recover.
        var regressive = new PostureMeter(100f, 500_000, 40f);
        regressive.ApplyImpact(50f, -Vector3.UnitZ, Vector3.UnitZ, new SimulationTime(1_000_000));
        regressive.StepRecovery(500_000, new SimulationTime(500_000));
        Assert.Equal(50f, regressive.CurrentBuildup);
    }

    [Fact]
    public void MotionWarperAlignmentLimitsRejectNonFiniteInputs()
    {
        var validTarget = new MotionWarpTarget(Vector3.Zero, 0f);
        Assert.False(MotionWarper.IsWithinAlignmentLimits(new Vector3(float.NaN, 0f, 0f), 0f, in validTarget, 5f, 1f));
        Assert.False(MotionWarper.IsWithinAlignmentLimits(Vector3.Zero, float.NaN, in validTarget, 5f, 1f));
        Assert.False(MotionWarper.IsWithinAlignmentLimits(Vector3.Zero, float.PositiveInfinity, in validTarget, 5f, 1f));

        var nanTarget = new MotionWarpTarget(new Vector3(float.NaN, 0f, 0f), float.NaN);
        Assert.False(MotionWarper.IsWithinAlignmentLimits(Vector3.Zero, 0f, in nanTarget, 5f, 1f));
    }

    [Fact]
    public void SyncCoordinatorStepWithMarkersHandlesEmptyBufferAndHugeDeltaWithNoValidMarkers()
    {
        var sync = new InteractionSyncCoordinator(loop: true);
        sync.AddParticipant(new SyncParticipantConfig(1, 1f, 0.5f));
        sync.Start();

        // Huge delta with only invalid/out-of-range markers terminates immediately in O(1).
        ReadOnlySpan<float> invalidMarkers = [float.NaN, -0.5f, 1.5f];
        Span<SyncMarkerEvent> events = stackalloc SyncMarkerEvent[4];
        Assert.Equal(0, sync.StepWithMarkers(1_000_000f, invalidMarkers, events));
        Assert.Equal(1_000_000, sync.CycleIndex);

        // Empty output buffer still advances the clock cleanly.
        ReadOnlySpan<float> validMarkers = [0.5f];
        Assert.Equal(0, sync.StepWithMarkers(0.6f, validMarkers, Span<SyncMarkerEvent>.Empty));
        Assert.InRange(sync.Phase, 0.59f, 0.61f);
    }

    [Fact]
    public void RegionIntegritySetTracksThresholdsDepletionRecoveryAndIndependence()
    {
        var set = new RegionIntegritySet(
        [
            new RegionIntegritySpec(RegionA, MaxIntegrity: 100f, Threshold: 40f, RecoveryRatePerSecond: 20f, RecoveryDelaySeconds: 0.5f),
            new RegionIntegritySpec(RegionB, MaxIntegrity: 50f, Threshold: 0f)
        ]);

        // Impact below threshold does not cross threshold.
        Assert.True(set.TryApplyImpact(RegionA, 30f, out var d1));
        Assert.Equal(100f, d1.PreviousValue);
        Assert.Equal(70f, d1.CurrentValue);
        Assert.Equal(30f, d1.AppliedAmount);
        Assert.False(d1.CrossedThreshold);
        Assert.False(d1.BecameDepleted);

        // Exact threshold crossing fires CrossedThreshold once.
        Assert.True(set.TryApplyImpact(RegionA, 30f, out var d2));
        Assert.Equal(40f, d2.CurrentValue);
        Assert.True(d2.CrossedThreshold);
        Assert.False(d2.BecameDepleted);

        // Further impact below threshold does NOT fire CrossedThreshold again; depletes cleanly.
        Assert.True(set.TryApplyImpact(RegionA, 60f, out var d3));
        Assert.Equal(0f, d3.CurrentValue);
        Assert.Equal(40f, d3.AppliedAmount);
        Assert.False(d3.CrossedThreshold);
        Assert.True(d3.BecameDepleted);
        Assert.True(d3.IsDepleted);

        // Repeated impact on depleted region applies 0 and does not fire BecameDepleted again.
        Assert.True(set.TryApplyImpact(RegionA, 10f, out var d4));
        Assert.Equal(0f, d4.AppliedAmount);
        Assert.False(d4.BecameDepleted);

        // RegionB remains completely unaffected.
        Assert.True(set.TryGetIntegrity(RegionB, out var bCur, out var bMax));
        Assert.Equal(50f, bCur);
        Assert.Equal(50f, bMax);

        // Passive recovery respects delay (0.5s), then recovers at 20/s -> after 3.0s total (2.5s active), recovers 50.
        set.StepRecovery(0.4f);
        Assert.True(set.TryGetIntegrity(RegionA, out var stillZero, out _));
        Assert.Equal(0f, stillZero);

        set.StepRecovery(2.6f); // 0.1s finishes delay + 2.5s * 20/s = 50 (above threshold 40!)
        Assert.True(set.TryGetIntegrity(RegionA, out var recovered, out _));
        Assert.Equal(50f, recovered, precision: 3);

        // Invalid inputs and disabled regions rejected.
        Assert.False(set.TryApplyImpact(RegionA, -5f, out _));
        Assert.False(set.TryApplyImpact(RegionA, float.NaN, out _));
        Assert.True(set.SetEnabled(RegionB, false));
        Assert.False(set.TryApplyImpact(RegionB, 10f, out _));

        set.ResetAll();
        Assert.True(set.TryGetIntegrity(RegionA, out var resetA, out _));
        Assert.Equal(100f, resetA);
    }

    [Fact]
    public void PostureMeterVulnerabilityWindowPreventsDuplicateBreaksAndResetsCleanly()
    {
        var meter = new PostureMeter(
            threshold: 100f,
            recoveryDelayMicroseconds: 500_000,
            recoveryPerSecond: 40f,
            vulnerabilityDurationMicroseconds: 1_000_000);

        // Exact threshold break opens 1s vulnerability window.
        var r1 = meter.ApplyImpact(100f, -Vector3.UnitZ, Vector3.UnitZ, new SimulationTime(0));
        Assert.True(r1.PostureBroken);
        Assert.True(meter.IsVulnerable);
        Assert.Equal(1_000_000, meter.VulnerabilityRemainingMicroseconds);

        // Repeated heavy impact during vulnerability window does NOT fire a duplicate break.
        var r2 = meter.ApplyImpact(150f, -Vector3.UnitZ, Vector3.UnitZ, new SimulationTime(200_000));
        Assert.False(r2.PostureBroken);
        Assert.True(meter.IsVulnerable);

        // Zero delta does nothing; 1s step closes vulnerability window.
        meter.StepRecovery(0, new SimulationTime(200_000));
        Assert.True(meter.IsVulnerable);
        meter.StepRecovery(1_000_000, new SimulationTime(1_200_000));
        Assert.False(meter.IsVulnerable);

        // Partial buildup followed by Reset clears state cleanly.
        meter.ApplyImpact(50f, -Vector3.UnitZ, Vector3.UnitZ, new SimulationTime(1_300_000));
        Assert.Equal(50f, meter.CurrentBuildup);
        meter.Reset();
        Assert.Equal(0f, meter.CurrentBuildup);
        Assert.False(meter.IsVulnerable);
    }

    [Fact]
    public void LocalizedPoseReactionPreservesRootAndUnaffectedJointsAndReturnsSmoothly()
    {
        string[] names = ["root", "spine", "arm", "other_arm"];
        int[] parents = [-1, 0, 1, 1];
        JointTransform[] rest =
        [
            new(new Vector3(1f, 0f, 2f), Quaternion.Identity, Vector3.One),
            new(new Vector3(0f, 1f, 0f), Quaternion.Identity, Vector3.One),
            new(new Vector3(0.5f, 0.2f, 0f), Quaternion.Identity, Vector3.One),
            new(new Vector3(-0.5f, 0.2f, 0f), Quaternion.Identity, Vector3.One)
        ];
        Matrix4x4[] invBind = [Matrix4x4.Identity, Matrix4x4.Identity, Matrix4x4.Identity, Matrix4x4.Identity];
        var skeleton = new Skeleton(names, parents, rest, invBind);

        var pose = new JointTransform[skeleton.JointCount];
        var model = new Matrix4x4[skeleton.JointCount];
        var reaction = new LocalizedPoseReaction(maxConcurrentReactions: 2);

        // Weight 0 / inactive leaves pose bit-identical.
        SkeletonPose.CopyRestPose(skeleton, pose);
        Assert.False(reaction.Trigger(new LocalizedPoseReactionSpec(
            PrimaryJoint: 2, ModelRotationAxis: Vector3.UnitX, PeakAngleRadians: 0.5f,
            AttackSeconds: 0.1f, ReleaseSeconds: 0.2f, Weight: 0f)));
        reaction.Apply(skeleton, pose, model, preserveRootJoints: true);
        Assert.Equal(rest, pose);

        // Trigger reaction on arm (joint 2) with AncestorDepth = 1 (propagates to spine, NOT root, NOT other_arm).
        Assert.True(reaction.Trigger(new LocalizedPoseReactionSpec(
            PrimaryJoint: 2, ModelRotationAxis: Vector3.UnitX, PeakAngleRadians: 0.6f,
            AttackSeconds: 0.1f, ReleaseSeconds: 0.2f, Weight: 1f, AncestorDepth: 2, AncestorFalloff: 0.5f)));

        reaction.Step(0.1f); // At peak envelope (1.0).
        SkeletonPose.CopyRestPose(skeleton, pose);
        reaction.Apply(skeleton, pose, model, preserveRootJoints: true);

        // Root joint preserved (root motion intact) and other_arm untouched.
        Assert.Equal(rest[0], pose[0]);
        Assert.Equal(rest[3], pose[3]);
        // Spine and arm rotated cleanly with valid unit quaternions.
        Assert.NotEqual(rest[1].Rotation, pose[1].Rotation);
        Assert.NotEqual(rest[2].Rotation, pose[2].Rotation);
        for (var j = 0; j < pose.Length; j++)
            Assert.InRange(pose[j].Rotation.Length(), 0.999f, 1.001f);

        // Advance past release duration -> returns cleanly to rest pose.
        reaction.Step(0.25f);
        Assert.Equal(0, reaction.ActiveCount);
        SkeletonPose.CopyRestPose(skeleton, pose);
        reaction.Apply(skeleton, pose, model, preserveRootJoints: true);
        Assert.Equal(rest, pose);

        // Zero allocations after warmup.
        reaction.Trigger(new LocalizedPoseReactionSpec(2, Vector3.UnitX, 0.4f, 0.05f, 0.2f));
        reaction.Step(0.05f);
        for (var i = 0; i < 1000; i++)
        {
            SkeletonPose.CopyRestPose(skeleton, pose);
            reaction.Apply(skeleton, pose, model, preserveRootJoints: true);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            SkeletonPose.CopyRestPose(skeleton, pose);
            reaction.Apply(skeleton, pose, model, preserveRootJoints: true);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void VerticalHeadlessCombatScenarioComposesAllSubsystemsCleanly()
    {
        // 1. Create synthetic skeleton & evaluate pose.
        string[] names = ["root", "torso", "head"];
        int[] parents = [-1, 0, 1];
        JointTransform[] rest =
        [
            new(Vector3.Zero, Quaternion.Identity, Vector3.One),
            new(new Vector3(0f, 1.0f, 0f), Quaternion.Identity, Vector3.One),
            new(new Vector3(0f, 0.6f, 0f), Quaternion.Identity, Vector3.One)
        ];
        Matrix4x4[] invBind = [Matrix4x4.Identity, Matrix4x4.Identity, Matrix4x4.Identity];
        var skeleton = new Skeleton(names, parents, rest, invBind);

        Span<JointTransform> localPose = stackalloc JointTransform[3];
        Span<Matrix4x4> model = stackalloc Matrix4x4[3];
        SkeletonPose.CopyRestPose(skeleton, localPose);
        SkeletonPose.ComputeModelTransforms(skeleton, localPose, model);

        // 2. Bind consumer-defined regions to joints and place target at z = -8.
        const int regionTorso = 1;
        const int regionHead = 2;
        var hitboxes = new SkeletalHitboxSet(targetId: 500,
        [
            SkeletalHitVolumeDescriptor.Capsule(1, 1, regionTorso, Vector3.Zero, Quaternion.Identity, 0.3f, 0.3f),
            SkeletalHitVolumeDescriptor.Sphere(2, 2, regionHead, Vector3.Zero, 0.22f, priority: 2)
        ]);
        var targetWorld = Matrix4x4.CreateTranslation(new Vector3(0f, 0f, -8f));
        hitboxes.UpdateFromModelTransforms(model, in targetWorld);

        // 3. Real PhysicsWorld with a low cover obstacle that does NOT block the head shot.
        using var physics = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        physics.AddStaticBox(new Vector3(4f, 0.8f, 0.5f), new Vector3(0f, 0.4f, -4f), Quaternion.Identity);

        // 4. Resolve third-person crosshair convergence and trace localized shot.
        var cameraEye = new Vector3(0.4f, 1.6f, 2f);
        var aimTarget = new Vector3(0f, 1.6f, -8f);
        var cameraForward = Vector3.Normalize(aimTarget - cameraEye);
        var muzzle = new Vector3(0.25f, 1.55f, 0f);
        var worldMask = CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic;

        var converged = ThirdPersonAim.ConvergeOnCrosshair(cameraEye, cameraForward, muzzle, 30f, physics, null, worldMask, 0.5f);
        SkeletalHitboxSet[] targetSets = [hitboxes];
        var shot = Hitscan.TraceLocalized(physics, muzzle, converged.Direction, cameraForward, 30f, worldMask, null, targetSets);

        Assert.Equal(LocalizedHitKind.SkeletalVolume, shot.Kind);
        Assert.Equal(500, shot.SkeletalHit.TargetId);
        Assert.Equal(regionHead, shot.SkeletalHit.RegionId);

        // 5. Apply test-defined game rule: head hit applies 60 integrity loss + 100 posture impulse + 40 global health damage.
        var regions = new RegionIntegritySet(
        [
            new RegionIntegritySpec(regionTorso, 100f),
            new RegionIntegritySpec(regionHead, 60f, Threshold: 20f)
        ]);
        var globalHealth = 100f;
        var posture = new PostureMeter(threshold: 100f, recoveryDelayMicroseconds: 500_000, recoveryPerSecond: 20f, vulnerabilityDurationMicroseconds: 2_000_000);
        var poseReaction = new LocalizedPoseReaction();
        var opportunities = new ActivityOpportunityRegistry();
        var sync = new InteractionSyncCoordinator(InteractionClockAuthority.ExplicitDuration, canonicalContactPhase: 0.5f, explicitDurationSeconds: 1.0f);

        Assert.True(regions.TryApplyImpact(shot.SkeletalHit.RegionId, 60f, out var regionDelta));
        Assert.True(regionDelta.BecameDepleted);
        Assert.False(Vitality.ApplyDamage(ref globalHealth, 40f)); // Target still alive (60 HP).

        var now = new SimulationTime(1_000_000);
        var postureResp = posture.ApplyImpact(100f, shot.Direction, Vector3.UnitZ, now);
        Assert.True(postureResp.PostureBroken);
        Assert.True(posture.IsVulnerable);

        // Trigger localized flinch reaction on hit joint.
        Assert.True(poseReaction.Trigger(new LocalizedPoseReactionSpec(
            shot.SkeletalHit.JointIndex, Vector3.UnitX, 0.45f, 0.05f, 0.25f)));
        poseReaction.Step(0.05f);
        poseReaction.Apply(skeleton, localPose, model);
        Assert.NotEqual(rest[2].Rotation, localPose[2].Rotation);

        // 6. Posture break opens a temporary single-use contextual opportunity window.
        var oppId = opportunities.RegisterOpportunity(ActivityPose.At(new Vector3(0f, 0f, -7f)), capacity: 1, ownerTag: 500);
        Assert.True(opportunities.TrySetExpiration(oppId, new SimulationTime(now.Microseconds + 2_000_000)));
        Assert.True(opportunities.TrySetSingleUse(oppId, true));

        // 7. Reserve, start, validate relative anchor alignment, and execute synchronized interaction.
        Assert.True(opportunities.TryAcquire(oppId, agentId: 1, out var resId, out var slotPose));
        Assert.True(opportunities.TryStart(resId));

        var warpTarget = MotionWarper.ComputeRelativeAnchorTarget(new Vector3(0f, 0f, -8f), 0f, new Vector3(0f, 0f, 1f), MathF.PI);
        Assert.True(MotionWarper.IsWithinAlignmentLimits(slotPose.Position, MathF.PI, in warpTarget, maxDistanceMeters: 0.5f, maxYawRadians: 0.5f));

        sync.AddParticipant(new SyncParticipantConfig(1, 1.0f, 0.5f));
        sync.AddParticipant(new SyncParticipantConfig(500, 1.0f, 0.5f));
        sync.Start();

        Span<float> markers = [0.25f, 0.5f, 0.75f];
        Span<SyncMarkerEvent> emitted = stackalloc SyncMarkerEvent[4];
        var markerCount = sync.StepWithMarkers(0.6f, markers, emitted);
        Assert.Equal(2, markerCount); // 0.25 and 0.5 crossed in one step!
        Assert.Equal(0, emitted[0].MarkerIndex);
        Assert.Equal(1, emitted[1].MarkerIndex);

        sync.StepWithMarkers(0.5f, markers, emitted);
        Assert.Equal(InteractionSyncState.Completed, sync.State);

        // 8. Complete single-use opportunity -> auto-removed and stale handle invalidated.
        Assert.True(opportunities.TryComplete(resId));
        Assert.False(opportunities.IsValid(oppId));
        Assert.Equal(0, opportunities.OpportunityCount);
        Assert.Equal(0, opportunities.OccupiedSlotCount);

        // 9. Verify disabled-feature path: empty GameHost initializes and steps with zero combat subsystems.
        using var host = new GameHostBuilder().Build();
        host.Initialize();
        host.StepFrame(1f / 60f);
    }
}
