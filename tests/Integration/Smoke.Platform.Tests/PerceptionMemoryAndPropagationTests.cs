using System.Numerics;
using Smoke.Core;
using Smoke.Perception;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class PerceptionMemoryAndPropagationTests
{
    private const int CatVisual = 1;
    private const int CatSound = 2;

    [Fact]
    public void ObservationMemoryHandlesExpirationCapacityTieBreakDelayedAndInvisibleMovement()
    {
        var timeline = new SimulationTimeline();
        var observerA = new ObservationMemory(capacity: 2);
        var observerB = new ObservationMemory(capacity: 2);

        var t0 = timeline.CurrentTime;
        var targetActualPos = new Vector3(5, 0, 0);

        // Observer A sees source 10 at t=0
        Assert.True(observerA.TryRecord(
            new ObservationMemoryEntry(10, CatVisual, targetActualPos, t0, t0 + SimulationTime.FromSeconds(5.0), 0.9f),
            t0));

        // Independent observer B knows nothing about source 10
        Assert.False(observerB.TryGet(10, CatVisual, t0, out _));

        // Move target invisibly (no new observation recorded) -> A's memory MUST NOT update!
        targetActualPos = new Vector3(50, 0, 0);
        timeline.Advance(SimulationTime.FromSeconds(2.0));
        var t2 = timeline.CurrentTime;

        Assert.True(observerA.TryGet(10, CatVisual, t2, out var knownAtT2));
        Assert.Equal(new Vector3(5, 0, 0), knownAtT2.LastObservedPosition);
        Assert.Equal(SimulationTime.FromSeconds(2.0), knownAtT2.GetAge(t2));

        // Record newer observation at t=2 for source 10
        Assert.True(observerA.TryRecord(
            new ObservationMemoryEntry(10, CatVisual, new Vector3(8, 0, 0), t2, t2 + SimulationTime.FromSeconds(5.0), 0.8f),
            t2));

        // Delayed observation from t=1 must be REJECTED (older than t=2)
        var t1 = SimulationTime.FromSeconds(1.0);
        Assert.False(observerA.TryRecord(
            new ObservationMemoryEntry(10, CatVisual, new Vector3(6, 0, 0), t1, t1 + SimulationTime.FromSeconds(5.0), 1.0f),
            t2));
        Assert.True(observerA.TryGet(10, CatVisual, t2, out var stillNewer));
        Assert.Equal(new Vector3(8, 0, 0), stillNewer.LastObservedPosition);

        // Capacity limit (2) and reproducible tie-breaking eviction:
        // Add source 20 at same timestamp t=2 (ties with source 10 on ObservedAt; source 10 < source 20 so 10 is evicted first)
        Assert.True(observerA.TryRecord(
            new ObservationMemoryEntry(20, CatSound, new Vector3(1, 0, 0), t2, t2 + SimulationTime.FromSeconds(5.0), 0.5f),
            t2));
        Assert.Equal(2, observerA.Count);

        timeline.Advance(SimulationTime.FromSeconds(1.0));
        var t3 = timeline.CurrentTime;
        // Adding source 30 at t=3 evicts source 10 (lowest SourceId among oldest timestamp t=2)
        Assert.True(observerA.TryRecord(
            new ObservationMemoryEntry(30, CatVisual, new Vector3(2, 0, 0), t3, t3 + SimulationTime.FromSeconds(5.0), 0.7f),
            t3));
        Assert.False(observerA.TryGet(10, CatVisual, t3, out _));
        Assert.True(observerA.TryGet(20, CatSound, t3, out _));
        Assert.True(observerA.TryGet(30, CatVisual, t3, out _));

        // Expiration: advance past t=7s (source 20 expires at t=7s, source 30 expires at t=8s)
        timeline.Advance(SimulationTime.FromSeconds(4.0)); // t=7s
        var t7 = timeline.CurrentTime;
        Assert.False(observerA.TryGet(20, CatSound, t7, out _));
        Assert.True(observerA.TryGet(30, CatVisual, t7, out _));
        Assert.Equal(1, observerA.PruneExpired(t7));
        Assert.Equal(1, observerA.Count);
    }

    [Fact]
    public void StimulusPropagatorFiltersSpatiallyDeduplicatesAndHandlesBarriersAndPassageChanges()
    {
        var propagator = new StimulusPropagator(maxObservers: 16, cellSizeMeters: 8f);
        StimulusObserverEndpoint[] observers =
        [
            new(0, new Vector3(0, 0, 0)),
            new(1, new Vector3(6, 0, 0)),
            new(2, new Vector3(40, 0, 0)) // far outside radius
        ];
        propagator.RebuildObservers(observers);

        var t0 = SimulationTime.Zero;
        Span<DeliveredStimulus> deliveries = stackalloc DeliveredStimulus[16];

        // Barrier between X=3 and X=4 controlled by synthetic passage flag
        var passageOpen = false;
        float SyntheticPassageRule(StimulusPropagationQuery q)
        {
            var crossesBarrier = (q.Stimulus.Origin.X < 3.5f && q.Observer.WorldPosition.X > 3.5f) ||
                                 (q.Stimulus.Origin.X > 3.5f && q.Observer.WorldPosition.X < 3.5f);
            if (!crossesBarrier)
                return 1f;
            return passageOpen ? 0.7f : 0f;
        }

        // Source 1 at (1, 0, 0), radius 10m -> observer 2 (40m) culled before expensive query; observer 1 blocked by barrier
        var stim1 = new PropagatedStimulus(EventId: 100, SourceId: 1, Category: CatSound, Origin: new Vector3(1, 0, 0), BaseIntensity: 1f, MaxRadiusMeters: 10f, EmittedAt: t0);
        var count = propagator.Propagate(in stim1, t0, SyntheticPassageRule, deliveries);
        Assert.Equal(1, count);
        Assert.Equal(0, deliveries[0].ObserverIndex);
        Assert.Equal(2, propagator.LastBroadphaseCandidates); // only observers 0 and 1, NOT observer 2!
        Assert.Equal(2, propagator.LastExpensiveQueries);

        // Duplicate EventId 100 with same or weaker strength is deduplicated
        var dupCount = propagator.Propagate(in stim1, t0, SyntheticPassageRule, deliveries);
        Assert.Equal(0, dupCount);

        // Open passage -> new event reaches both observer 0 and observer 1
        passageOpen = true;
        var stim2 = new PropagatedStimulus(EventId: 101, SourceId: 2, Category: CatSound, Origin: new Vector3(1, 0, 0), BaseIntensity: 1f, MaxRadiusMeters: 10f, EmittedAt: t0);
        var countOpen = propagator.Propagate(in stim2, t0, SyntheticPassageRule, deliveries);
        Assert.Equal(2, countOpen);
    }
}
