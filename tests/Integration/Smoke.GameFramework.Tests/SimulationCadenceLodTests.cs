using Smoke.Core;
using Smoke.World;
using Xunit;

namespace Smoke.GameFramework.Tests;

public sealed class SimulationCadenceLodTests
{
    private static readonly SimulationCadencePolicy TestPolicy = new(
        fullThreshold: 0.75f,
        reducedThreshold: 0.40f,
        coarseThreshold: 0.10f,
        hysteresis: 0.05f,
        fullInterval: 1,
        reducedInterval: 2,
        coarseInterval: 4);

    [Fact]
    public void PolicyRejectsInvalidThresholdsHysteresisAndIntervals()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimulationCadencePolicy(float.NaN, 0.4f, 0.1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimulationCadencePolicy(0.4f, 0.4f, 0.1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimulationCadencePolicy(0.75f, 0.1f, 0.1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimulationCadencePolicy(0.75f, 0.4f, 0.1f, hysteresis: -0.01f));
        // Half-band between 0.40 and 0.10 is 0.15; hysteresis >= 0.15 must throw.
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimulationCadencePolicy(0.75f, 0.4f, 0.1f, hysteresis: 0.15f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimulationCadencePolicy(0.75f, 0.4f, 0.1f, fullInterval: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimulationCadencePolicy(0.75f, 0.4f, 0.1f, fullInterval: 2, reducedInterval: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimulationCadencePolicy(0.75f, 0.4f, 0.1f, fullInterval: 1, reducedInterval: 4, coarseInterval: 2));
    }

    [Fact]
    public void CadenceSelectionRespectsTiersAndNeverMutatesSimulationTimeline()
    {
        var timeline = new SimulationTimeline();
        timeline.AdvanceSeconds(1.0 / 60.0); // non-zero FractionalMicroseconds
        var scheduler = new SimulationCadenceScheduler(capacity: 8, TestPolicy);

        var snapBeforeRegister = timeline.CaptureSnapshot();
        var full = scheduler.Register(0.90f, timeline, userData: 1);
        var reduced = scheduler.Register(0.55f, timeline, userData: 2);
        var coarse = scheduler.Register(0.20f, timeline, userData: 3);
        var suspended = scheduler.Register(0.05f, timeline, userData: 4);
        Assert.Equal(snapBeforeRegister, timeline.CaptureSnapshot());

        var counts = new Dictionary<ulong, int> { [1] = 0, [2] = 0, [3] = 0, [4] = 0 };
        var stepDelta = SimulationTime.FromMilliseconds(16);

        for (var s = 1; s <= 12; s++)
        {
            timeline.Advance(stepDelta);
            var snapBeforeStep = timeline.CaptureSnapshot();
            var result = scheduler.Step(timeline, maxUpdates: 16);
            Assert.Equal(snapBeforeStep, timeline.CaptureSnapshot());

            Assert.Equal((ulong)s, result.StepNumber);
            Assert.Equal(4, result.ActiveCount);
            Assert.Equal(1, result.SuspendedCount);
            Assert.Equal(0, result.DeferredCount);
            Assert.Equal(result.EligibleCount, result.ExecutedCount);
            Assert.False(result.WasPaused);

            foreach (ref readonly var dispatch in scheduler.LastDispatches)
            {
                counts[dispatch.UserData]++;
                if (s == 1)
                {
                    Assert.True(dispatch.IsFirstExecution);
                    Assert.False(dispatch.IsResumedFromSuspension);
                    Assert.Equal(stepDelta, dispatch.ElapsedSinceLastExecution);
                }
                else
                {
                    Assert.False(dispatch.IsFirstExecution);
                    Assert.Equal(
                        SimulationTime.FromMicroseconds(stepDelta.Microseconds * dispatch.Interval),
                        dispatch.ElapsedSinceLastExecution);
                }
            }
        }

        // Step 1 executes all 3 active tiers; then intervals 1, 2, 4 over steps 2..12:
        // Full (1): 1,2,3,4,5,6,7,8,9,10,11,12 => 12
        // Reduced (2): 1,3,5,7,9,11 => 6
        // Coarse (4): 1,5,9 => 3
        // Suspended: 0
        Assert.Equal(12, counts[1]);
        Assert.Equal(6, counts[2]);
        Assert.Equal(3, counts[3]);
        Assert.Equal(0, counts[4]);
        Assert.Equal(21, scheduler.TotalExecutedUpdates);
        Assert.Equal(0, scheduler.TotalDeferredUpdates);

        Assert.True(scheduler.TryGetState(full, out var fullState));
        Assert.Equal(SimulationCadenceTier.Full, fullState.Tier);
        Assert.Equal(12, fullState.TotalExecutions);
        Assert.True(scheduler.TryGetState(reduced, out var reducedState));
        Assert.Equal(SimulationCadenceTier.Reduced, reducedState.Tier);
        Assert.True(scheduler.TryGetState(coarse, out var coarseState));
        Assert.Equal(SimulationCadenceTier.Coarse, coarseState.Tier);
        Assert.True(scheduler.TryGetState(suspended, out var suspendedState));
        Assert.Equal(SimulationCadenceTier.Suspended, suspendedState.Tier);
        Assert.Equal(0, suspendedState.Interval);
        Assert.Equal(0, suspendedState.TotalExecutions);
    }

    [Fact]
    public void HysteresisPreventsOscillationAtAllTierBoundaries()
    {
        var timeline = new SimulationTimeline();
        var scheduler = new SimulationCadenceScheduler(capacity: 4, TestPolicy);

        // Full/Reduced boundary at 0.75 +/- 0.05 => [0.70, 0.80]
        var handle = scheduler.Register(0.85f, timeline, userData: 10);
        Assert.True(scheduler.TryGetState(handle, out var state));
        Assert.Equal(SimulationCadenceTier.Full, state.Tier);

        float[] fullBoundaryNoise = [0.74f, 0.71f, 0.79f, 0.70f, 0.76f, 0.72f];
        foreach (var r in fullBoundaryNoise)
        {
            Assert.True(scheduler.SetRelevance(handle, r));
            Assert.True(scheduler.TryGetState(handle, out state));
            Assert.Equal(SimulationCadenceTier.Full, state.Tier);
        }

        // Cross below 0.70 -> Reduced
        Assert.True(scheduler.SetRelevance(handle, 0.69f));
        Assert.True(scheduler.TryGetState(handle, out state));
        Assert.Equal(SimulationCadenceTier.Reduced, state.Tier);

        // Oscillate inside [0.70, 0.799] -> must stay Reduced
        foreach (var r in new[] { 0.75f, 0.79f, 0.71f, 0.799f, 0.36f, 0.44f })
        {
            Assert.True(scheduler.SetRelevance(handle, r));
            Assert.True(scheduler.TryGetState(handle, out state));
            Assert.Equal(SimulationCadenceTier.Reduced, state.Tier);
        }

        // Cross below 0.35 -> Coarse
        Assert.True(scheduler.SetRelevance(handle, 0.34f));
        Assert.True(scheduler.TryGetState(handle, out state));
        Assert.Equal(SimulationCadenceTier.Coarse, state.Tier);

        // Oscillate around suspension boundary 0.10 +/- 0.05 => [0.05, 0.15] -> must stay Coarse
        foreach (var r in new[] { 0.09f, 0.05f, 0.14f, 0.06f, 0.12f })
        {
            Assert.True(scheduler.SetRelevance(handle, r));
            Assert.True(scheduler.TryGetState(handle, out state));
            Assert.Equal(SimulationCadenceTier.Coarse, state.Tier);
        }

        // Cross below 0.05 -> Suspended
        Assert.True(scheduler.SetRelevance(handle, 0.04f));
        Assert.True(scheduler.TryGetState(handle, out state));
        Assert.Equal(SimulationCadenceTier.Suspended, state.Tier);

        // Oscillate inside [0.05, 0.149] -> must stay Suspended
        foreach (var r in new[] { 0.10f, 0.14f, 0.06f, 0.149f })
        {
            Assert.True(scheduler.SetRelevance(handle, r));
            Assert.True(scheduler.TryGetState(handle, out state));
            Assert.Equal(SimulationCadenceTier.Suspended, state.Tier);
        }

        // Cross >= 0.15 -> resumes to Coarse
        Assert.True(scheduler.SetRelevance(handle, 0.15f));
        Assert.True(scheduler.TryGetState(handle, out state));
        Assert.Equal(SimulationCadenceTier.Coarse, state.Tier);
        Assert.True(state.IsPendingResume);
    }

    [Fact]
    public void ZeroBudgetDefersAllEligibleWithoutCountingSuspendedAndPreservesElapsedTime()
    {
        var timeline = new SimulationTimeline();
        var scheduler = new SimulationCadenceScheduler(capacity: 8, TestPolicy);

        var a = scheduler.Register(0.90f, timeline, userData: 1);
        var b = scheduler.Register(0.50f, timeline, userData: 2);
        var c = scheduler.Register(0.02f, timeline, userData: 3); // Suspended

        var dt = SimulationTime.FromMilliseconds(20);
        for (var i = 0; i < 3; i++)
        {
            timeline.Advance(dt);
            var step = scheduler.Step(timeline, maxUpdates: 0);
            Assert.Equal(3, step.ActiveCount);
            Assert.Equal(2, step.EligibleCount);
            Assert.Equal(0, step.ExecutedCount);
            Assert.Equal(2, step.DeferredCount);
            Assert.Equal(1, step.SuspendedCount);
            Assert.True(scheduler.LastDispatches.IsEmpty);
        }

        Assert.Equal(0, scheduler.TotalExecutedUpdates);
        Assert.Equal(6, scheduler.TotalDeferredUpdates);

        Assert.True(scheduler.TryGetState(a, out var stateA));
        Assert.Equal(3, stateA.DeferredSteps);
        Assert.Equal(SimulationTime.Zero, stateA.LastExecutedAt);

        Assert.True(scheduler.TryGetState(c, out var stateC));
        Assert.Equal(0, stateC.DeferredSteps);
        Assert.Equal(0, stateC.TotalDeferrals);

        // Now grant budget: both execute with full 80ms elapsed since registration and DeferredSteps == 3.
        timeline.Advance(dt);
        var admitted = scheduler.Step(timeline, maxUpdates: 4);
        Assert.Equal(2, admitted.ExecutedCount);
        Assert.Equal(0, admitted.DeferredCount);
        Assert.Equal(2, scheduler.LastDispatches.Length);

        var expectedElapsed = SimulationTime.FromMilliseconds(80);
        foreach (ref readonly var d in scheduler.LastDispatches)
        {
            Assert.True(d.IsFirstExecution);
            Assert.False(d.IsResumedFromSuspension);
            Assert.Equal(3, d.DeferredSteps);
            Assert.Equal(expectedElapsed, d.ElapsedSinceLastExecution);
        }

        Assert.True(scheduler.TryGetState(b, out var stateB));
        Assert.Equal(0, stateB.DeferredSteps);
        Assert.Equal(timeline.CurrentTime, stateB.LastExecutedAt);
    }

    [Fact]
    public void SuspensionAndResumptionPreserveElapsedTimeSinceLastRealExecution()
    {
        var timeline = new SimulationTimeline();
        var scheduler = new SimulationCadenceScheduler(capacity: 4, TestPolicy);

        var active = scheduler.Register(0.90f, timeline, userData: 100);
        var initiallySuspended = scheduler.Register(0.01f, timeline, userData: 200);

        // Execute active once at t = 100ms
        timeline.Advance(SimulationTime.FromMilliseconds(100));
        var s1 = scheduler.Step(timeline, maxUpdates: 4);
        Assert.Equal(1, s1.ExecutedCount);
        Assert.Equal(1, s1.SuspendedCount);
        Assert.Equal(100UL, scheduler.LastDispatches[0].UserData);

        // Suspend active entity, then fast-forward 10 minutes
        Assert.True(scheduler.SetRelevance(active, 0.0f));
        timeline.FastForward(SimulationTime.FromMinutes(10));

        // Steps while both are suspended execute nothing and defer nothing
        var s2 = scheduler.Step(timeline, maxUpdates: 4);
        Assert.Equal(0, s2.EligibleCount);
        Assert.Equal(0, s2.ExecutedCount);
        Assert.Equal(0, s2.DeferredCount);
        Assert.Equal(2, s2.SuspendedCount);

        // Resume both, but apply tight budget = 1 so second is deferred by 1 step
        Assert.True(scheduler.SetRelevance(active, 0.85f));
        Assert.True(scheduler.SetRelevance(initiallySuspended, 0.25f));

        timeline.Advance(SimulationTime.FromSeconds(2));
        var s3 = scheduler.Step(timeline, maxUpdates: 1);
        Assert.Equal(2, s3.EligibleCount);
        Assert.Equal(1, s3.ExecutedCount);
        Assert.Equal(1, s3.DeferredCount);
        Assert.Equal(0, s3.SuspendedCount);

        var firstDispatch = scheduler.LastDispatches[0];
        Assert.Equal(100UL, firstDispatch.UserData);
        Assert.False(firstDispatch.IsFirstExecution);
        Assert.True(firstDispatch.IsResumedFromSuspension);
        Assert.Equal(SimulationTime.FromMinutes(10) + SimulationTime.FromSeconds(2), firstDispatch.ElapsedSinceLastExecution);

        // Next step: initiallySuspended was deferred 1 step, so it runs first (DeferredSteps=1 > 0)
        timeline.Advance(SimulationTime.FromSeconds(1));
        var s4 = scheduler.Step(timeline, maxUpdates: 1);
        Assert.Equal(1, s4.ExecutedCount);
        var secondDispatch = scheduler.LastDispatches[0];
        Assert.Equal(200UL, secondDispatch.UserData);
        Assert.True(secondDispatch.IsFirstExecution);
        Assert.True(secondDispatch.IsResumedFromSuspension);
        Assert.Equal(1, secondDispatch.DeferredSteps);
        Assert.Equal(
            SimulationTime.FromMilliseconds(100) + SimulationTime.FromMinutes(10) + SimulationTime.FromSeconds(3),
            secondDispatch.ElapsedSinceLastExecution);
    }

    [Fact]
    public void FairBudgetPreventsStarvationUnderFiniteLoadAndBreaksTiesDeterministically()
    {
        var timeline = new SimulationTimeline();
        var scheduler = new SimulationCadenceScheduler(capacity: 16, TestPolicy);

        // 8 Full entities + 2 Coarse entities under budget = 2 per step.
        // Without fairness, the 8 Full entities would starve the 2 Coarse entities forever.
        var handles = new SimulationLodHandle[10];
        for (var i = 0; i < 8; i++)
            handles[i] = scheduler.Register(0.90f, timeline, userData: (ulong)(i + 1));
        handles[8] = scheduler.Register(0.20f, timeline, userData: 9);
        handles[9] = scheduler.Register(0.20f, timeline, userData: 10);

        var executedCounts = new int[10];
        var maxWait = new int[10];
        var firstStepOrder = new List<ulong>();
        var dt = SimulationTime.FromMilliseconds(16);

        for (var step = 1; step <= 40; step++)
        {
            timeline.Advance(dt);
            var res = scheduler.Step(timeline, maxUpdates: 2);
            Assert.Equal(2, res.ExecutedCount);

            var seenThisStep = new HashSet<ulong>();
            foreach (ref readonly var d in scheduler.LastDispatches)
            {
                Assert.True(seenThisStep.Add(d.UserData), "No entity may execute twice in the same step.");
                var idx = (int)d.UserData - 1;
                executedCounts[idx]++;
                if (d.DeferredSteps > maxWait[idx])
                    maxWait[idx] = d.DeferredSteps;
                if (step == 1)
                    firstStepOrder.Add(d.UserData);
            }
        }

        // Tie-break on step 1: all DeferredSteps=0, Full > Coarse, equal relevance 0.90 -> RegistrationOrder 1, 2
        Assert.Equal([1UL, 2UL], firstStepOrder);

        // Every single entity (including the 2 Coarse entities) must have executed multiple times with bounded wait.
        for (var i = 0; i < 10; i++)
        {
            Assert.True(executedCounts[i] >= 5, $"Entity {i + 1} starved: only {executedCounts[i]} executions.");
            Assert.True(maxWait[i] <= 5, $"Entity {i + 1} waited {maxWait[i]} steps, exceeding ceil(10/2)=5.");
        }

        Assert.Equal(80, scheduler.TotalExecutedUpdates);
        Assert.True(scheduler.TotalDeferredUpdates > 0);
    }

    [Fact]
    public void IdenticalFixedStepSequenceProducesIdenticalResultsAcrossDistinctFrameGroupings()
    {
        static (List<SimulationCadenceStepResult> Steps, List<SimulationCadenceDispatch> Dispatches, long TotalExec, long TotalDef)
            RunWithFrameDeltas(double[] frameDeltas)
        {
            var clock = new SimulationClock(fixedStepSeconds: 1.0 / 60.0, maxCatchUpSteps: 5, maxFrameDeltaSeconds: 0.25);
            var timeline = new SimulationTimeline();
            var scheduler = new SimulationCadenceScheduler(capacity: 8, TestPolicy);

            var h1 = scheduler.Register(0.90f, timeline, userData: 1);
            var h2 = scheduler.Register(0.50f, timeline, userData: 2);
            var h3 = scheduler.Register(0.20f, timeline, userData: 3);
            var h4 = scheduler.Register(0.85f, timeline, userData: 4);
            var h5 = scheduler.Register(0.05f, timeline, userData: 5);

            var steps = new List<SimulationCadenceStepResult>();
            var dispatches = new List<SimulationCadenceDispatch>();
            var fixedStepsCompleted = 0;

            foreach (var dt in frameDeltas)
            {
                var frame = clock.Advance(dt, pauseSimulation: false);
                for (var s = 0; s < frame.FixedStepCount; s++)
                {
                    fixedStepsCompleted++;
                    timeline.AdvanceSeconds(frame.FixedStepSeconds);

                    // Deterministic relevance schedule tied strictly to fixed step number
                    if (fixedStepsCompleted == 10)
                        scheduler.SetRelevance(h5, 0.80f); // resume suspended
                    if (fixedStepsCompleted == 20)
                        scheduler.SetRelevance(h1, 0.02f); // suspend full
                    if (fixedStepsCompleted == 35)
                        scheduler.SetRelevance(h1, 0.90f); // resume full

                    var stepResult = scheduler.Step(timeline, maxUpdates: 2);
                    steps.Add(stepResult);
                    foreach (ref readonly var d in scheduler.LastDispatches)
                        dispatches.Add(d);
                }
            }

            Assert.Equal(60, fixedStepsCompleted);
            return (steps, dispatches, scheduler.TotalExecutedUpdates, scheduler.TotalDeferredUpdates);
        }

        // Grouping A: 60 frames, each exactly 1 fixed step (1/60s)
        var oneStepPerFrame = Enumerable.Repeat(1.0 / 60.0, 60).ToArray();

        // Grouping B: mix of 0-step frames (0.005s), 1-step frames, 2-step frames, and 3-step frames totaling 60 fixed steps
        var mixedFrames = new List<double>();
        for (var i = 0; i < 12; i++)
        {
            mixedFrames.Add(0.005);              // 0 steps (accumulates 0.005s)
            mixedFrames.Add(0.005);              // 0 steps (accumulates 0.010s)
            mixedFrames.Add(3.0 / 60.0 - 0.010); // 3 steps (exact 3/60s)
            mixedFrames.Add(0.0);                // 0 steps
            mixedFrames.Add(2.0 / 60.0);         // 2 steps (exact 2/60s)
        }

        var runA = RunWithFrameDeltas(oneStepPerFrame);
        var runB = RunWithFrameDeltas(mixedFrames.ToArray());

        Assert.Equal(runA.TotalExec, runB.TotalExec);
        Assert.Equal(runA.TotalDef, runB.TotalDef);
        Assert.Equal(runA.Steps, runB.Steps);
        Assert.Equal(runA.Dispatches, runB.Dispatches);
    }

    [Fact]
    public void RemovedEntityDoesNotLeakDeferralOrElapsedTimeToReusedSlot()
    {
        var timeline = new SimulationTimeline();
        var scheduler = new SimulationCadenceScheduler(capacity: 2, TestPolicy);

        var oldEntity = scheduler.Register(0.90f, timeline, userData: 1);
        var peer = scheduler.Register(0.90f, timeline, userData: 2);

        // Defer both entities for 4 steps under budget = 0
        for (var i = 0; i < 4; i++)
        {
            timeline.Advance(SimulationTime.FromMilliseconds(25));
            scheduler.Step(timeline, maxUpdates: 0);
        }

        Assert.True(scheduler.TryGetState(oldEntity, out var oldState));
        Assert.Equal(4, oldState.DeferredSteps);
        var oldSlotIndex = oldEntity.SlotIndex;

        // Unregister oldEntity; stale handle must be rejected everywhere
        Assert.True(scheduler.Unregister(oldEntity));
        Assert.False(scheduler.IsAlive(oldEntity));
        Assert.False(scheduler.Unregister(oldEntity));
        Assert.False(scheduler.SetRelevance(oldEntity, 0.5f));
        Assert.False(scheduler.TryGetState(oldEntity, out _));

        // Register newEntity: must reuse oldSlotIndex with new generation and clean state
        var newEntity = scheduler.Register(0.90f, timeline, userData: 3);
        Assert.Equal(oldSlotIndex, newEntity.SlotIndex);
        Assert.NotEqual(oldEntity.Generation, newEntity.Generation);
        Assert.True(scheduler.TryGetState(newEntity, out var newState));
        Assert.Equal(0, newState.DeferredSteps);
        Assert.Equal(0, newState.TotalDeferrals);
        Assert.Equal(0, newState.TotalExecutions);
        Assert.Equal(timeline.CurrentTime, newState.LastExecutedAt);
        Assert.False(newState.HasExecuted);

        // With budget = 1, peer (DeferredSteps = 4) MUST run before newEntity (DeferredSteps = 0)
        timeline.Advance(SimulationTime.FromMilliseconds(25));
        var step = scheduler.Step(timeline, maxUpdates: 1);
        Assert.Equal(1, step.ExecutedCount);
        Assert.Equal(1, step.DeferredCount);
        Assert.Equal(peer, scheduler.LastDispatches[0].Handle);
        Assert.Equal(SimulationTime.FromMilliseconds(125), scheduler.LastDispatches[0].ElapsedSinceLastExecution);

        // Next step: newEntity executes with elapsed time only since its own registration (50ms), NOT oldEntity's 150ms
        timeline.Advance(SimulationTime.FromMilliseconds(25));
        scheduler.Step(timeline, maxUpdates: 1);
        Assert.Equal(newEntity, scheduler.LastDispatches[0].Handle);
        Assert.True(scheduler.LastDispatches[0].IsFirstExecution);
        Assert.False(scheduler.LastDispatches[0].IsResumedFromSuspension);
        Assert.Equal(1, scheduler.LastDispatches[0].DeferredSteps);
        Assert.Equal(SimulationTime.FromMilliseconds(50), scheduler.LastDispatches[0].ElapsedSinceLastExecution);
    }

    [Fact]
    public void PausedTimelineDoesNotAdvanceStepsOrDeferWork()
    {
        var timeline = new SimulationTimeline();
        var scheduler = new SimulationCadenceScheduler(capacity: 4, TestPolicy);

        var handle = scheduler.Register(0.90f, timeline, userData: 7);
        timeline.Pause();

        var pausedResult = scheduler.Step(timeline, maxUpdates: 4);
        Assert.True(pausedResult.WasPaused);
        Assert.Equal(0UL, pausedResult.StepNumber);
        Assert.Equal(0, pausedResult.EligibleCount);
        Assert.Equal(0, pausedResult.ExecutedCount);
        Assert.Equal(0, pausedResult.DeferredCount);
        Assert.Equal(0UL, scheduler.CurrentStep);
        Assert.True(scheduler.LastDispatches.IsEmpty);

        Assert.True(scheduler.TryGetState(handle, out var state));
        Assert.Equal(0, state.DeferredSteps);
        Assert.False(state.HasExecuted);
    }

    [Fact]
    public void BackwardsTimelineThrowsUntilReset()
    {
        var timeline = new SimulationTimeline();
        timeline.Advance(SimulationTime.FromSeconds(5));

        var scheduler = new SimulationCadenceScheduler(capacity: 4, TestPolicy);
        scheduler.Register(0.90f, timeline, userData: 1);
        scheduler.Step(timeline, maxUpdates: 4);

        timeline.Restore(SimulationTime.FromSeconds(2));
        Assert.Throws<InvalidOperationException>(() => scheduler.Step(timeline, maxUpdates: 4));

        scheduler.Reset();
        var h = scheduler.Register(0.90f, timeline, userData: 2);
        var res = scheduler.Step(timeline, maxUpdates: 4);
        Assert.Equal(1UL, res.StepNumber);
        Assert.Equal(h, scheduler.LastDispatches[0].Handle);
    }

    [Fact]
    public void SteadyStateStepAllocatesZeroManagedBytes()
    {
        var timeline = new SimulationTimeline();
        var scheduler = new SimulationCadenceScheduler(capacity: 64, TestPolicy);
        var handles = new SimulationLodHandle[64];

        for (var i = 0; i < handles.Length; i++)
            handles[i] = scheduler.Register((i % 4) * 0.3f, timeline, userData: (ulong)i);

        var dt = SimulationTime.FromMilliseconds(16);

        // Warmup
        for (var i = 0; i < 64; i++)
        {
            timeline.Advance(dt);
            scheduler.Step(timeline, maxUpdates: 16);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 500; i++)
        {
            scheduler.SetRelevance(handles[i & 63], ((i + 1) % 4) * 0.3f);
            timeline.Advance(dt);
            var res = scheduler.Step(timeline, maxUpdates: 16);
            var dispatches = scheduler.LastDispatches;
            if (dispatches.Length != res.ExecutedCount)
                throw new InvalidOperationException("Dispatch length mismatch.");
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0L, allocated);
    }
}
