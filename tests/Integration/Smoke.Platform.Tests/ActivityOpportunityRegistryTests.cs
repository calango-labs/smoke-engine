using Smoke.AI;
using Smoke.Interaction;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class ActivityOpportunityRegistryTests
{
    [Theory]
    [InlineData(float.MaxValue)]
    [InlineData(float.Epsilon)]
    public void PoseRejectsUnnormalizableFiniteOrientations(float magnitude)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ActivityPose(Vector3.Zero, new Quaternion(magnitude, 0, 0, 0)));
    }

    private enum SyntheticActivity : byte
    {
        None = 0,
        StationWork = 1
    }

    [Fact]
    public void QueryAvailableSlotsReturnsOrientedPosesAndRespectsEnabledState()
    {
        var registry = new ActivityOpportunityRegistry();
        var facingEast = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f);
        var facingNorth = Quaternion.Identity;
        ReadOnlySpan<ActivityPose> poses =
        [
            new ActivityPose(new Vector3(2f, 0f, 3f), facingEast),
            new ActivityPose(new Vector3(4f, 0f, 3f), facingNorth)
        ];

        var opportunity = registry.RegisterOpportunity(poses, ownerTag: 42, interactionRadius: 5f, priority: 2);
        Assert.True(opportunity.IsValid);
        Assert.True(registry.IsValid(opportunity));
        Assert.Equal(1, registry.OpportunityCount);
        Assert.Equal(2, registry.TotalSlotCount);

        Span<ActivitySlotCandidate> buffer = stackalloc ActivitySlotCandidate[4];
        var count = registry.QueryAvailableSlots(buffer);
        Assert.Equal(2, count);

        Assert.Equal(opportunity, buffer[0].OpportunityId);
        Assert.Equal(0, buffer[0].SlotIndex);
        Assert.Equal(new Vector3(2f, 0f, 3f), buffer[0].Pose.Position);
        Assert.Equal(Quaternion.Normalize(facingEast), buffer[0].Pose.Orientation);
        Assert.Equal(42, buffer[0].OwnerTag);
        Assert.Equal(5f, buffer[0].InteractionRadius);
        Assert.Equal(2, buffer[0].InteractionPriority);
        Assert.Equal(2, buffer[0].AvailableCapacity);
        Assert.Equal(2, buffer[0].TotalCapacity);
        Assert.True(buffer[0].CanInteract);

        var updatedPose = new ActivityPose(new Vector3(2.5f, 1f, 3.5f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI));
        Assert.True(registry.TryUpdateSlotPose(opportunity, 0, updatedPose));
        Assert.True(registry.TryGetSlotPose(opportunity, 0, out var readPose));
        Assert.Equal(updatedPose, readPose);

        // Disabling prevents new queries and acquisitions without dropping existing capacity registration.
        Assert.True(registry.TrySetEnabled(opportunity, false));
        Assert.Equal(0, registry.QueryAvailableSlots(buffer));
        Assert.True(registry.TryGetOpportunityCapacity(opportunity, out var available, out var total));
        Assert.Equal(0, available);
        Assert.Equal(2, total);
        Assert.False(registry.TryAcquire(opportunity, agentId: 1, out _, out _));

        Assert.True(registry.TrySetEnabled(opportunity, true));
        Assert.Equal(2, registry.QueryAvailableSlots(opportunity, buffer));
    }

    [Fact]
    public void TwoAgentsContestingLastSlotOnlyOneAcquires()
    {
        var registry = new ActivityOpportunityRegistry();
        ReadOnlySpan<ActivityPose> poses =
        [
            ActivityPose.At(new Vector3(0f, 0f, 0f)),
            ActivityPose.At(new Vector3(2f, 0f, 0f))
        ];
        var opportunity = registry.RegisterOpportunity(poses, ownerTag: 10);

        Assert.True(registry.TryAcquire(opportunity, agentId: 100, out var resA, out var poseA));
        Assert.Equal(new Vector3(0f, 0f, 0f), poseA.Position);

        // Two agents race for the single remaining slot.
        var acquiredB = registry.TryAcquire(opportunity, agentId: 200, out var resB, out var poseB);
        var acquiredC = registry.TryAcquire(opportunity, agentId: 300, out var resC, out var poseC);

        Assert.True(acquiredB);
        Assert.False(acquiredC);
        Assert.True(resB.IsValid);
        Assert.False(resC.IsValid);
        Assert.Equal(new Vector3(2f, 0f, 0f), poseB.Position);
        Assert.Equal(default, poseC);

        Assert.Equal(2, registry.ReservedSlotCount);
        Assert.Equal(2, registry.OccupiedSlotCount);
        Assert.True(registry.TryGetOpportunityCapacity(opportunity, out var available, out var total));
        Assert.Equal(0, available);
        Assert.Equal(2, total);

        Span<ActivitySlotCandidate> slots = stackalloc ActivitySlotCandidate[4];
        Assert.Equal(0, registry.QueryAvailableSlots(slots));

        Assert.True(registry.TryGetReservation(resA, out var infoA));
        Assert.Equal(100, infoA.AgentId);
        Assert.True(registry.TryGetReservation(resB, out var infoB));
        Assert.Equal(200, infoB.AgentId);
        Assert.Equal(1, infoB.SlotIndex);
    }

    [Fact]
    public void LifecycleAcquireStartCompleteReleasesSlotForReuse()
    {
        var registry = new ActivityOpportunityRegistry();
        var opportunity = registry.RegisterOpportunity(ActivityPose.At(new Vector3(1f, 0f, 1f)), capacity: 1);

        Assert.True(registry.TryAcquire(opportunity, agentId: 7, out var reservation, out _));
        Assert.Equal(ActivityReservationState.Reserved, registry.GetState(reservation));
        Assert.Equal(1, registry.ReservedSlotCount);
        Assert.Equal(0, registry.ActiveSlotCount);

        // Cannot complete before starting.
        Assert.False(registry.TryComplete(reservation));
        Assert.Equal(ActivityReservationState.Reserved, registry.GetState(reservation));

        Assert.True(registry.TryStart(reservation));
        Assert.Equal(ActivityReservationState.Active, registry.GetState(reservation));
        Assert.Equal(0, registry.ReservedSlotCount);
        Assert.Equal(1, registry.ActiveSlotCount);

        // Cannot start twice.
        Assert.False(registry.TryStart(reservation));

        Assert.True(registry.TryComplete(reservation));
        Assert.Equal(ActivityReservationState.None, registry.GetState(reservation));
        Assert.Equal(0, registry.ReservedSlotCount);
        Assert.Equal(0, registry.ActiveSlotCount);

        // Slot is free again.
        Assert.True(registry.TryAcquire(opportunity, agentId: 8, out var nextReservation, out _));
        Assert.NotEqual(reservation, nextReservation);
    }

    [Fact]
    public void CancellationReleasesPendingAndActiveReservations()
    {
        var registry = new ActivityOpportunityRegistry();
        var opportunity = registry.RegisterOpportunity(ActivityPose.At(Vector3.Zero), capacity: 1);

        // Cancel while Reserved.
        Assert.True(registry.TryAcquire(opportunity, agentId: 1, out var pending, out _));
        Assert.True(registry.TryCancel(pending));
        Assert.Equal(ActivityReservationState.None, registry.GetState(pending));
        Assert.Equal(0, registry.OccupiedSlotCount);

        // Cancel while Active.
        Assert.True(registry.TryAcquire(opportunity, agentId: 2, out var active, out _));
        Assert.True(registry.TryStart(active));
        Assert.True(registry.TryCancel(active));
        Assert.Equal(ActivityReservationState.None, registry.GetState(active));
        Assert.Equal(0, registry.OccupiedSlotCount);

        // Subsequent acquisition succeeds.
        Assert.True(registry.TryAcquire(opportunity, agentId: 3, out _, out _));
    }

    [Fact]
    public void RouteFailureReleasesReservedSlotAndRejectsActiveSlot()
    {
        var registry = new ActivityOpportunityRegistry();
        var opportunity = registry.RegisterOpportunity(ActivityPose.At(new Vector3(10f, 0f, 0f)), capacity: 1);

        Assert.True(registry.TryAcquire(opportunity, agentId: 11, out var approaching, out _));
        Assert.True(registry.TryFailRoute(approaching));
        Assert.Equal(ActivityReservationState.None, registry.GetState(approaching));
        Assert.Equal(0, registry.ReservedSlotCount);

        // Another agent can immediately take the released slot.
        Assert.True(registry.TryAcquire(opportunity, agentId: 12, out var second, out _));
        Assert.True(registry.TryStart(second));

        // Route failure does not apply once the activity has already started.
        Assert.False(registry.TryFailRoute(second));
        Assert.Equal(ActivityReservationState.Active, registry.GetState(second));
        Assert.Equal(1, registry.ActiveSlotCount);
    }

    [Fact]
    public void InterruptionGuaranteesReleaseInReservedAndActiveStatesAndPerAgent()
    {
        var registry = new ActivityOpportunityRegistry();
        var oppA = registry.RegisterOpportunity(ActivityPose.At(new Vector3(0f, 0f, 0f)), capacity: 2);
        var oppB = registry.RegisterOpportunity(ActivityPose.At(new Vector3(5f, 0f, 0f)), capacity: 1);

        Assert.True(registry.TryAcquire(oppA, agentId: 1, out var resReserved, out _));
        Assert.True(registry.TryInterrupt(resReserved));
        Assert.Equal(ActivityReservationState.None, registry.GetState(resReserved));
        Assert.Equal(0, registry.OccupiedSlotCount);

        Assert.True(registry.TryAcquire(oppA, agentId: 1, out var resActive, out _));
        Assert.True(registry.TryStart(resActive));
        Assert.True(registry.TryInterrupt(resActive));
        Assert.Equal(ActivityReservationState.None, registry.GetState(resActive));
        Assert.Equal(0, registry.OccupiedSlotCount);

        // ReleaseAllForAgent releases both Reserved and Active slots for the interrupted agent only.
        Assert.True(registry.TryAcquire(oppA, agentId: 50, out var a50Pending, out _));
        Assert.True(registry.TryAcquire(oppA, agentId: 60, out var a60Active, out _));
        Assert.True(registry.TryStart(a60Active));
        Assert.True(registry.TryAcquire(oppB, agentId: 50, out var b50Active, out _));
        Assert.True(registry.TryStart(b50Active));

        var released = registry.ReleaseAllForAgent(50);
        Assert.Equal(2, released);
        Assert.Equal(ActivityReservationState.None, registry.GetState(a50Pending));
        Assert.Equal(ActivityReservationState.None, registry.GetState(b50Active));
        Assert.Equal(ActivityReservationState.Active, registry.GetState(a60Active));
        Assert.Equal(0, registry.ReservedSlotCount);
        Assert.Equal(1, registry.ActiveSlotCount);
    }

    [Fact]
    public void RemovingTargetInvalidatesReservationsAndReportsReleasedEntries()
    {
        var registry = new ActivityOpportunityRegistry();
        var opportunity = registry.RegisterOpportunity(ActivityPose.At(new Vector3(3f, 0f, -2f)), capacity: 2, ownerTag: 99);

        Assert.True(registry.TryAcquire(opportunity, agentId: 10, out var resPending, out _));
        Assert.True(registry.TryAcquire(opportunity, agentId: 20, out var resActive, out _));
        Assert.True(registry.TryStart(resActive));

        Span<ActivityReservationInfo> released = stackalloc ActivityReservationInfo[4];
        var count = registry.RemoveOpportunity(opportunity, released);

        Assert.Equal(2, count);
        Assert.Equal(10, released[0].AgentId);
        Assert.Equal(ActivityReservationState.Reserved, released[0].State);
        Assert.Equal(99, released[0].OwnerTag);
        Assert.Equal(20, released[1].AgentId);
        Assert.Equal(ActivityReservationState.Active, released[1].State);

        Assert.False(registry.IsValid(opportunity));
        Assert.Equal(0, registry.OpportunityCount);
        Assert.Equal(0, registry.TotalSlotCount);
        Assert.Equal(0, registry.ReservedSlotCount);
        Assert.Equal(0, registry.ActiveSlotCount);

        Assert.Equal(ActivityReservationState.None, registry.GetState(resPending));
        Assert.Equal(ActivityReservationState.None, registry.GetState(resActive));
        Assert.False(registry.TryStart(resPending));
        Assert.False(registry.TryComplete(resActive));
        Assert.False(registry.TryCancel(resPending));
        Assert.False(registry.TryInterrupt(resActive));
        Assert.False(registry.TryFailRoute(resPending));
        Assert.False(registry.RemoveOpportunity(opportunity));
        Assert.Equal(-1, registry.RemoveOpportunity(opportunity, released));
    }

    [Fact]
    public void StaleReservationAfterSlotReuseCannotMutateNewOwner()
    {
        var registry = new ActivityOpportunityRegistry();
        var opportunity = registry.RegisterOpportunity(ActivityPose.At(Vector3.Zero), capacity: 1);

        Assert.True(registry.TryAcquire(opportunity, agentId: 1, out var staleRes, out _));
        Assert.True(registry.TryCancel(staleRes));

        Assert.True(registry.TryAcquire(opportunity, agentId: 2, out var currentRes, out _));
        Assert.NotEqual(staleRes, currentRes);

        // Stale handle must fail every operation and leave currentRes untouched.
        Assert.Equal(ActivityReservationState.None, registry.GetState(staleRes));
        Assert.False(registry.TryGetReservation(staleRes, out _));
        Assert.False(registry.TryStart(staleRes));
        Assert.False(registry.TryComplete(staleRes));
        Assert.False(registry.TryCancel(staleRes));
        Assert.False(registry.TryInterrupt(staleRes));
        Assert.False(registry.TryFailRoute(staleRes));
        Assert.False(registry.TryRelease(staleRes));

        Assert.Equal(ActivityReservationState.Reserved, registry.GetState(currentRes));
        Assert.True(registry.TryGetReservation(currentRes, out var info));
        Assert.Equal(2, info.AgentId);

        Assert.True(registry.TryStart(currentRes));
        Assert.False(registry.TryInterrupt(staleRes));
        Assert.Equal(ActivityReservationState.Active, registry.GetState(currentRes));
        Assert.True(registry.TryComplete(currentRes));
    }

    [Fact]
    public void StaleHandlesAfterOpportunityRemovalAndIndexReuseAreRejected()
    {
        var registry = new ActivityOpportunityRegistry();
        var oldOpportunity = registry.RegisterOpportunity(ActivityPose.At(new Vector3(1f, 0f, 0f)), capacity: 1, ownerTag: 1);
        Assert.True(registry.TryAcquire(oldOpportunity, agentId: 100, out var oldReservation, out _));

        Assert.True(registry.RemoveOpportunity(oldOpportunity));

        // New registration reuses internal index 0 with a new generation.
        var newOpportunity = registry.RegisterOpportunity(ActivityPose.At(new Vector3(9f, 0f, 0f)), capacity: 1, ownerTag: 2);
        Assert.NotEqual(oldOpportunity, newOpportunity);
        Assert.True(registry.TryAcquire(newOpportunity, agentId: 200, out var newReservation, out _));

        // Stale opportunity handle must be rejected everywhere.
        Assert.False(registry.IsValid(oldOpportunity));
        Assert.False(registry.TrySetEnabled(oldOpportunity, false));
        Assert.False(registry.TryUpdateSlotPose(oldOpportunity, 0, ActivityPose.At(Vector3.Zero)));
        Assert.False(registry.TryGetSlotPose(oldOpportunity, 0, out _));
        Assert.False(registry.TryGetOpportunityCapacity(oldOpportunity, out _, out _));
        Assert.False(registry.TryAcquire(oldOpportunity, agentId: 300, out _, out _));
        Assert.False(registry.RemoveOpportunity(oldOpportunity));

        // Stale reservation handle must be rejected and leave newReservation untouched.
        Assert.Equal(ActivityReservationState.None, registry.GetState(oldReservation));
        Assert.False(registry.TryStart(oldReservation));
        Assert.False(registry.TryCancel(oldReservation));
        Assert.False(registry.TryInterrupt(oldReservation));
        Assert.False(registry.TryComplete(oldReservation));

        Assert.True(registry.IsValid(newOpportunity));
        Assert.Equal(ActivityReservationState.Reserved, registry.GetState(newReservation));
        Assert.True(registry.TryGetReservation(newReservation, out var info));
        Assert.Equal(200, info.AgentId);
        Assert.Equal(2, info.OwnerTag);
    }

    [Fact]
    public void ComposesWithInteractionResolverUtilitySelectorApproachReservationAndRoutineStep()
    {
        var registry = new ActivityOpportunityRegistry();
        var nearLowPriority = registry.RegisterOpportunity(
            ActivityPose.At(new Vector3(0f, 0f, -3f)), capacity: 1, ownerTag: 1, interactionRadius: 10f, priority: 0);
        var aheadHighPriority = registry.RegisterOpportunity(
            ActivityPose.At(new Vector3(0f, 0f, -4f)), capacity: 1, ownerTag: 2, interactionRadius: 10f, priority: 2);
        var occludedApproach = registry.RegisterOpportunity(
            ActivityPose.At(new Vector3(5f, 0f, 0f)), capacity: 1, ownerTag: 3, interactionRadius: 10f, priority: 5);

        // 1. Compose with InteractionResolverBase directly over ActivitySlotCandidate (IInteractableTarget).
        Span<ActivitySlotCandidate> candidates = stackalloc ActivitySlotCandidate[8];
        var count = registry.QueryAvailableSlots(candidates);
        Assert.Equal(3, count);

        var resolver = new InteractionResolverBase();
        var query = new InteractionQuery(Vector3.Zero, -Vector3.UnitZ);
        var bestIdx = resolver.FindBest(in query, candidates[..count]);
        Assert.True(bestIdx >= 0);
        Assert.Equal(occludedApproach, candidates[bestIdx].OpportunityId);

        // 2. Compose with consumer eligibility, ApproachReservation clearance, UtilitySelector, and RoutineStep.
        var existingApproach = new Vector3(5.1f, 0f, 0f);
        Span<UtilityOption> options = stackalloc UtilityOption[8];
        var optionCount = 0;

        for (var i = 0; i < count; i++)
        {
            ref readonly var candidate = ref candidates[i];

            // Consumer-defined eligibility: skip slots whose approach overlaps another planned approach.
            if (ApproachReservation.Overlaps(candidate.Pose.Position, existingApproach, clearance: 1f))
                continue;

            var distance = Vector3.Distance(Vector3.Zero, candidate.Pose.Position);
            var proximityScore = UtilitySelector.EvaluateCurve(distance / 10f, UtilityCurve.InverseLinear);
            var score = proximityScore + candidate.InteractionPriority * 0.25f;
            options[optionCount++] = new UtilityOption(i, score);
        }

        var chosenCandidateIndex = UtilitySelector.SelectBest(options[..optionCount], currentActionId: -1, hysteresisBonus: 0.1f);
        Assert.True(chosenCandidateIndex >= 0);
        var chosen = candidates[chosenCandidateIndex];
        Assert.Equal(aheadHighPriority, chosen.OpportunityId);
        Assert.NotEqual(nearLowPriority, chosen.OpportunityId);

        Assert.True(registry.TryAcquire(chosen.OpportunityId, agentId: 77, out var reservation, out var reservedPose, chosen.SlotIndex));

        // Consumer drives duration via RoutineStep and explicit simulation time.
        var step = new RoutineStep<SyntheticActivity>(SyntheticActivity.StationWork, reservedPose.Position, DurationSeconds: 2.5f);
        var activity = SyntheticActivity.None;
        var destination = Vector3.Zero;
        var remaining = 0f;
        step.Apply(ref activity, ref destination, ref remaining);

        Assert.Equal(SyntheticActivity.StationWork, activity);
        Assert.Equal(reservedPose.Position, destination);
        Assert.True(registry.TryStart(reservation));

        remaining -= 2.5f;
        Assert.True(remaining <= 0f);
        Assert.True(registry.TryComplete(reservation));
        Assert.Equal(0, registry.OccupiedSlotCount);
    }

    [Fact]
    public void ValidationRejectsInvalidInputs()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ActivityPose(new Vector3(float.NaN, 0f, 0f), Quaternion.Identity));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ActivityPose(Vector3.Zero, default));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ActivityOpportunityRegistry(-1));

        var registry = new ActivityOpportunityRegistry();
        Assert.Throws<ArgumentException>(() => registry.RegisterOpportunity(ReadOnlySpan<ActivityPose>.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.RegisterOpportunity(default(ActivityPose), capacity: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.RegisterOpportunity(ActivityPose.At(Vector3.Zero), capacity: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.RegisterOpportunity(ActivityPose.At(Vector3.Zero), interactionRadius: 0f));

        var valid = registry.RegisterOpportunity(ActivityPose.At(Vector3.Zero), capacity: 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.TryUpdateSlotPose(valid, 0, default));
    }

    [Fact]
    public void HotPathOperationsAllocateZeroManagedBytesAfterWarmup()
    {
        var registry = new ActivityOpportunityRegistry(initialCapacity: 8);
        var oppA = registry.RegisterOpportunity(ActivityPose.At(new Vector3(1f, 0f, 0f)), capacity: 2, ownerTag: 1);
        var oppB = registry.RegisterOpportunity(ActivityPose.At(new Vector3(2f, 0f, 0f)), capacity: 2, ownerTag: 2);
        Span<ActivitySlotCandidate> buffer = stackalloc ActivitySlotCandidate[8];

        // Warmup
        for (var i = 0; i < 64; i++)
        {
            _ = registry.QueryAvailableSlots(buffer);
            registry.TryAcquire(oppA, agentId: 1, out var r1, out _);
            registry.TryStart(r1);
            registry.TryComplete(r1);
            registry.TryAcquire(oppB, agentId: 2, out var r2, out _);
            registry.TryFailRoute(r2);
            registry.TryAcquire(oppB, agentId: 3, out var r3, out _);
            registry.TryInterrupt(r3);
        }

        var ok = true;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++)
        {
            ok &= registry.QueryAvailableSlots(buffer) == 4;
            ok &= registry.TryAcquire(oppA, agentId: 1, out var r1, out _);
            ok &= registry.TryGetReservation(r1, out _);
            ok &= registry.TryStart(r1);
            ok &= registry.TryComplete(r1);

            ok &= registry.TryAcquire(oppB, agentId: 2, out var r2, out _);
            ok &= registry.TryFailRoute(r2);

            ok &= registry.TryAcquire(oppB, agentId: 3, out var r3, out _);
            ok &= registry.TryStart(r3);
            ok &= registry.ReleaseAllForAgent(3) == 1;
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(ok);
        Assert.Equal(0, allocated);
    }
}
