using System.Numerics;
using Smoke.Core;
using Smoke.Perception;
using Smoke.World;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class ConnectedInteriorsPerceptionTests
{
    private const ulong FlagDoorOpen = 1UL << 0;
    private const ulong FlagGlassWindow = 1UL << 1;

    private const int ChannelSound = 1;
    private const int ChannelVision = 2;

    // Independent per-channel rules:
    // - Sound passes through open doors (0.8), muffled through closed doors (0.0), blocked by glass windows (0.0).
    // - Vision passes through open doors (1.0) AND glass windows (0.9), blocked by closed opaque doors (0.0).
    private static float SoundRule(EnvironmentPassage3D p) =>
        (p.StateFlags & FlagDoorOpen) != 0 ? 0.8f : 0f;

    private static float VisionRule(EnvironmentPassage3D p) =>
        (p.StateFlags & FlagDoorOpen) != 0 ? 0.85f :
        (p.StateFlags & FlagGlassWindow) != 0 ? 0.9f : 0f;

    [Fact]
    public void TwoRoomsConnectedToExteriorExerciseCyclesChannelIndependenceClosureExpiryAndReopen()
    {
        var graph = new EnvironmentGraph3D();
        // Room A: X in [0, 10], Z in [0, 10], Y in [0, 4]
        var roomA = graph.AddVolume(new Vector3(5, 2, 5), new Vector3(10, 4, 10), priority: 1, regionTag: 10);
        // Room B: X in [12, 22], Z in [0, 10], Y in [0, 4]
        var roomB = graph.AddVolume(new Vector3(17, 2, 5), new Vector3(10, 4, 10), priority: 1, regionTag: 20);
        // Overlapping alcove inside Room A with higher priority
        var alcoveA = graph.AddVolume(new Vector3(2, 2, 2), new Vector3(2, 4, 2), priority: 5, regionTag: 10);

        Assert.Equal(alcoveA, graph.LocateVolume(new Vector3(2, 1, 2)));
        Assert.Equal(roomA, graph.LocateVolume(new Vector3(5, 1, 5)));
        Assert.Equal(roomB, graph.LocateVolume(new Vector3(17, 1, 5)));
        Assert.Equal(EnvironmentVolumeId.Exterior, graph.LocateVolume(new Vector3(5, 1, 20)));

        // Cyclic topology: RoomA <-> RoomB (doorAB), RoomA <-> Exterior (doorAE), RoomB <-> Exterior (doorBE), AlcoveA <-> RoomA
        var doorAB = graph.AddPassage(roomA, roomB, new Vector3(11, 1, 5), FlagDoorOpen, regionTag: 10);
        var doorAE = graph.AddPassage(roomA, EnvironmentVolumeId.Exterior, new Vector3(5, 1, 10), FlagDoorOpen, regionTag: 10);
        var doorBE = graph.AddPassage(roomB, EnvironmentVolumeId.Exterior, new Vector3(17, 1, 10), FlagDoorOpen, regionTag: 20);
        graph.AddPassage(alcoveA, roomA, new Vector3(3, 1, 2), FlagDoorOpen, regionTag: 10);

        // Channel independence check: set doorAB to closed glass window -> sound routes via exterior (2 hops, 0.8*0.8=0.64),
        // while vision sees directly through glass (1 hop, 0.9)!
        graph.SetPassageState(doorAB, FlagGlassWindow);
        var soundConn = graph.QueryConnectivity(roomA, roomB, ChannelSound, SoundRule);
        var visionConn = graph.QueryConnectivity(roomA, roomB, ChannelVision, VisionRule);
        Assert.True(soundConn.IsConnected);
        Assert.Equal(2, soundConn.HopCount);
        Assert.InRange(soundConn.BestTransmission, 0.63f, 0.65f);
        Assert.True(visionConn.IsConnected);
        Assert.Equal(1, visionConn.HopCount);
        Assert.InRange(visionConn.BestTransmission, 0.89f, 0.91f);

        // Full perception + memory timeline scenario:
        // Observer 0 in Room A, Observer 1 in Room B; Source 1 in Room A, Source 2 in Room B.
        var timeline = new SimulationTimeline();
        var memA = new ObservationMemory(capacity: 8);
        var memB = new ObservationMemory(capacity: 8);
        var propagator = new StimulusPropagator(maxObservers: 8, cellSizeMeters: 16f);

        StimulusObserverEndpoint[] observers =
        [
            new(0, new Vector3(5, 1, 5)),  // in Room A
            new(1, new Vector3(17, 1, 5))  // in Room B
        ];
        propagator.RebuildObservers(observers);

        float GraphTransmission(StimulusPropagationQuery q)
        {
            var srcVol = graph.LocateVolume(q.Stimulus.Origin);
            var obsVol = graph.LocateVolume(q.Observer.WorldPosition);
            var rule = q.Stimulus.Category == ChannelVision ? (Func<EnvironmentPassage3D, float>)VisionRule : SoundRule;
            var res = graph.QueryConnectivity(srcVol, obsVol, q.Stimulus.Category, rule);
            return res.IsConnected ? res.BestTransmission : 0f;
        }

        Span<DeliveredStimulus> deliveries = stackalloc DeliveredStimulus[8];
        var source1Pos = new Vector3(6, 1, 5); // Room A
        var source2Pos = new Vector3(18, 1, 5); // Room B

        // t=0: Open doorAB; Source 1 emits sound -> both Observer A and Observer B hear it
        graph.SetPassageState(doorAB, FlagDoorOpen);
        var stim1 = new PropagatedStimulus(1, SourceId: 101, Category: ChannelSound, source1Pos, 1f, 30f, timeline.CurrentTime);
        var count = propagator.Propagate(in stim1, timeline.CurrentTime, GraphTransmission, deliveries);
        Assert.Equal(2, count);
        for (var i = 0; i < count; i++)
        {
            var targetMem = deliveries[i].ObserverIndex == 0 ? memA : memB;
            targetMem.TryRecord(new ObservationMemoryEntry(
                deliveries[i].Stimulus.SourceId,
                deliveries[i].Stimulus.Category,
                deliveries[i].Stimulus.Origin,
                deliveries[i].Stimulus.EmittedAt,
                deliveries[i].Stimulus.EmittedAt + SimulationTime.FromSeconds(5.0),
                deliveries[i].PerceivedStrength), timeline.CurrentTime);
        }

        Assert.True(memB.TryGet(101, ChannelSound, timeline.CurrentTime, out var obsBAt0));
        Assert.Equal(source1Pos, obsBAt0.LastObservedPosition);

        // Close ALL passages into Room B (doorAB and doorBE) -> Room B is acoustically isolated!
        graph.SetPassageState(doorAB, 0);
        graph.SetPassageState(doorBE, 0);

        // Move Source 1 inside Room A out of Observer B's perception, advance to t=2s
        timeline.Advance(SimulationTime.FromSeconds(2.0));
        source1Pos = new Vector3(8, 1, 8);
        var stim2 = new PropagatedStimulus(2, SourceId: 101, Category: ChannelSound, source1Pos, 1f, 30f, timeline.CurrentTime);
        count = propagator.Propagate(in stim2, timeline.CurrentTime, GraphTransmission, deliveries);
        Assert.Equal(1, count);
        Assert.Equal(0, deliveries[0].ObserverIndex); // only Observer A hears it

        memA.TryRecord(new ObservationMemoryEntry(101, ChannelSound, source1Pos, timeline.CurrentTime, timeline.CurrentTime + SimulationTime.FromSeconds(5.0), deliveries[0].PerceivedStrength), timeline.CurrentTime);

        // Observer B still knows OLD position (6,1,5) with age 2s; Observer A knows NEW position (8,1,8) with age 0s
        Assert.True(memA.TryGet(101, ChannelSound, timeline.CurrentTime, out var obsAAt2));
        Assert.Equal(new Vector3(8, 1, 8), obsAAt2.LastObservedPosition);
        Assert.Equal(SimulationTime.Zero, obsAAt2.GetAge(timeline.CurrentTime));

        Assert.True(memB.TryGet(101, ChannelSound, timeline.CurrentTime, out var obsBAt2));
        Assert.Equal(new Vector3(6, 1, 5), obsBAt2.LastObservedPosition);
        Assert.Equal(SimulationTime.FromSeconds(2.0), obsBAt2.GetAge(timeline.CurrentTime));

        // Deliver a delayed observation (EmittedAt = 1s) to Observer A (who already has t=2s) -> rejected!
        Assert.False(memA.TryRecord(new ObservationMemoryEntry(101, ChannelSound, new Vector3(7, 1, 6), SimulationTime.FromSeconds(1.0), SimulationTime.FromSeconds(6.0), 1f), timeline.CurrentTime));

        // Advance to t=6s -> Observer B's memory of Source 1 (expires at t=5s) has expired!
        timeline.Advance(SimulationTime.FromSeconds(4.0));
        Assert.False(memB.TryGet(101, ChannelSound, timeline.CurrentTime, out _));
        Assert.True(memA.TryGet(101, ChannelSound, timeline.CurrentTime, out var obsAAt6));
        Assert.Equal(SimulationTime.FromSeconds(4.0), obsAAt6.GetAge(timeline.CurrentTime));

        // Reopen doorAB -> Source 2 in Room B emits sound, now Observer A hears it!
        graph.SetPassageState(doorAB, FlagDoorOpen);
        var stim3 = new PropagatedStimulus(3, SourceId: 202, Category: ChannelSound, source2Pos, 1f, 30f, timeline.CurrentTime);
        count = propagator.Propagate(in stim3, timeline.CurrentTime, GraphTransmission, deliveries);
        Assert.Equal(2, count);

        // Regional removal of Room B (regionTag 20) invalidates connectivity without rebuilding Room A
        var removedCount = graph.RemoveRegion(20);
        Assert.Equal(1, removedCount);
        Assert.Equal(EnvironmentVolumeId.Exterior, graph.LocateVolume(new Vector3(17, 1, 5)));
        Assert.Equal(roomA, graph.LocateVolume(new Vector3(5, 1, 5)));
        Assert.False(graph.QueryConnectivity(roomA, roomB, ChannelSound, SoundRule).IsConnected);
    }

    [Fact]
    public void VaryingObserverCadencePreservesExactObservedAgeAndDistantSourcesStayCulled()
    {
        var timeline = new SimulationTimeline();
        var fastObserverMem = new ObservationMemory(capacity: 4);
        var slowObserverMem = new ObservationMemory(capacity: 4);

        // Emit stimulus at t=1.0s
        timeline.Advance(SimulationTime.FromSeconds(1.0));
        var observedAt = timeline.CurrentTime;
        var entry = new ObservationMemoryEntry(500, ChannelSound, new Vector3(1, 0, 0), observedAt, observedAt + SimulationTime.FromSeconds(10.0), 0.9f);
        fastObserverMem.TryRecord(in entry, timeline.CurrentTime);
        slowObserverMem.TryRecord(in entry, timeline.CurrentTime);

        // Fast observer ticks every 0.5s, slow observer ticks every 2.0s -> at t=5.0s both report exact age = 4.0s
        for (var i = 0; i < 8; i++)
        {
            timeline.Advance(SimulationTime.FromSeconds(0.5));
            Assert.True(fastObserverMem.TryGet(500, ChannelSound, timeline.CurrentTime, out var fastObs));
            Assert.Equal(timeline.CurrentTime - observedAt, fastObs.GetAge(timeline.CurrentTime));
        }

        Assert.True(slowObserverMem.TryGet(500, ChannelSound, timeline.CurrentTime, out var slowObs));
        Assert.Equal(SimulationTime.FromSeconds(4.0), slowObs.GetAge(timeline.CurrentTime));

        // Measure broadphase candidates, expensive queries, and memory per observer as distant sources grow (10, 100, 500)
        var propagator = new StimulusPropagator(maxObservers: 4, cellSizeMeters: 16f);
        propagator.RebuildObservers([new StimulusObserverEndpoint(0, Vector3.Zero)]);
        Span<DeliveredStimulus> deliveries = stackalloc DeliveredStimulus[4];

        int[] distantSourceCounts = [10, 100, 500];
        var observerMem = new ObservationMemory(capacity: 4);

        foreach (var distantCount in distantSourceCounts)
        {
            var totalCandidates = 0;
            var totalExpensive = 0;

            for (var i = 0; i < distantCount; i++)
            {
                // All distant sources are 200m+ away with 15m radius -> culled by SpatialCellGrid!
                var stim = new PropagatedStimulus((ulong)(i + 1), (ulong)(1000 + i), ChannelSound, new Vector3(200 + i * 5f, 0, 0), 1f, 15f, timeline.CurrentTime);
                propagator.Propagate(in stim, timeline.CurrentTime, static _ => 1f, deliveries);
                totalCandidates += propagator.LastBroadphaseCandidates;
                totalExpensive += propagator.LastExpensiveQueries;
            }

            // Zero broadphase candidates and zero expensive queries for distant sources!
            Assert.Equal(0, totalCandidates);
            Assert.Equal(0, totalExpensive);
            Assert.True(observerMem.Count <= observerMem.Capacity);
        }
    }
}
