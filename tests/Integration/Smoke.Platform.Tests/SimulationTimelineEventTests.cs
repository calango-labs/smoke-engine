using Smoke.Core;
using Smoke.Hosting;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class SimulationTimelineEventTests
{
    private readonly record struct SyntheticTask(int Kind, int TargetId);

    [Fact]
    public void RepeatedRestoresPreserveFractionalAdvances()
    {
        var continuous = new SimulationTimeline();
        var resumed = new SimulationTimeline();
        for (var i = 0; i < 120; i++)
        {
            var snapshot = resumed.CaptureSnapshot();
            resumed = new SimulationTimeline();
            resumed.Restore(snapshot);
            Assert.Equal(continuous.AdvanceSeconds(0.0000006), resumed.AdvanceSeconds(0.0000006));
            Assert.Equal(continuous.CaptureSnapshot(), resumed.CaptureSnapshot());
        }
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1d)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidRemainderDoesNotMutateTimeline(double remainder)
    {
        var timeline = new SimulationTimeline();
        timeline.AdvanceSeconds(1.0000006);
        var before = timeline.CaptureSnapshot();
        var invalid = new SimulationTimelineSnapshot(SimulationTime.Zero, true, remainder);
        Assert.Throws<ArgumentOutOfRangeException>(() => timeline.Restore(invalid));
        Assert.Equal(before, timeline.CaptureSnapshot());
    }

    [Fact]
    public void ExactDeadlineFiresOnlyAtOrAfterDueTimeWithoutDuplicates()
    {
        var timeline = new SimulationTimeline();
        var scheduler = new SimulationEventScheduler<SyntheticTask>();

        var deadline = SimulationTime.FromSeconds(5);
        var id = scheduler.ScheduleOnce(deadline, new SyntheticTask(Kind: 1, TargetId: 42));

        Assert.True(id.IsValid);
        Assert.Equal(1, scheduler.PendingCount);
        Assert.True(scheduler.TryPeekNextDueTime(out var nextDue));
        Assert.Equal(deadline, nextDue);

        var fired = new List<SimulationEvent<SyntheticTask>>();

        // One microsecond before the deadline: must not fire.
        timeline.Advance(SimulationTime.FromMicroseconds(deadline.Microseconds - 1));
        var before = scheduler.ProcessDue(timeline.CurrentTime, fired.Add);
        Assert.Equal(0, before.ProcessedCount);
        Assert.False(before.LimitReached);
        Assert.False(before.HasMoreDue);
        Assert.Empty(fired);
        Assert.True(scheduler.Contains(id));

        // Exact microsecond of the deadline: fires once with zero delay.
        timeline.Advance(SimulationTime.FromMicroseconds(1));
        var exact = scheduler.ProcessDue(timeline.CurrentTime, fired.Add);
        Assert.Equal(1, exact.ProcessedCount);
        Assert.False(exact.LimitReached);
        Assert.False(exact.HasMoreDue);
        Assert.Single(fired);
        Assert.Equal(id, fired[0].Id);
        Assert.Equal(deadline, fired[0].ScheduledAt);
        Assert.Equal(deadline, fired[0].DispatchedAt);
        Assert.Equal(SimulationTime.Zero, fired[0].Delay);
        Assert.Equal(1, fired[0].OccurrenceCount);
        Assert.Equal(0, fired[0].SkippedCount);
        Assert.Equal(new SyntheticTask(1, 42), fired[0].Payload);
        Assert.False(scheduler.Contains(id));
        Assert.Equal(0, scheduler.PendingCount);

        // Advancing past the deadline must not fire again.
        timeline.Advance(SimulationTime.FromSeconds(1));
        var after = scheduler.ProcessDue(timeline.CurrentTime, fired.Add);
        Assert.Equal(0, after.ProcessedCount);
        Assert.Single(fired);
    }

    [Fact]
    public void TieBreakingAtSameDeadlineIsStableByAscendingEventId()
    {
        var timeline = new SimulationTimeline();
        var scheduler = new SimulationEventScheduler<int>();

        var dueAt = SimulationTime.FromSeconds(10);
        var ids = new SimulationEventId[12];
        for (var i = 0; i < ids.Length; i++)
            ids[i] = scheduler.ScheduleOnce(dueAt, i);

        // Cancel a couple of middle events and schedule another at the same deadline.
        Assert.True(scheduler.Cancel(ids[3]));
        Assert.True(scheduler.Cancel(ids[8]));
        var extraId = scheduler.ScheduleOnce(dueAt, 99);

        timeline.Advance(dueAt);
        var order = new List<(SimulationEventId Id, int Payload)>();
        var result = scheduler.ProcessDue(timeline.CurrentTime, ev => order.Add((ev.Id, ev.Payload)));

        Assert.Equal(11, result.ProcessedCount);
        Assert.Equal(
            [
                (ids[0], 0), (ids[1], 1), (ids[2], 2), (ids[4], 4), (ids[5], 5),
                (ids[6], 6), (ids[7], 7), (ids[9], 9), (ids[10], 10), (ids[11], 11),
                (extraId, 99),
            ],
            order);
    }

    [Fact]
    public void PauseBlocksAdvanceAndFrameStepIntegrationWhilePreservingFractionalAccuracy()
    {
        var clock = new SimulationClock(fixedStepSeconds: 1.0 / 60.0);
        var timeline = new SimulationTimeline();

        // 60 fixed steps at 1/60s should advance by exactly 1,000,000 us with zero cumulative drift.
        for (var i = 0; i < 60; i++)
        {
            var step = clock.Advance(1.0 / 60.0, pauseSimulation: false);
            timeline.AdvanceFrom(in step);
        }
        Assert.Equal(SimulationTime.FromSeconds(1), timeline.CurrentTime);

        // Timeline pause blocks Advance, AdvanceSeconds, AdvanceFrom, and default FastForward.
        timeline.Pause();
        Assert.True(timeline.IsPaused);
        Assert.Equal(SimulationTime.Zero, timeline.Advance(SimulationTime.FromSeconds(5)));
        Assert.Equal(SimulationTime.Zero, timeline.AdvanceSeconds(2.5));
        var runningStep = clock.Advance(1.0 / 60.0, pauseSimulation: false);
        Assert.Equal(SimulationTime.Zero, timeline.AdvanceFrom(in runningStep));
        Assert.Equal(SimulationTime.Zero, timeline.FastForward(SimulationTime.FromMinutes(10)));
        Assert.Equal(SimulationTime.FromSeconds(1), timeline.CurrentTime);

        // Explicit allowWhilePaused permits fast-forward while keeping IsPaused true.
        Assert.Equal(
            SimulationTime.FromMinutes(10),
            timeline.FastForward(SimulationTime.FromMinutes(10), allowWhilePaused: true));
        Assert.True(timeline.IsPaused);
        Assert.Equal(SimulationTime.FromSeconds(601), timeline.CurrentTime);

        // Clock pause also prevents AdvanceFrom even after timeline resumes.
        timeline.Resume();
        var pausedStep = clock.Advance(1.0 / 60.0, pauseSimulation: true);
        Assert.Equal(SimulationTime.Zero, timeline.AdvanceFrom(in pausedStep));
        Assert.Equal(SimulationTime.FromSeconds(601), timeline.CurrentTime);
    }

    [Fact]
    public void CancellationDuringProcessingStopsPeerAndSelfRecurringEvents()
    {
        var timeline = new SimulationTimeline();
        var scheduler = new SimulationEventScheduler<string>();

        var dueAt = SimulationTime.FromSeconds(2);
        SimulationEventId cancelledPeerId = default;
        SimulationEventId selfCancellingRecurringId = default;
        SimulationEventId survivorId = default;

        var triggerId = scheduler.ScheduleOnce(dueAt, "trigger");
        cancelledPeerId = scheduler.ScheduleOnce(dueAt, "peer-to-cancel");
        selfCancellingRecurringId = scheduler.ScheduleRecurring(
            firstDueAt: dueAt,
            interval: SimulationTime.FromSeconds(1),
            payload: "self-cancel-recurring",
            backlogPolicy: SimulationEventBacklogPolicy.FireAll);
        survivorId = scheduler.ScheduleOnce(dueAt, "survivor");

        // Advance past multiple intervals of the recurring event so backlog would otherwise fire repeatedly.
        timeline.Advance(SimulationTime.FromSeconds(6));

        var fired = new List<string>();
        var result = scheduler.ProcessDue(timeline.CurrentTime, ev =>
        {
            fired.Add(ev.Payload);
            if (ev.Id == triggerId)
            {
                // Cancelling already-dispatched one-shot returns false; cancelling pending peer returns true.
                Assert.False(scheduler.Cancel(triggerId));
                Assert.True(scheduler.Cancel(cancelledPeerId));
            }
            else if (ev.Id == selfCancellingRecurringId)
            {
                // Recurring event was rescheduled before dispatch, so self-cancellation removes all remaining backlog.
                Assert.True(scheduler.Contains(selfCancellingRecurringId));
                Assert.True(scheduler.Cancel(selfCancellingRecurringId));
                Assert.False(scheduler.Contains(selfCancellingRecurringId));
            }
        });

        Assert.Equal(3, result.ProcessedCount);
        Assert.False(result.LimitReached);
        Assert.False(result.HasMoreDue);
        Assert.Equal(["trigger", "self-cancel-recurring", "survivor"], fired);
        Assert.Equal(0, scheduler.PendingCount);
        Assert.False(scheduler.Contains(cancelledPeerId));
        Assert.False(scheduler.Contains(survivorId));
    }

    [Fact]
    public void StepLimitBoundsProcessingPerCallAndDrainsDeterministically()
    {
        var timeline = new SimulationTimeline();
        var scheduler = new SimulationEventScheduler<int>();

        for (var i = 0; i < 5; i++)
            scheduler.ScheduleOnce(SimulationTime.FromSeconds(1 + i), i);

        timeline.Advance(SimulationTime.FromSeconds(10));

        var fired = new List<int>();

        // Zero budget processes nothing and reports remaining due work.
        var zeroBudget = scheduler.ProcessDue(timeline.CurrentTime, ev => fired.Add(ev.Payload), maxEvents: 0);
        Assert.Equal(0, zeroBudget.ProcessedCount);
        Assert.True(zeroBudget.LimitReached);
        Assert.True(zeroBudget.HasMoreDue);
        Assert.Empty(fired);

        // Process 2 at a time.
        var batch1 = scheduler.ProcessDue(timeline.CurrentTime, ev => fired.Add(ev.Payload), maxEvents: 2);
        Assert.Equal(2, batch1.ProcessedCount);
        Assert.True(batch1.LimitReached);
        Assert.True(batch1.HasMoreDue);

        var batch2 = scheduler.ProcessDue(timeline.CurrentTime, ev => fired.Add(ev.Payload), maxEvents: 2);
        Assert.Equal(2, batch2.ProcessedCount);
        Assert.True(batch2.LimitReached);
        Assert.True(batch2.HasMoreDue);

        var batch3 = scheduler.ProcessDue(timeline.CurrentTime, ev => fired.Add(ev.Payload), maxEvents: 2);
        Assert.Equal(1, batch3.ProcessedCount);
        Assert.False(batch3.LimitReached);
        Assert.False(batch3.HasMoreDue);

        Assert.Equal([0, 1, 2, 3, 4], fired);
    }

    [Fact]
    public void EightHourFastForwardProcessesEventsWithoutRepeatingFixedPhysicsSteps()
    {
        var physicsSubsystem = new CountingFixedStepSubsystem();
        using var host = new GameHostBuilder()
            .AddSubsystem(physicsSubsystem)
            .Build();
        host.Initialize();

        var timeline = new SimulationTimeline();
        var scheduler = new SimulationEventScheduler<string>();

        var oneShotAt3Hours = scheduler.ScheduleOnce(SimulationTime.FromHours(3), "arrival");
        var hourlyCoalesced = scheduler.ScheduleRecurring(
            SimulationTime.FromHours(1),
            SimulationTime.FromHours(1),
            "hourly-tick",
            SimulationEventBacklogPolicy.Coalesce);

        // Run 60 normal frames (1 simulated second) through GameHost.
        for (var i = 0; i < 60; i++)
        {
            var frameStep = host.StepFrame(1.0 / 60.0);
            timeline.AdvanceFrom(in frameStep);
        }

        Assert.Equal(60, physicsSubsystem.FixedStepCount);
        Assert.Equal(SimulationTime.FromSeconds(1), timeline.CurrentTime);

        // Jump forward 8 hours directly on the simulation timeline without stepping fixed physics.
        var physicsStepsBeforeJump = physicsSubsystem.FixedStepCount;
        var appliedJump = timeline.FastForward(SimulationTime.FromHours(8));

        Assert.Equal(SimulationTime.FromHours(8), appliedJump);
        Assert.Equal(physicsStepsBeforeJump, physicsSubsystem.FixedStepCount);
        Assert.Equal(SimulationTime.FromHours(8) + SimulationTime.FromSeconds(1), timeline.CurrentTime);

        var events = new List<SimulationEvent<string>>();
        var result = scheduler.ProcessDue(timeline.CurrentTime, events.Add);

        Assert.Equal(2, result.ProcessedCount);
        Assert.Equal(hourlyCoalesced, events[0].Id);
        Assert.Equal(SimulationTime.FromHours(1), events[0].ScheduledAt);
        Assert.Equal(8, events[0].OccurrenceCount);
        Assert.Equal(0, events[0].SkippedCount);

        Assert.Equal(oneShotAt3Hours, events[1].Id);
        Assert.Equal(SimulationTime.FromHours(3), events[1].ScheduledAt);
        Assert.Equal(1, events[1].OccurrenceCount);

        // Next hourly tick stays phase-aligned at hour 9.
        Assert.True(scheduler.TryGetPending(hourlyCoalesced, out var nextHourly));
        Assert.Equal(SimulationTime.FromHours(9), nextHourly.DueAt);
        Assert.Equal(physicsStepsBeforeJump, physicsSubsystem.FixedStepCount);
    }

    [Fact]
    public void AccumulatedBacklogHonorsEachConsumerSelectedPolicy()
    {
        var timeline = new SimulationTimeline();
        var scheduler = new SimulationEventScheduler<string>();

        var firstDue = SimulationTime.FromHours(1);
        var interval = SimulationTime.FromHours(1);

        var fireAllId = scheduler.ScheduleRecurring(firstDue, interval, "fire-all", SimulationEventBacklogPolicy.FireAll);
        var coalesceId = scheduler.ScheduleRecurring(firstDue, interval, "coalesce", SimulationEventBacklogPolicy.Coalesce);
        var skipLatestId = scheduler.ScheduleRecurring(firstDue, interval, "skip-latest", SimulationEventBacklogPolicy.SkipToLatest);
        var fromNowId = scheduler.ScheduleRecurring(firstDue, interval, "from-now", SimulationEventBacklogPolicy.RescheduleFromNow);
        var midOneShotId = scheduler.ScheduleOnce(SimulationTime.FromHours(3) + SimulationTime.FromMinutes(30), "mid-oneshot");

        // Jump to 8h 30m: 8 hourly occurrences are overdue (1h..8h), plus the 3h30m one-shot.
        var now = SimulationTime.FromHours(8) + SimulationTime.FromMinutes(30);
        timeline.FastForward(now);

        var dispatched = new List<SimulationEvent<string>>();
        var result = scheduler.ProcessDue(timeline.CurrentTime, dispatched.Add);

        // 8 FireAll + 1 Coalesce + 1 SkipToLatest + 1 RescheduleFromNow + 1 one-shot = 12 dispatches.
        Assert.Equal(12, result.ProcessedCount);
        Assert.False(result.HasMoreDue);

        var fireAllEvents = dispatched.Where(e => e.Id == fireAllId).ToList();
        Assert.Equal(8, fireAllEvents.Count);
        for (var i = 0; i < 8; i++)
        {
            Assert.Equal(SimulationTime.FromHours(i + 1), fireAllEvents[i].ScheduledAt);
            Assert.Equal(now, fireAllEvents[i].DispatchedAt);
            Assert.Equal(1, fireAllEvents[i].OccurrenceCount);
            Assert.Equal(0, fireAllEvents[i].SkippedCount);
        }

        // Verify chronological interleaving: 3h30m one-shot fires between FireAll(3h) and FireAll(4h).
        var index3h = dispatched.FindIndex(e => e.Id == fireAllId && e.ScheduledAt == SimulationTime.FromHours(3));
        var indexMid = dispatched.FindIndex(e => e.Id == midOneShotId);
        var index4h = dispatched.FindIndex(e => e.Id == fireAllId && e.ScheduledAt == SimulationTime.FromHours(4));
        Assert.True(index3h < indexMid && indexMid < index4h);

        var coalesced = Assert.Single(dispatched, e => e.Id == coalesceId);
        Assert.Equal(SimulationTime.FromHours(1), coalesced.ScheduledAt);
        Assert.Equal(now, coalesced.DispatchedAt);
        Assert.Equal(8, coalesced.OccurrenceCount);
        Assert.Equal(0, coalesced.SkippedCount);

        var skipped = Assert.Single(dispatched, e => e.Id == skipLatestId);
        Assert.Equal(SimulationTime.FromHours(8), skipped.ScheduledAt);
        Assert.Equal(now, skipped.DispatchedAt);
        Assert.Equal(1, skipped.OccurrenceCount);
        Assert.Equal(7, skipped.SkippedCount);

        var fromNow = Assert.Single(dispatched, e => e.Id == fromNowId);
        Assert.Equal(SimulationTime.FromHours(1), fromNow.ScheduledAt);
        Assert.Equal(now, fromNow.DispatchedAt);
        Assert.Equal(1, fromNow.OccurrenceCount);
        Assert.Equal(7, fromNow.SkippedCount);

        // Next due times: phase-aligned policies schedule at 9h; RescheduleFromNow schedules at 9h 30m.
        Assert.True(scheduler.TryGetPending(fireAllId, out var nextFireAll));
        Assert.Equal(SimulationTime.FromHours(9), nextFireAll.DueAt);

        Assert.True(scheduler.TryGetPending(coalesceId, out var nextCoalesce));
        Assert.Equal(SimulationTime.FromHours(9), nextCoalesce.DueAt);

        Assert.True(scheduler.TryGetPending(skipLatestId, out var nextSkip));
        Assert.Equal(SimulationTime.FromHours(9), nextSkip.DueAt);

        Assert.True(scheduler.TryGetPending(fromNowId, out var nextFromNow));
        Assert.Equal(SimulationTime.FromHours(9) + SimulationTime.FromMinutes(30), nextFromNow.DueAt);
    }

    [Fact]
    public void SnapshotAndRestorePreserveDeadlinesAndIdsWithoutDelegatesOrDuplication()
    {
        var timeline = new SimulationTimeline();
        var scheduler = new SimulationEventScheduler<SyntheticTask>();

        var firedBeforeSaveId = scheduler.ScheduleOnce(SimulationTime.FromSeconds(5), new SyntheticTask(1, 100));
        var pendingOneShotId = scheduler.ScheduleOnce(SimulationTime.FromSeconds(20), new SyntheticTask(2, 200));
        var recurringId = scheduler.ScheduleRecurring(
            firstDueAt: SimulationTime.FromSeconds(10),
            interval: SimulationTime.FromSeconds(10),
            payload: new SyntheticTask(3, 300),
            backlogPolicy: SimulationEventBacklogPolicy.Coalesce);

        // Advance to 12s: firedBeforeSaveId (5s) and first occurrence of recurringId (10s) fire.
        timeline.Advance(SimulationTime.FromSeconds(12));
        var beforeSave = new List<SimulationEvent<SyntheticTask>>();
        scheduler.ProcessDue(timeline.CurrentTime, beforeSave.Add);
        Assert.Equal(2, beforeSave.Count);
        Assert.Equal(firedBeforeSaveId, beforeSave[0].Id);
        Assert.Equal(recurringId, beforeSave[1].Id);

        // Capture delegate-free snapshots and round-trip through raw binary storage.
        timeline.AdvanceSeconds(0.0000006);
        var timelineSnap = timeline.CaptureSnapshot();
        var schedulerSnap = scheduler.CaptureSnapshot();
        var bytes = SerializeState(in timelineSnap, in schedulerSnap);
        var (restoredTimelineSnap, restoredNextId, restoredEvents) = DeserializeState(bytes);

        // Shuffle restored events to prove canonical ordering does not depend on input order.
        Array.Reverse(restoredEvents);

        var restoredTimeline = new SimulationTimeline();
        restoredTimeline.Restore(in restoredTimelineSnap);

        var restoredScheduler = new SimulationEventScheduler<SyntheticTask>();
        restoredScheduler.Restore(restoredNextId, restoredEvents);

        Assert.Equal(timelineSnap, restoredTimeline.CaptureSnapshot());
        Assert.Equal(scheduler.NextEventId, restoredScheduler.NextEventId);
        Assert.False(restoredScheduler.Contains(firedBeforeSaveId));
        Assert.True(restoredScheduler.TryGetPending(pendingOneShotId, out var pendingOneShot));
        Assert.Equal(SimulationTime.FromSeconds(20), pendingOneShot.DueAt);
        Assert.True(restoredScheduler.TryGetPending(recurringId, out var pendingRecurring));
        Assert.Equal(SimulationTime.FromSeconds(20), pendingRecurring.DueAt);
        Assert.Equal(SimulationEventBacklogPolicy.Coalesce, pendingRecurring.BacklogPolicy);

        // Newly scheduled event after restore must not collide with any restored ID.
        var postRestoreId = restoredScheduler.ScheduleOnce(SimulationTime.FromSeconds(20), new SyntheticTask(4, 400));
        Assert.True(postRestoreId.Value >= restoredNextId);

        // Advance to 20s: pendingOneShot (id=2), recurringId (id=3), and postRestoreId (id=4) fire in stable ID order.
        restoredTimeline.Advance(SimulationTime.FromSeconds(8));
        var afterRestore = new List<SimulationEvent<SyntheticTask>>();
        restoredScheduler.ProcessDue(restoredTimeline.CurrentTime, afterRestore.Add);

        Assert.Equal(3, afterRestore.Count);
        Assert.Equal(pendingOneShotId, afterRestore[0].Id);
        Assert.Equal(recurringId, afterRestore[1].Id);
        Assert.Equal(postRestoreId, afterRestore[2].Id);
        Assert.DoesNotContain(afterRestore, e => e.Id == firedBeforeSaveId);
    }

    [Fact]
    public void InvalidRestoreDataIsRejectedAtomicallyWithoutMutatingExistingState()
    {
        var scheduler = new SimulationEventScheduler<int>();
        var existingId = scheduler.ScheduleOnce(SimulationTime.FromSeconds(10), 77);
        var originalNextId = scheduler.NextEventId;

        var duplicateEntries = new[]
        {
            new ScheduledSimulationEvent<int>(new SimulationEventId(5), SimulationTime.FromSeconds(1), SimulationTime.Zero, SimulationEventBacklogPolicy.FireAll, 1),
            new ScheduledSimulationEvent<int>(new SimulationEventId(5), SimulationTime.FromSeconds(2), SimulationTime.Zero, SimulationEventBacklogPolicy.FireAll, 2),
        };
        Assert.Throws<ArgumentException>(() => scheduler.Restore(nextEventId: 10, duplicateEntries));

        var collidingNextIdEntries = new[]
        {
            new ScheduledSimulationEvent<int>(new SimulationEventId(5), SimulationTime.FromSeconds(1), SimulationTime.Zero, SimulationEventBacklogPolicy.FireAll, 1),
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => scheduler.Restore(nextEventId: 5, collidingNextIdEntries));

        // Existing state must remain completely intact after rejected restores.
        Assert.Equal(1, scheduler.PendingCount);
        Assert.Equal(originalNextId, scheduler.NextEventId);
        Assert.True(scheduler.Contains(existingId));
    }

    [Fact]
    public void WarmedTimelineAndSchedulerAllocateZeroBytesPerStep()
    {
        var timeline = new SimulationTimeline();
        var scheduler = new SimulationEventScheduler<int>(initialCapacity: 64);
        var sink = new CounterSink();
        Action<CounterSink, SimulationEvent<int>> handler = static (state, ev) => state.Count += ev.Payload;

        // Warm up internal buffers, dictionary slots, and cached static delegate.
        for (var i = 0; i < 64; i++)
        {
            var id = scheduler.ScheduleAfter(timeline.CurrentTime, SimulationTime.FromMilliseconds(16), i);
            if ((i & 1) == 0)
                scheduler.Cancel(id);
        }
        timeline.Advance(SimulationTime.FromMilliseconds(32));
        scheduler.ProcessDue(timeline.CurrentTime, sink, handler);

        var step = SimulationTime.FromMilliseconds(16);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 2_000; i++)
        {
            var firedId = scheduler.ScheduleAfter(timeline.CurrentTime, step, 1);
            var cancelledId = scheduler.ScheduleAfter(timeline.CurrentTime, SimulationTime.FromMilliseconds(32), 2);
            scheduler.Cancel(cancelledId);
            timeline.Advance(step);
            var res = scheduler.ProcessDue(timeline.CurrentTime, sink, handler);
            if (res.ProcessedCount != 1 || scheduler.Contains(firedId))
                throw new InvalidOperationException("Unexpected scheduler state during steady-state allocation check.");
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.True(sink.Count >= 2_000);
    }

    private static byte[] SerializeState(
        in SimulationTimelineSnapshot timeline,
        in SimulationEventSchedulerSnapshot<SyntheticTask> scheduler)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(timeline.CurrentTime.Microseconds);
            writer.Write(timeline.IsPaused);
            writer.Write(timeline.FractionalMicroseconds);
            writer.Write(scheduler.NextEventId);
            writer.Write(scheduler.PendingCount);
            foreach (var item in scheduler.PendingEvents)
            {
                writer.Write(item.Id.Value);
                writer.Write(item.DueAt.Microseconds);
                writer.Write(item.Interval.Microseconds);
                writer.Write((byte)item.BacklogPolicy);
                writer.Write(item.Payload.Kind);
                writer.Write(item.Payload.TargetId);
            }
        }
        return stream.ToArray();
    }

    private static (SimulationTimelineSnapshot Timeline, ulong NextEventId, ScheduledSimulationEvent<SyntheticTask>[] Events) DeserializeState(byte[] data)
    {
        using var stream = new MemoryStream(data, writable: false);
        using var reader = new BinaryReader(stream);
        var timeline = new SimulationTimelineSnapshot(
            SimulationTime.FromMicroseconds(reader.ReadInt64()),
            reader.ReadBoolean(),
            reader.ReadDouble());
        var nextEventId = reader.ReadUInt64();
        var count = reader.ReadInt32();
        var events = new ScheduledSimulationEvent<SyntheticTask>[count];
        for (var i = 0; i < count; i++)
        {
            var id = new SimulationEventId(reader.ReadUInt64());
            var dueAt = SimulationTime.FromMicroseconds(reader.ReadInt64());
            var interval = SimulationTime.FromMicroseconds(reader.ReadInt64());
            var policy = (SimulationEventBacklogPolicy)reader.ReadByte();
            var payload = new SyntheticTask(reader.ReadInt32(), reader.ReadInt32());
            events[i] = new ScheduledSimulationEvent<SyntheticTask>(id, dueAt, interval, policy, payload);
        }
        return (timeline, nextEventId, events);
    }

    private sealed class CounterSink
    {
        public int Count;
    }

    private sealed class CountingFixedStepSubsystem : GameSubsystem
    {
        public int FixedStepCount { get; private set; }
        protected override void OnFixedUpdate(in FixedStepContext context) => FixedStepCount++;
    }
}
