using System.Numerics;
using Smoke.Animation;
using Smoke.Core;
using Smoke.Hosting;
using Smoke.Interaction;
using Smoke.Navigation;
using Smoke.Perception;
using Smoke.Persistence;
using Smoke.World;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class LivingWorldIntegratedAcceptanceTests
{
    private const ulong FlagPassageOpen = 1UL << 0;
    private const int ChannelSound = 1;

    private readonly record struct LivingWorldEntityPayload(
        bool IsAggregateCarrier,
        int AggregateCount,
        float PosX,
        float PosY,
        float PosZ,
        int ContactsCompleted);

    private static readonly IBinaryCodec<LivingWorldEntityPayload> PayloadCodec = BinaryCodec.Create(
        static (w, v) =>
        {
            w.Write(v.IsAggregateCarrier);
            w.Write(v.AggregateCount);
            w.Write(v.PosX);
            w.Write(v.PosY);
            w.Write(v.PosZ);
            w.Write(v.ContactsCompleted);
        },
        static r => new LivingWorldEntityPayload(
            r.ReadBoolean(),
            r.ReadInt32(),
            r.ReadSingle(),
            r.ReadSingle(),
            r.ReadSingle(),
            r.ReadInt32()));

    private sealed class ResourceCounter
    {
        public int PreparedCreated;
        public int PreparedDisposed;
        public int RepsCreated;
        public int RepsDisposed;
        public int LiveReps;
        public int PeakLiveReps;
    }

    private sealed class TrackedPrepared(ResourceCounter counter)
    {
        private int _disposed;
        public void Dispose()
        {
            Assert.Equal(1, Interlocked.Increment(ref _disposed));
            Interlocked.Increment(ref counter.PreparedDisposed);
        }
    }

    private sealed class TrackedRep(ResourceCounter counter)
    {
        private int _disposed;
        public void Dispose()
        {
            Assert.Equal(1, Interlocked.Increment(ref _disposed));
            Interlocked.Increment(ref counter.RepsDisposed);
            Interlocked.Decrement(ref counter.LiveReps);
        }
    }

    private readonly record struct StepTrace(
        int StepIndex,
        long TimeMicroseconds,
        long TotalPopulation,
        int Region0Aggregate,
        int Region1Aggregate,
        int ActiveCount,
        int OccupiedSlots,
        int ContactsCompleted,
        bool MemoryStillValid);

    private readonly record struct IntegratedOutcome(
        StepTrace[] Trace,
        int PeakLiveRepresentations,
        int PreparedCreated,
        int PreparedDisposed,
        int RepsCreated,
        int RepsDisposed,
        int PeakOccupiedSlots,
        int FinalOccupiedSlots,
        int TotalContactsCompleted,
        long FinalTotalPopulation);

    [Fact]
    public async Task Phases1To3IntegratedSaveRestoreMatchesContinuousExecutionWithZeroDivergence()
    {
        var ct = TestContext.Current.CancellationToken;
        var saveDir = Path.Combine(Path.GetTempPath(), $"smoke-e-accept-{Guid.NewGuid():N}");
        try
        {
            var continuous = await RunIntegratedScenarioAsync(saveAndRestore: false, saveDir: null, ct);
            var restored = await RunIntegratedScenarioAsync(saveAndRestore: true, saveDir: saveDir, ct);

            // Step-by-step replay divergence check
            Assert.Equal(continuous.Trace.Length, restored.Trace.Length);
            var firstDivergence = -1;
            for (var i = 0; i < continuous.Trace.Length; i++)
            {
                if (continuous.Trace[i] != restored.Trace[i])
                {
                    firstDivergence = i;
                    break;
                }
            }

            Assert.True(firstDivergence == -1,
                firstDivergence >= 0
                    ? $"First divergence at step {firstDivergence}: continuous={continuous.Trace[firstDivergence]} vs restored={restored.Trace[firstDivergence]}"
                    : string.Empty);

            // Core invariants across Phases 1-3
            Assert.Equal(120L, restored.FinalTotalPopulation);
            Assert.Equal(3, restored.PeakLiveRepresentations); // Never spawns 120 scene entities for aggregated members!
            Assert.Equal(restored.PreparedCreated, restored.PreparedDisposed);
            Assert.Equal(restored.RepsCreated, restored.RepsDisposed);
            Assert.Equal(1, restored.PeakOccupiedSlots);
            Assert.Equal(0, restored.FinalOccupiedSlots);
            Assert.Equal(1, restored.TotalContactsCompleted);
        }
        finally
        {
            if (Directory.Exists(saveDir))
                Directory.Delete(saveDir, recursive: true);
        }
    }

    private static async Task<IntegratedOutcome> RunIntegratedScenarioAsync(
        bool saveAndRestore,
        string? saveDir,
        CancellationToken ct)
    {
        const int totalGroupSize = 120;
        const int activeMembers = 3;

        var timeline = new SimulationTimeline();
        var scheduler = new SimulationEventScheduler<int>();
        var registry = new PersistentEntityRegistry<int>(capacity: 32);
        var cadence = new SimulationCadenceScheduler(capacity: 32);
        var tracker = new RegionalDeltaTracker<int>();
        var population = new RegionalPopulation(2);
        var payloads = new Dictionary<PersistentEntityId, LivingWorldEntityPayload>();
        var counter = new ResourceCounter();
        var trace = new List<StepTrace>();

        EntityMaterializer<int, TrackedPrepared, TrackedRep> CreateMaterializer(PersistentEntityRegistry<int> reg) =>
            new(
                reg,
                prepareAsync: (_, _) =>
                {
                    Interlocked.Increment(ref counter.PreparedCreated);
                    return Task.FromResult(new TrackedPrepared(counter));
                },
                publishOnOwnerThread: (_, prepared) =>
                {
                    prepared.Dispose();
                    Interlocked.Increment(ref counter.RepsCreated);
                    var live = Interlocked.Increment(ref counter.LiveReps);
                    if (live > counter.PeakLiveReps)
                        counter.PeakLiveReps = live;
                    return new TrackedRep(counter);
                },
                preserveOnOwnerThread: null,
                disposePrepared: static p => p.Dispose(),
                disposeRepresentation: static r => r.Dispose());

        var materializer = CreateMaterializer(registry);

        // 1. Seed partially aggregated population (120 in Region 0) and activate 3 individuals
        population.Add(0, totalGroupSize);
        Vector3[] spawnPositions = [new(2, 0, 2), new(3, 0, 2), new(4, 0, 2)];
        var activeIds = new List<PersistentEntityId>(activeMembers);

        Assert.Equal(
            RegionalPopulationStatus.Succeeded,
            population.TryActivate(
                0,
                activeMembers,
                spawnPositions,
                (idx, pos) =>
                {
                    var id = registry.AllocateId();
                    Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(id, 0, out _));
                    payloads[id] = new LivingWorldEntityPayload(false, 0, pos.X, pos.Y, pos.Z, 0);
                    cadence.Register(0.9f - idx * 0.05f, timeline, id.Value);
                    activeIds.Add(id);
                    return id;
                },
                null,
                out var activated));
        Assert.Equal(activeMembers, activated);

        // Materialize active individuals
        foreach (var id in activeIds)
            materializer.RequestMaterialize(id);
        for (var i = 0; i < 3; i++)
            materializer.Update();
        Assert.Equal(activeMembers, counter.LiveReps);

        // 2. Build 3D Environment Graph (Room 0 in Region 0, Room 1 in Region 1) + StimulusPropagator + ObservationMemory
        var envGraph = new EnvironmentGraph3D();
        var room0 = envGraph.AddVolume(new Vector3(5, 2, 5), new Vector3(10, 4, 10), priority: 1, regionTag: 0);
        var room1 = envGraph.AddVolume(new Vector3(17, 2, 5), new Vector3(10, 4, 10), priority: 1, regionTag: 1);
        var envPassage = envGraph.AddPassage(room0, room1, new Vector3(11, 1, 5), FlagPassageOpen, regionTag: 1);

        var propagator = new StimulusPropagator(maxObservers: 8, cellSizeMeters: 16f);
        var observerMemory = new ObservationMemory(capacity: 8);

        // 3. Validate neutral station placement in Region 1 (3E)
        var placementRules = new SpatialPlacementRules(SnapToSurface: true);
        static bool FlatFloor(Vector3 _, ulong __, out float y, out Vector3 normal)
        {
            y = 0f;
            normal = Vector3.UnitY;
            return true;
        }
        var stationPlacement = SpatialPlacementValidator.Validate(
            new Vector3(16, 0.5f, 5), Quaternion.Identity, new Vector3(0.5f, 0.5f, 0.5f), in placementRules, FlatFloor);
        Assert.True(stationPlacement.IsValid);

        // 4. Contextual traversal passage (3A) + Formation (2B) + Capacity-1 ActivityOpportunityRegistry
        var navPlanner = new ContextualTraversalPlanner();
        var navPassage = navPlanner.AddLink(new Vector3(10, 0, 5), new Vector3(12, 0, 5), bidirectional: true, traversalCost: 2f, requiredCapabilities: 1UL, actionTag: 10);
        var opportunities = new ActivityOpportunityRegistry(4);
        var stationOpp = opportunities.RegisterOpportunity(ActivityPose.At(stationPlacement.ResolvedPosition), capacity: 1, ownerTag: 10);

        FormationSlotOffset[] formationSlots = [new(new(-1, 0, 0)), new(new(0, 0, -1)), new(new(1, 0, 0))];
        var formation = new GroupFormationCoordinator(formationSlots);
        formation.SetReference(new Vector3(10, 0, 5), Vector3.UnitX);
        foreach (var id in activeIds)
            formation.AddMember(new GroupMemberId((long)id.Value), new Vector3(3, 0, 2));

        var peakOccupied = 0;
        var contactsCompleted = 0;

        void RecordTrace(int stepIdx)
        {
            if (opportunities.OccupiedSlotCount > peakOccupied)
                peakOccupied = opportunities.OccupiedSlotCount;
            var memValid = observerMemory.TryGet(999UL, ChannelSound, timeline.CurrentTime, out _);
            trace.Add(new StepTrace(
                stepIdx,
                timeline.CurrentTime.Microseconds,
                population.TotalCount,
                population.AggregateCount(0),
                population.AggregateCount(1),
                (int)population.TotalActiveCount,
                opportunities.OccupiedSlotCount,
                contactsCompleted,
                memValid));
        }

        // Step 0: Cross-border transfer (1 active + 40 aggregate from Region 0 to Region 1)
        var scoutId = activeIds[0];
        Assert.Equal(RegionalPopulationStatus.Succeeded, population.TryTransferActive(scoutId, 1));
        Assert.Equal(RegionalPopulationStatus.Succeeded, population.TryTransferAggregate(0, 1, 40));
        Assert.Equal(EntityTransferStatus.Transferred, registry.TryTransfer(scoutId, 1));
        tracker.RecordTransfer(scoutId, 0, 0, 1);

        // Emit acoustic stimulus from Room 1 -> perceived across open passage by observer in Room 0
        propagator.RebuildObservers([new StimulusObserverEndpoint(0, new Vector3(5, 1, 5))]);
        var deliveries = new DeliveredStimulus[4];
        var stim = new PropagatedStimulus(1, 999UL, ChannelSound, new Vector3(16, 1, 5), 1f, 30f, timeline.CurrentTime);
        var delCount = propagator.Propagate(in stim, timeline.CurrentTime, q =>
        {
            var r = envGraph.QueryConnectivity(
                envGraph.LocateVolume(q.Stimulus.Origin),
                envGraph.LocateVolume(q.Observer.WorldPosition),
                ChannelSound,
                static p => (p.StateFlags & FlagPassageOpen) != 0 ? 0.8f : 0f);
            return r.IsConnected ? r.BestTransmission : 0f;
        }, deliveries);
        Assert.Equal(1, delCount);
        Assert.True(observerMemory.TryRecord(new ObservationMemoryEntry(
            999UL, ChannelSound, stim.Origin, timeline.CurrentTime, timeline.CurrentTime + SimulationTime.FromSeconds(3.0), deliveries[0].PerceivedStrength), timeline.CurrentTime));
        RecordTrace(0);

        // Step 1: Plan contextual route, reserve station, start warp + sync interaction, then CLOSE passage and INTERRUPT before contact!
        var budget = new ContextualReplanBudget(4);
        var plan = navPlanner.PlanRoute(new Vector3(5, 0, 5), new Vector3(16, 0, 5), 1UL, ref budget, static (a, b) =>
        {
            var za = a.X <= 10.5f ? 0 : 1;
            var zb = b.X <= 10.5f ? 0 : 1;
            return za == zb ? Vector3.Distance(a, b) : -1f;
        });
        Assert.Equal(ContextualRouteStatus.Found, plan.Status);
        formation.UpdateAssignments();

        Assert.True(opportunities.TryAcquire(stationOpp, (long)scoutId.Value, out var res1, out var slotPose));
        Assert.False(opportunities.TryAcquire(stationOpp, (long)activeIds[1].Value, out _, out _));
        Assert.True(opportunities.TryStart(res1));

        var sync1 = new InteractionSyncCoordinator(InteractionClockAuthority.LeaderDuration, canonicalContactPhase: 0.6f, loop: false);
        sync1.AddParticipant(new SyncParticipantConfig(scoutId.Value, 1.0f, 0.6f));
        sync1.AddParticipant(new SyncParticipantConfig(activeIds[1].Value, 1.4f, 0.84f));
        sync1.Start();

        var contacts = new SyncContactEvent[4];
        timeline.Advance(SimulationTime.FromSeconds(0.3));
        cadence.Step(timeline, maxUpdates: 1);
        Assert.Single(cadence.LastDispatches.ToArray());
        scheduler.ScheduleAfter(timeline.CurrentTime, SimulationTime.FromSeconds(4), 101);
        Assert.Equal(0, sync1.Step(0.3f, contacts)); // before contact (0.6s)
        RecordTrace(1);

        // Step 2: Close passage, interrupt sync, release transient reservation, dematerialize Region 1, advance time past memory expiry (4s total)
        envGraph.SetPassageState(envPassage, 0);
        navPlanner.SetLinkAvailability(navPassage, false);
        opportunities.TrySetEnabled(stationOpp, false);
        Assert.Equal(ContextualPlanInvalidationReason.LinkUnavailable, navPlanner.ValidatePlan(plan, 1UL));
        sync1.Cancel();
        Assert.True(opportunities.TryInterrupt(res1));
        Assert.Equal(0, opportunities.OccupiedSlotCount);

        materializer.DematerializeRegion(1);
        timeline.Advance(SimulationTime.FromSeconds(3.5)); // t = 3.8s -> observation (expires at 3.0s) is now expired!
        observerMemory.PruneExpired(timeline.CurrentTime);
        Assert.False(observerMemory.TryGet(999UL, ChannelSound, timeline.CurrentTime, out _));
        RecordTrace(2);

        // Step 3: Save & Restore (explicit restoration policy: persist durable state + aggregate carriers + non-expired memory; NEVER transient handles/reservations!)
        if (saveAndRestore)
        {
            var carrier0 = PersistentEntityId.FromStableKey("r0/pop-carrier");
            var carrier1 = PersistentEntityId.FromStableKey("r1/pop-carrier");
            registry.TryRegister(carrier0, 0, out _);
            registry.TryRegister(carrier1, 1, out _);
            payloads[carrier0] = new LivingWorldEntityPayload(true, population.AggregateCount(0), 0, 0, 0, 0);
            payloads[carrier1] = new LivingWorldEntityPayload(true, population.AggregateCount(1), 0, 0, 0, 0);
            tracker.MarkRegionDirty(0);
            tracker.MarkRegionDirty(1);
            tracker.MarkGlobalDirty();

            var store = new RegionalDeltaSaveStore<int, LivingWorldEntityPayload, int>(
                saveDir!, BinaryCodec.Int32, PayloadCodec, BinaryCodec.Int32);
            var snap = tracker.CaptureSnapshot(registry, timeline, scheduler, id => payloads[id]);

            // Persist non-expired memory snapshot (0 entries since expired at t=3.0s)
            var memSnapBuf = new ObservationMemoryEntry[observerMemory.Capacity];
            var memSnapCount = observerMemory.CopyActiveEntries(timeline.CurrentTime, memSnapBuf);

            await materializer.DisposeAsync();
            await store.CommitAsync(snap, ct);
            tracker.AcknowledgeCommitted(snap);

            // Recreate fresh instances
            timeline = new SimulationTimeline();
            scheduler = new SimulationEventScheduler<int>();
            registry = new PersistentEntityRegistry<int>(capacity: 32);
            tracker = new RegionalDeltaTracker<int>();
            population = new RegionalPopulation(2);
            payloads = new Dictionary<PersistentEntityId, LivingWorldEntityPayload>();
            observerMemory = new ObservationMemory(capacity: 8);
            opportunities = new ActivityOpportunityRegistry(4);
            stationOpp = opportunities.RegisterOpportunity(ActivityPose.At(stationPlacement.ResolvedPosition), capacity: 1, ownerTag: 10, enabled: false);

            var reloadStore = new RegionalDeltaSaveStore<int, LivingWorldEntityPayload, int>(
                saveDir!, BinaryCodec.Int32, PayloadCodec, BinaryCodec.Int32);
            reloadStore.LoadInto(registry, timeline, scheduler, tracker, (id, p) => payloads[id] = p);

            var aggRestore = new int[2];
            foreach (var (id, p) in payloads)
            {
                Assert.Equal(EntityResolutionStatus.Alive, registry.Resolve(id, out var rec));
                if (p.IsAggregateCarrier)
                    aggRestore[rec.CurrentRegion] = p.AggregateCount;
                else
                    Assert.Equal(RegionalPopulationStatus.Succeeded, population.TryRegisterActive(id, rec.CurrentRegion));
            }
            Assert.Equal(RegionalPopulationStatus.Succeeded, population.TryRestoreAggregateCounts(aggRestore));
            observerMemory.Restore(memSnapBuf.AsSpan(0, memSnapCount), timeline.CurrentTime);

            materializer = CreateMaterializer(registry);
            foreach (var id in activeIds)
                materializer.RequestMaterialize(id);
            for (var i = 0; i < 3; i++)
                materializer.Update();
        }
        else
        {
            // Continuous path re-materializes Region 1
            materializer.RequestMaterialize(scoutId);
            for (var i = 0; i < 3; i++)
                materializer.Update();
        }
        Assert.Equal(activeMembers, counter.LiveReps);
        Assert.False(scheduler.TryDequeueDue(timeline.CurrentTime, out _));
        timeline.Advance(SimulationTime.FromSeconds(0.5));
        Assert.True(scheduler.TryDequeueDue(timeline.CurrentTime, out var due));
        Assert.Equal(101, due.Payload);
        Assert.False(scheduler.TryDequeueDue(timeline.CurrentTime, out _));
        RecordTrace(3);

        // Step 4: Reopen passage, re-acquire reservation, warp to slot, complete synchronized interaction (1 contact!)
        envGraph.SetPassageState(envPassage, FlagPassageOpen);
        navPlanner.SetLinkAvailability(navPassage, true);
        opportunities.TrySetEnabled(stationOpp, true);

        Assert.Equal(ContextualPlanInvalidationReason.None, navPlanner.ValidatePlan(plan, 1UL));
        Assert.True(opportunities.TryAcquire(stationOpp, (long)scoutId.Value, out var res2, out var slotPose2));
        Assert.True(opportunities.TryStart(res2));

        var warpAccum = 0f;
        var warpPos = slotPose2.Position - new Vector3(0.3f, 0f, 0f);
        var warpTarget = new MotionWarpTarget(slotPose2.Position, 0f);
        var warpWindow = new MotionWarpWindow(0f, 0.5f);
        MotionWarper.ComputeStepDeltaBounded(warpPos, 0f, 0f, 0.5f, false, in warpWindow, in warpTarget, true, ref warpAccum, out var dPos, out _);
        warpPos += dPos;
        Assert.True(Vector3.Distance(warpPos, slotPose2.Position) < 0.06f);

        var sync2 = new InteractionSyncCoordinator(InteractionClockAuthority.LeaderDuration, canonicalContactPhase: 0.5f, loop: false);
        sync2.AddParticipant(new SyncParticipantConfig(scoutId.Value, 1.0f, 0.5f));
        sync2.AddParticipant(new SyncParticipantConfig(activeIds[1].Value, 1.5f, 0.75f));
        sync2.Start();

        for (var i = 0; i < 10; i++)
        {
            timeline.Advance(SimulationTime.FromSeconds(0.1));
            contactsCompleted += sync2.Step(0.1f, contacts);
        }

        Assert.Equal(InteractionSyncState.Completed, sync2.State);
        Assert.True(opportunities.TryComplete(res2));
        RecordTrace(4);

        await materializer.DisposeAsync();

        return new IntegratedOutcome(
            Trace: [.. trace],
            PeakLiveRepresentations: counter.PeakLiveReps,
            PreparedCreated: counter.PreparedCreated,
            PreparedDisposed: counter.PreparedDisposed,
            RepsCreated: counter.RepsCreated,
            RepsDisposed: counter.RepsDisposed,
            PeakOccupiedSlots: peakOccupied,
            FinalOccupiedSlots: opportunities.OccupiedSlotCount,
            TotalContactsCompleted: contactsCompleted,
            FinalTotalPopulation: population.TotalCount);
    }

    [Fact]
    public void EmptyGameHostWithAllOptionalLivingWorldFeaturesDisabledAllocatesZeroBytesPerWarmedFrame()
    {
        using var host = new GameHostBuilder().Build();
        host.Initialize();

        for (var i = 0; i < 30; i++)
            host.StepFrame(1.0 / 60.0);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 120; i++)
            host.StepFrame(1.0 / 60.0);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0L, allocated);
        Assert.True(host.Subsystems.IsEmpty);
        Assert.True(host.SaveParticipants.IsEmpty);
    }
}
