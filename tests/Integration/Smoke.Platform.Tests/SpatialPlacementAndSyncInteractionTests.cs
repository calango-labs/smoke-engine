using System.Numerics;
using Smoke.Animation;
using Smoke.Interaction;
using Smoke.World;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class SpatialPlacementAndSyncInteractionTests
{
    [Fact]
    public void SpatialPlacementValidatorHandlesRotationPartialSupportExactLimitsOverlapAndSelfExclusion()
    {
        var rules = new SpatialPlacementRules(
            MaxSlopeRadians: 0.5f,
            MinSupportRatio: 0.8f,
            MaxSupportHeightDeltaMeters: 0.25f,
            ClearanceMarginMeters: 0.05f,
            SnapToSurface: true);

        var halfExtents = new Vector3(1f, 0.5f, 0.5f);
        var rotated45 = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 4f);

        // Flat platform covering X in [-5, 5], Z in [-5, 5] at Y = 0
        static bool FlatPlatform(Vector3 pt, ulong _, out float y, out Vector3 normal)
        {
            if (MathF.Abs(pt.X) <= 5f && MathF.Abs(pt.Z) <= 5f)
            {
                y = 0f;
                normal = Vector3.UnitY;
                return true;
            }
            y = 0f;
            normal = default;
            return false;
        }

        // 1. Valid rotated object on flat platform snaps Y to 0 + halfExtents.Y = 0.5
        var ok = SpatialPlacementValidator.Validate(new Vector3(0, 1.2f, 0), rotated45, halfExtents, in rules, FlatPlatform);
        Assert.True(ok.IsValid);
        Assert.Equal(SpatialPlacementFailureReason.None, ok.FailureReason);
        Assert.Equal(1f, ok.SupportRatio);
        Assert.InRange(ok.ResolvedPosition.Y, 0.499f, 0.501f);

        // 2. Partial support over edge (center at X=4.9 -> 2 of 4 corners off platform -> 3/5 = 0.6 < 0.8)
        var partial = SpatialPlacementValidator.Validate(new Vector3(4.9f, 0.5f, 0), Quaternion.Identity, halfExtents, in rules, FlatPlatform);
        Assert.False(partial.IsValid);
        Assert.Equal(SpatialPlacementFailureReason.InsufficientSupport, partial.FailureReason);
        Assert.InRange(partial.SupportRatio, 0.59f, 0.61f);

        // 3. Exact boundary: 4/5 = 0.8 support AND exact slope = 0.5 rad -> MUST PASS!
        var exactSlopeNormal = new Vector3(MathF.Sin(0.5f), MathF.Cos(0.5f), 0f);
        bool ExactLimitGround(Vector3 pt, ulong _, out float y, out Vector3 normal)
        {
            // Exclude exactly 1 corner (+X, +Z) so 4/5 = 0.80 == MinSupportRatio
            if (pt.X > 0.5f && pt.Z > 0.25f)
            {
                y = 0f;
                normal = default;
                return false;
            }
            y = 0f;
            normal = exactSlopeNormal;
            return true;
        }

        var exact = SpatialPlacementValidator.Validate(new Vector3(0, 0.5f, 0), Quaternion.Identity, halfExtents, in rules, ExactLimitGround);
        Assert.True(exact.IsValid);
        Assert.InRange(exact.SupportRatio, 0.799f, 0.801f);
        Assert.InRange(exact.MaxObservedSlopeRadians, 0.499f, 0.501f);

        // 4. Excessive slope (0.7 rad > 0.5 rad)
        var steepNormal = new Vector3(MathF.Sin(0.7f), MathF.Cos(0.7f), 0f);
        bool SteepGround(Vector3 _, ulong __, out float y, out Vector3 normal)
        {
            y = 0f;
            normal = steepNormal;
            return true;
        }
        var steep = SpatialPlacementValidator.Validate(new Vector3(0, 0.5f, 0), Quaternion.Identity, halfExtents, in rules, SteepGround);
        Assert.False(steep.IsValid);
        Assert.Equal(SpatialPlacementFailureReason.ExcessiveSlope, steep.FailureReason);

        // 5. Overlap with another collider vs self-exclusion
        const ulong selfId = 777UL;
        const ulong otherId = 888UL;
        bool OverlapCheck(Vector3 center, Vector3 extents, Quaternion _, ulong excludeId)
        {
            // Simulate collider at origin belonging to selfId or otherId
            var colliderOwner = center.X < 1f ? selfId : otherId;
            return colliderOwner != excludeId;
        }

        var selfExcluded = SpatialPlacementValidator.Validate(new Vector3(0, 0.5f, 0), Quaternion.Identity, halfExtents, in rules, FlatPlatform, OverlapCheck, selfExclusionId: selfId);
        Assert.True(selfExcluded.IsValid);

        var blocked = SpatialPlacementValidator.Validate(new Vector3(2, 0.5f, 0), Quaternion.Identity, halfExtents, in rules, FlatPlatform, OverlapCheck, selfExclusionId: selfId);
        Assert.False(blocked.IsValid);
        Assert.Equal(SpatialPlacementFailureReason.BlockedOverlap, blocked.FailureReason);
    }

    [Fact]
    public void MotionWarperAlignsAcrossOrientationsWrapLostTargetAndMatches30Vs60FpsWithinTolerance()
    {
        // 1. Prove existing MotionWarper.ComputeStepDelta behavior across orientations
        var target = new MotionWarpTarget(new Vector3(2.5f, 0f, -1.5f), WorldYawRadians: 2.2f);
        var window = new MotionWarpWindow(0.2f, 0.8f);

        static (Vector3 FinalPos, float FinalYaw, float MaxStepLen) RunWarpAtCadence(
            int fps,
            Vector3 startPos,
            float startYaw,
            MotionWarpTarget warpTarget,
            MotionWarpWindow warpWindow)
        {
            var pos = startPos;
            var yaw = startYaw;
            var dt = 1f / fps;
            var duration = 1.0f;
            var prevPhase = 0f;
            var maxStepLen = 0f;

            for (var step = 1; step <= fps; step++)
            {
                var curPhase = MathF.Min(1f, step * dt / duration);
                if (MotionWarper.ComputeStepDelta(
                        pos, yaw, prevPhase, curPhase, in warpWindow, in warpTarget,
                        out var dPos, out var dYaw,
                        maxStepTranslationMeters: 0.5f,
                        maxStepYawRadians: 0.5f))
                {
                    // Single owner applies delta once
                    pos += dPos;
                    yaw = MathF.Atan2(MathF.Sin(yaw + dYaw), MathF.Cos(yaw + dYaw));
                    var len = dPos.Length();
                    if (len > maxStepLen)
                        maxStepLen = len;
                }
                prevPhase = curPhase;
            }

            return (pos, yaw, maxStepLen);
        }

        var res30 = RunWarpAtCadence(30, new Vector3(1.8f, 0f, -1.0f), -0.9f, target, window);
        var res60 = RunWarpAtCadence(60, new Vector3(1.8f, 0f, -1.0f), -0.9f, target, window);

        var posErr30 = Vector3.Distance(res30.FinalPos, target.WorldPosition);
        var posErr60 = Vector3.Distance(res60.FinalPos, target.WorldPosition);
        var yawErr30 = MathF.Abs(MathF.Atan2(MathF.Sin(res30.FinalYaw - target.WorldYawRadians), MathF.Cos(res30.FinalYaw - target.WorldYawRadians)));
        var yawErr60 = MathF.Abs(MathF.Atan2(MathF.Sin(res60.FinalYaw - target.WorldYawRadians), MathF.Cos(res60.FinalYaw - target.WorldYawRadians)));

        // Documented tolerances: < 0.005 m position error and < 0.005 rad yaw error at both 30 and 60 FPS
        Assert.True(posErr30 < 0.005f, $"30 FPS pos error {posErr30}");
        Assert.True(posErr60 < 0.005f, $"60 FPS pos error {posErr60}");
        Assert.True(yawErr30 < 0.005f, $"30 FPS yaw error {yawErr30}");
        Assert.True(yawErr60 < 0.005f, $"60 FPS yaw error {yawErr60}");
        Assert.True(Vector3.Distance(res30.FinalPos, res60.FinalPos) < 0.005f);

        // 2. Bounded warp: wrap across clip end, unreachable target capped by maxTotalCorrectionMeters, lost target = zero delta (no teleport)
        var wrapWindow = new MotionWarpWindow(0.85f, 1.0f);
        var unreachableTarget = new MotionWarpTarget(new Vector3(100f, 0f, 0f), 0f);
        var accumulated = 0f;
        var wrappedApplied = MotionWarper.ComputeStepDeltaBounded(
            Vector3.Zero, 0f,
            previousPhase: 0.90f,
            currentPhase: 0.05f,
            wrapped: true,
            in wrapWindow,
            in unreachableTarget,
            targetAvailable: true,
            ref accumulated,
            out var dPosWrap,
            out _,
            maxStepTranslationMeters: 0.25f,
            maxStepYawRadians: 0.35f,
            maxTotalCorrectionMeters: 0.20f);

        Assert.True(wrappedApplied);
        Assert.InRange(dPosWrap.Length(), 0.199f, 0.201f); // capped by maxTotalCorrectionMeters (0.20m), NEVER teleports to 100m!
        Assert.InRange(accumulated, 0.199f, 0.201f);

        // Lost target produces zero delta
        var lostApplied = MotionWarper.ComputeStepDeltaBounded(
            Vector3.Zero, 0f, 0.3f, 0.5f, false, in window, in target,
            targetAvailable: false, ref accumulated, out var dPosLost, out var dYawLost);
        Assert.False(lostApplied);
        Assert.Equal(Vector3.Zero, dPosLost);
        Assert.Equal(0f, dYawLost);
    }

    [Fact]
    public void InteractionSyncCoordinatorAlignsDifferentDurationsAndFiresExactlyOncePerCycle()
    {
        // Participant A: 1.2s clip, contact at 0.48s; Participant B: 2.0s clip, contact at 1.20s.
        // Both align at canonical contact phase 0.5 under LeaderDuration (1.2s).
        var sync = new InteractionSyncCoordinator(
            InteractionClockAuthority.LeaderDuration,
            canonicalContactPhase: 0.5f,
            loop: true);

        Assert.True(sync.AddParticipant(new SyncParticipantConfig(1, ClipDurationSeconds: 1.2f, ContactTimeSeconds: 0.48f)));
        Assert.True(sync.AddParticipant(new SyncParticipantConfig(2, ClipDurationSeconds: 2.0f, ContactTimeSeconds: 1.20f)));
        sync.Start();

        Span<SyncContactEvent> contacts = stackalloc SyncContactEvent[8];
        Span<SyncParticipantSample> samples = stackalloc SyncParticipantSample[2];

        // Step to exact contact boundary (0.6s = phase 0.5 of 1.2s leader)
        var emitted = sync.Step(0.6f, contacts);
        Assert.Equal(1, emitted);
        Assert.Equal(0, contacts[0].CycleIndex);

        // At contact, both participants are at their exact authored contact times simultaneously!
        Assert.Equal(2, sync.SampleParticipants(samples));
        Assert.InRange(samples[0].ClipTimeSeconds, 0.479f, 0.481f);
        Assert.InRange(samples[1].ClipTimeSeconds, 1.199f, 1.201f);

        // Pause and resume must NOT re-emit the already-fired contact for cycle 0
        sync.Pause();
        Assert.Equal(0, sync.Step(0.3f, contacts));
        sync.Resume();
        Assert.Equal(0, sync.Step(0.3f, contacts)); // phase 0.5 -> 0.75

        // Large update jump across 2 full cycles (2.4s) -> emits exactly 2 contacts (cycles 1 and 2)
        emitted = sync.Step(2.4f, contacts);
        Assert.Equal(2, emitted);
        Assert.Equal(1, contacts[0].CycleIndex);
        Assert.Equal(2, contacts[1].CycleIndex);
        Assert.Equal(3, sync.TotalContactsEmitted);

        // Removing participant 2 cancels the 2-participant sync cleanly; further steps emit 0 contacts
        Assert.True(sync.RemoveParticipant(2, cancelIfBelowTwo: true));
        Assert.Equal(InteractionSyncState.Cancelled, sync.State);
        Assert.Equal(0, sync.Step(1.2f, contacts));
    }

    [Fact]
    public void IntegratedStationPlacementReservationWarpAndSyncHandlesInterruptionRemovalAndPhysicalBlock()
    {
        // 1. Validate neutral station placement (3E)
        var rules = new SpatialPlacementRules(SnapToSurface: true);
        static bool FlatFloor(Vector3 _, ulong __, out float y, out Vector3 normal)
        {
            y = 0f;
            normal = Vector3.UnitY;
            return true;
        }

        var placement = SpatialPlacementValidator.Validate(
            new Vector3(5f, 0.8f, 0f),
            Quaternion.Identity,
            new Vector3(0.6f, 0.5f, 0.6f),
            in rules,
            FlatFloor);
        Assert.True(placement.IsValid);

        // Derive interaction slot pose in front of the validated station
        var stationPose = new ActivityPose(placement.ResolvedPosition + new Vector3(0f, -0.5f, -1.0f), Quaternion.Identity);

        // 2. Register in existing ActivityOpportunityRegistry (unmodified)
        var registry = new ActivityOpportunityRegistry(4);
        var oppId = registry.RegisterOpportunity(stationPose, capacity: 1, ownerTag: 99);

        // Scenario A: Reserve -> start warp -> interrupt/cancel before contact -> zero contact events, slot released!
        Assert.True(registry.TryAcquire(oppId, agentId: 10, out var resA, out var slotPoseA));
        Assert.True(registry.TryStart(resA));

        var syncA = new InteractionSyncCoordinator(InteractionClockAuthority.LeaderDuration, canonicalContactPhase: 0.6f, loop: false);
        syncA.AddParticipant(new SyncParticipantConfig(10, 1.0f, 0.6f));
        syncA.AddParticipant(new SyncParticipantConfig(20, 1.5f, 0.9f));
        syncA.Start();

        Span<SyncContactEvent> contacts = stackalloc SyncContactEvent[4];
        var p1Pos = slotPoseA.Position - new Vector3(0f, 0f, 0.4f);
        var p1Yaw = 0f;
        var accumWarp = 0f;
        var warpTarget = new MotionWarpTarget(slotPoseA.Position, 0f);
        var warpWindow = new MotionWarpWindow(0.0f, 0.5f);

        // Step to 0.3s (before 0.6s contact)
        Assert.Equal(0, syncA.Step(0.3f, contacts));
        MotionWarper.ComputeStepDeltaBounded(p1Pos, p1Yaw, 0f, 0.3f, false, in warpWindow, in warpTarget, targetAvailable: true, ref accumWarp, out var dPos, out _);
        p1Pos += dPos;

        // Target removed / physically blocked during motion -> cancel sync & release reservation, zero teleport!
        syncA.Cancel();
        Assert.True(registry.TryInterrupt(resA));
        Assert.Equal(0, registry.OccupiedSlotCount);
        Assert.Equal(0, syncA.TotalContactsEmitted);

        var posBeforeLost = p1Pos;
        Assert.False(MotionWarper.ComputeStepDeltaBounded(p1Pos, p1Yaw, 0.3f, 0.6f, false, in warpWindow, in warpTarget, targetAvailable: false, ref accumWarp, out var dPosBlocked, out _));
        Assert.Equal(Vector3.Zero, dPosBlocked);
        Assert.Equal(posBeforeLost, p1Pos);

        // Scenario B: Clean reserve -> warp -> sync contact once -> complete -> release
        Assert.True(registry.TryAcquire(oppId, agentId: 11, out var resB, out var slotPoseB));
        Assert.True(registry.TryStart(resB));

        var syncB = new InteractionSyncCoordinator(InteractionClockAuthority.LongestDuration, canonicalContactPhase: 0.5f, loop: false);
        syncB.AddParticipant(new SyncParticipantConfig(11, 1.0f, 0.5f));
        syncB.AddParticipant(new SyncParticipantConfig(21, 1.6f, 0.8f));
        syncB.Start();

        var totalContacts = 0;
        for (var i = 0; i < 16; i++)
            totalContacts += syncB.Step(0.1f, contacts);

        Assert.Equal(InteractionSyncState.Completed, syncB.State);
        Assert.Equal(1, totalContacts);
        Assert.True(registry.TryComplete(resB));
        Assert.Equal(0, registry.OccupiedSlotCount);
    }
}
