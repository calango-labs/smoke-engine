using Smoke.AI;
using Smoke.Animation;
using Smoke.Core;
using Smoke.Interaction;
using Smoke.Perception;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class CombatCoordinationAndPerceptionTests
{
    [Fact]
    public void ActionReservationPoolEnforcesCapacityExpirationUniquenessStaleHandlesAndZeroAllocations()
    {
        var pool = new ActionReservationPool(maxTargets: 4, maxReservationsPerTarget: 4);
        Assert.True(pool.RegisterTarget(targetId: 10, capacity: 2));
        Assert.True(pool.RegisterTarget(targetId: 20, capacity: 0)); // Explicit capacity zero.

        var t0 = new SimulationTime(1_000_000);
        Assert.False(pool.TryAcquire(10, 1, t0, long.MaxValue, out _));
        // Capacity 0 rejects all acquisitions.
        Assert.False(pool.TryAcquire(20, agentId: 1, t0, 1_000_000, out _));

        // Agent 1 acquires slot 0 on Target 10; duplicate acquisition by Agent 1 is rejected.
        Assert.True(pool.TryAcquire(10, agentId: 1, t0, 1_000_000, out var h1));
        Assert.False(pool.TryAcquire(10, agentId: 1, t0, 1_000_000, out _));

        // Agent 2 acquires slot 1; Agent 3 is rejected while capacity (2) is full.
        Assert.True(pool.TryAcquire(10, agentId: 2, t0, 500_000, out var h2));
        Assert.False(pool.TryAcquire(10, agentId: 3, t0, 500_000, out _));
        Assert.Equal(2, pool.GetActiveCount(10, t0));

        // At t = 1.5s, Agent 2's reservation has expired; Agent 3 automatically reclaims it!
        var t1 = new SimulationTime(1_500_000);
        Assert.False(pool.IsActive(h2, t1));
        Assert.True(pool.TryAcquire(10, agentId: 3, t1, 1_000_000, out var h3));
        Assert.True(pool.IsActive(h3, t1));

        // Stale handle h2 cannot release Agent 3's new reservation!
        Assert.False(pool.TryRelease(h2));
        Assert.True(pool.IsActive(h3, t1));

        // Renewal extends h1; duplicate release is idempotent.
        Assert.True(pool.TryRenew(h1, t1, 2_000_000));
        Assert.True(pool.IsActive(h1, new SimulationTime(3_000_000)));
        Assert.True(pool.TryRelease(h1));
        Assert.False(pool.TryRelease(h1));

        // RemoveAgent cleans up h3 without leaking capacity.
        Assert.Equal(1, pool.RemoveAgent(3));
        Assert.Equal(0, pool.GetActiveCount(10, t1));

        // Zero allocations after warmup.
        var ok = true;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            ok &= pool.TryAcquire(10, agentId: 99, t1, 500_000, out var h);
            ok &= pool.TryRelease(h);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(ok);
        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void ApproachReservationDistributesAgentsWithClearanceValidationAndContinuity()
    {
        var target = Vector3.Zero;
        var query = new ApproachRingQuery(
            TargetPosition: target,
            MinDistanceMeters: 2f,
            MaxDistanceMeters: 4f,
            AgentClearanceMeters: 1.5f,
            PreferredDirection: Vector3.UnitZ,
            HalfSectorRadians: MathF.PI,
            RadialBands: 2,
            AngularSamples: 12);

        Span<Vector3> reserved = stackalloc Vector3[3];
        var reservedCount = 0;

        // Place 3 agents sequentially; each must respect clearance and distance bounds.
        for (var i = 0; i < 3; i++)
        {
            Assert.True(ApproachReservation.TrySelectPosition(in query, new Vector3(0f, 0f, 6f),
                reserved[..reservedCount], out var pos));
            var dist = Vector3.Distance(pos, target);
            Assert.InRange(dist, 1.99f, 4.01f);
            for (var j = 0; j < reservedCount; j++)
                Assert.False(ApproachReservation.Overlaps(pos, reserved[j], 1.5f));
            reserved[reservedCount++] = pos;
        }

        // Validator blocking all positions returns false cleanly.
        static bool RejectAll(Vector3 candidate, out Vector3 projected, out float score)
        {
            projected = candidate;
            score = 0f;
            return false;
        }
        Assert.False(ApproachReservation.TrySelectPosition(in query, new Vector3(0f, 0f, 6f),
            ReadOnlySpan<Vector3>.Empty, out _, RejectAll));

        // Continuity bonus preserves previous position when still valid.
        var steadyQuery = query with { PreviousPosition = reserved[0], ContinuityBonus = 5f };
        Assert.True(ApproachReservation.TrySelectPosition(in steadyQuery, new Vector3(0f, 0f, 6f),
            ReadOnlySpan<Vector3>.Empty, out var steadyPos));
        Assert.Equal(reserved[0], steadyPos);
    }

    [Fact]
    public void TimedOpportunityWindowsExpireDeterministicallyAndSyncCoordinatorReusesCleanly()
    {
        var registry = new ActivityOpportunityRegistry();
        var opp = registry.RegisterOpportunity(ActivityPose.At(new Vector3(2f, 0f, 0f)), capacity: 1);
        Assert.True(registry.TrySetExpiration(opp, new SimulationTime(2_000_000)));
        Assert.True(registry.TryAcquire(opp, agentId: 7, out var res, out _));

        // Not expired yet at 1.9s.
        Assert.Equal(0, registry.PruneExpired(new SimulationTime(1_900_000)));
        Assert.True(registry.IsValid(opp));

        // Expired at 2.0s: opportunity removed and reservation handle invalidated.
        Assert.Equal(1, registry.PruneExpired(new SimulationTime(2_000_000)));
        Assert.False(registry.IsValid(opp));
        Assert.Equal(ActivityReservationState.None, registry.GetState(res));
        Assert.Equal(0, registry.OccupiedSlotCount);

        // Sync coordinator Clear() enables clean reuse.
        var sync = new InteractionSyncCoordinator(InteractionClockAuthority.ExplicitDuration, 0.5f, false, 1f);
        sync.AddParticipant(new SyncParticipantConfig(1, 1f, 0.5f));
        sync.Start();
        Span<SyncContactEvent> contacts = stackalloc SyncContactEvent[2];
        sync.Step(1.1f, contacts);
        Assert.Equal(InteractionSyncState.Completed, sync.State);

        sync.Clear();
        Assert.Equal(InteractionSyncState.Idle, sync.State);
        Assert.Equal(0, sync.ParticipantCount);
        Assert.Equal(0, sync.TotalContactsEmitted);

        // Alignment limits reject excessive distance or yaw.
        var anchor = MotionWarper.ComputeRelativeAnchorTarget(new Vector3(10f, 0f, 0f), 0f, new Vector3(0f, 0f, 1f));
        Assert.False(MotionWarper.IsWithinAlignmentLimits(Vector3.Zero, 0f, in anchor, maxDistanceMeters: 2f, maxYawRadians: 1f));
    }

    [Fact]
    public void SharedObservationPreservesOriginalTimestampAndPreventsCircularLoops()
    {
        var agentA = new ObservationMemory(capacity: 4);
        var agentB = new ObservationMemory(capacity: 4);

        var tObserved = new SimulationTime(1_000_000);
        var tExpires = new SimulationTime(5_000_000);
        var direct = new ObservationMemoryEntry(
            SourceId: 99, Category: 1, LastObservedPosition: new Vector3(5f, 0f, -3f),
            ObservedAt: tObserved, ExpiresAt: tExpires, Strength: 1.0f);

        Assert.True(agentA.TryRecord(in direct, tObserved));

        // Share from A -> B at t = 2s with 0.7 confidence attenuation.
        var tShare = new SimulationTime(2_000_000);
        Assert.True(ObservationMemory.TryShareObservation(agentA, agentB, 99, 1, tShare, 0.7f, out var sharedB));
        Assert.Equal(tObserved, sharedB.ObservedAt);
        Assert.Equal(tExpires, sharedB.ExpiresAt);
        Assert.Equal(0.7f, sharedB.Strength, precision: 4);

        // Attempting to bounce B -> A is rejected (attenuated strength 0.49 < A's 1.0 at same timestamp).
        Assert.False(ObservationMemory.TryShareObservation(agentB, agentA, 99, 1, tShare, 0.7f, out _));

        // Expired observation cannot be shared or refreshed.
        var tAfterExpiry = new SimulationTime(5_000_000);
        Assert.False(ObservationMemory.TryShareObservation(agentA, agentB, 99, 1, tAfterExpiry, 0.7f, out _));
        Assert.False(agentB.TryGet(99, 1, tAfterExpiry, out _));

        // 3-agent circular propagation A -> B -> C -> A is blocked cleanly, and near-1.0 float rounding no-op is rejected.
        var agentC = new ObservationMemory(capacity: 4);
        Assert.True(ObservationMemory.TryShareObservation(agentB, agentC, 99, 1, tShare, 0.7f, out var sharedC));
        Assert.Equal(0.49f, sharedC.Strength, precision: 4);
        Assert.False(ObservationMemory.TryShareObservation(agentC, agentA, 99, 1, tShare, 0.7f, out _));

        var tiny = new ObservationMemoryEntry(SourceId: 100, Category: 1, LastObservedPosition: Vector3.Zero,
            ObservedAt: tObserved, ExpiresAt: tExpires, Strength: float.Epsilon);
        Assert.False(agentB.TryReceiveShared(in tiny, tShare, MathF.BitDecrement(1f), out _));
    }

    [Fact]
    public void ApproachReservationReEnforcesDistanceBoundsAfterProjectionAndRejectsNonFiniteQuery()
    {
        var query = new ApproachRingQuery(
            TargetPosition: Vector3.Zero,
            MinDistanceMeters: 2f,
            MaxDistanceMeters: 4f,
            AgentClearanceMeters: 1f);

        // Projection that pushes every candidate outside MaxDistanceMeters must be rejected.
        static bool PushTooFar(Vector3 candidate, out Vector3 projected, out float score)
        {
            projected = candidate * 3f;
            score = 1f;
            return true;
        }
        Assert.False(ApproachReservation.TrySelectPosition(in query, new Vector3(0f, 0f, 5f),
            ReadOnlySpan<Vector3>.Empty, out _, PushTooFar));

        // Non-finite PreferredDirection or ContinuityBonus returns false cleanly.
        var nanPref = query with { PreferredDirection = new Vector3(float.NaN, 0f, 0f) };
        Assert.False(ApproachReservation.TrySelectPosition(in nanPref, new Vector3(0f, 0f, 5f),
            ReadOnlySpan<Vector3>.Empty, out _));
        var nanBonus = query with { ContinuityBonus = float.NaN };
        Assert.False(ApproachReservation.TrySelectPosition(in nanBonus, new Vector3(0f, 0f, 5f),
            ReadOnlySpan<Vector3>.Empty, out _));
    }
}
