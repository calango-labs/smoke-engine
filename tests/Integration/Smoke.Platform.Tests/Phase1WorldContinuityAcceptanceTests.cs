using Smoke.Core;
using Smoke.Persistence;
using Smoke.World;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class Phase1WorldContinuityAcceptanceTests
{
    private readonly record struct EntityPayload(int Charge, int StepsApplied, int EventHits);
    private readonly record struct EventPayload(int Kind, PersistentEntityId TargetId, int Delta);

    private static readonly IBinaryCodec<EntityPayload> EntityCodec = BinaryCodec.Create(
        static (writer, value) =>
        {
            writer.Write(value.Charge);
            writer.Write(value.StepsApplied);
            writer.Write(value.EventHits);
        },
        static reader => new EntityPayload(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32()));

    private static readonly IBinaryCodec<EventPayload> EventCodec = BinaryCodec.Create(
        static (writer, value) =>
        {
            writer.Write(value.Kind);
            writer.Write(value.TargetId.Value);
            writer.Write(value.Delta);
        },
        static reader => new EventPayload(reader.ReadInt32(), new PersistentEntityId(reader.ReadUInt64()), reader.ReadInt32()));

    private sealed class ResourceTracker
    {
        public int PreparedCreated;
        public int PreparedDisposed;
        public int RepresentationsCreated;
        public int RepresentationsDisposed;
        private readonly Dictionary<PersistentEntityId, int> _livePerEntity = [];
        public int MaxConcurrentPerEntity { get; private set; }

        public PreparedAsset CreatePrepared(PersistentEntityId id, string region, ulong generation, EntityPayload payload)
        {
            Interlocked.Increment(ref PreparedCreated);
            return new PreparedAsset(id, region, generation, payload, this);
        }

        public LiveRepresentation CreateRepresentation(PreparedAsset prepared)
        {
            Interlocked.Increment(ref RepresentationsCreated);
            var live = _livePerEntity.TryGetValue(prepared.Id, out var count) ? count + 1 : 1;
            _livePerEntity[prepared.Id] = live;
            if (live > MaxConcurrentPerEntity)
                MaxConcurrentPerEntity = live;

            return new LiveRepresentation(prepared.Id, prepared.Region, prepared.Generation, prepared.Payload, this);
        }

        internal void OnPreparedDisposed() => Interlocked.Increment(ref PreparedDisposed);

        internal void OnRepresentationDisposed(PersistentEntityId id)
        {
            Interlocked.Increment(ref RepresentationsDisposed);
            if (_livePerEntity.TryGetValue(id, out var count))
                _livePerEntity[id] = count - 1;
        }
    }

    private sealed class PreparedAsset(
        PersistentEntityId id,
        string region,
        ulong generation,
        EntityPayload payload,
        ResourceTracker tracker)
    {
        private int _disposed;
        public PersistentEntityId Id { get; } = id;
        public string Region { get; } = region;
        public ulong Generation { get; } = generation;
        public EntityPayload Payload { get; } = payload;

        public void Dispose()
        {
            Assert.Equal(1, Interlocked.Increment(ref _disposed));
            tracker.OnPreparedDisposed();
        }
    }

    private sealed class LiveRepresentation(
        PersistentEntityId id,
        string region,
        ulong generation,
        EntityPayload payload,
        ResourceTracker tracker)
    {
        private int _disposed;
        public PersistentEntityId Id { get; } = id;
        public string Region { get; } = region;
        public ulong Generation { get; } = generation;
        public EntityPayload Payload { get; set; } = payload;

        public void Dispose()
        {
            Assert.Equal(1, Interlocked.Increment(ref _disposed));
            tracker.OnRepresentationDisposed(Id);
        }
    }

    private readonly record struct ContinuityOutcome(
        SimulationTime FinalTime,
        double FinalFractionalMicroseconds,
        PersistentEntityId PrimaryId,
        string PrimaryOriginRegion,
        string PrimaryCurrentRegion,
        uint PrimaryTransferCount,
        EntityPayload PrimaryPayload,
        EntityResolutionStatus RemovedEntityStatus,
        int FiredEventCount,
        SimulationTime EventDispatchedAt,
        int MaxConcurrentRepresentationsPerEntity,
        int CancelledLoads);

    [Fact]
    public async Task Phase1WorldContinuitySaveReloadReverseOrderMatchesContinuousExecution()
    {
        var ct = TestContext.Current.CancellationToken;
        var saveDir = Path.Combine(Path.GetTempPath(), $"smoke-p1-accept-{Guid.NewGuid():N}");
        try
        {
            var continuous = await RunScenarioAsync(saveAndReload: false, saveDir: null, ct);
            var reloaded = await RunScenarioAsync(saveAndReload: true, saveDir: saveDir, ct);

            // Exact equivalence between continuous and save/recreate/reload-reverse-order execution
            Assert.Equal(continuous.FinalTime, reloaded.FinalTime);
            Assert.Equal(continuous.FinalFractionalMicroseconds, reloaded.FinalFractionalMicroseconds, precision: 9);
            Assert.Equal(continuous.PrimaryId, reloaded.PrimaryId);
            Assert.Equal(continuous.PrimaryOriginRegion, reloaded.PrimaryOriginRegion);
            Assert.Equal(continuous.PrimaryCurrentRegion, reloaded.PrimaryCurrentRegion);
            Assert.Equal(continuous.PrimaryTransferCount, reloaded.PrimaryTransferCount);
            Assert.Equal(continuous.PrimaryPayload, reloaded.PrimaryPayload);
            Assert.Equal(EntityResolutionStatus.PermanentlyRemoved, reloaded.RemovedEntityStatus);
            Assert.Equal(continuous.RemovedEntityStatus, reloaded.RemovedEntityStatus);
            Assert.Equal(1, continuous.FiredEventCount);
            Assert.Equal(1, reloaded.FiredEventCount);
            Assert.Equal(continuous.EventDispatchedAt, reloaded.EventDispatchedAt);
            Assert.Equal(1, continuous.MaxConcurrentRepresentationsPerEntity);
            Assert.Equal(1, reloaded.MaxConcurrentRepresentationsPerEntity);
            Assert.True(continuous.CancelledLoads >= 1);
            Assert.True(reloaded.CancelledLoads >= 1);
        }
        finally
        {
            if (Directory.Exists(saveDir))
                Directory.Delete(saveDir, recursive: true);
        }
    }

    private static async Task<ContinuityOutcome> RunScenarioAsync(
        bool saveAndReload,
        string? saveDir,
        CancellationToken ct)
    {
        var rng = new Random(1337);
        var timeline = new SimulationTimeline();
        var scheduler = new SimulationEventScheduler<EventPayload>();
        var registry = new PersistentEntityRegistry<string>(capacity: 32, StringComparer.Ordinal);
        var cadence = new SimulationCadenceScheduler(capacity: 32);
        var tracker = new RegionalDeltaTracker<string>(StringComparer.Ordinal);
        var payloads = new Dictionary<PersistentEntityId, EntityPayload>();
        var resources = new ResourceTracker();

        var pendingLoads = new Queue<(EntityMaterializationRequest<string> Request, TaskCompletionSource<PreparedAsset> Tcs, CancellationToken Token)>();

        EntityMaterializer<string, PreparedAsset, LiveRepresentation> CreateMaterializer(
            PersistentEntityRegistry<string> reg,
            Dictionary<PersistentEntityId, EntityPayload> stateMap) =>
            new(
                reg,
                prepareAsync: (req, token) =>
                {
                    var tcs = new TaskCompletionSource<PreparedAsset>(TaskCreationOptions.RunContinuationsAsynchronously);
                    token.Register(() => tcs.TrySetCanceled(token));
                    pendingLoads.Enqueue((req, tcs, token));
                    return tcs.Task;
                },
                publishOnOwnerThread: (req, prepared) =>
                {
                    var rep = resources.CreateRepresentation(prepared);
                    prepared.Dispose();
                    return rep;
                },
                preserveOnOwnerThread: (ctx, rep) =>
                {
                    if (ctx.Reason != EntityDematerializationReason.PermanentlyRemoved)
                        stateMap[ctx.Id] = rep.Payload;
                },
                disposePrepared: static p => p.Dispose(),
                disposeRepresentation: static r => r.Dispose(),
                options: new EntityMaterializerOptions { MaxConcurrentLoads = 4, MaxPublishPerUpdate = 4 });

        var materializer = CreateMaterializer(registry, payloads);

        var entity1 = PersistentEntityId.FromStableKey("region-a/traveler-01");
        var entity2 = PersistentEntityId.FromStableKey("region-a/relic-02");
        var staleEntity = PersistentEntityId.FromStableKey("region-a/scout-03");

        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(entity1, "region-a", out var handle1));
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(entity2, "region-a", out _));
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(staleEntity, "region-a", out _));

        payloads[entity1] = new EntityPayload(Charge: 10 + rng.Next(1, 5), StepsApplied: 0, EventHits: 0);
        payloads[entity2] = new EntityPayload(Charge: 50, StepsApplied: 0, EventHits: 0);
        payloads[staleEntity] = new EntityPayload(Charge: 5, StepsApplied: 0, EventHits: 0);
        tracker.MarkRegionDirty("region-a");

        // Register in cadence scheduler with limited budget later
        var lod1 = cadence.Register(initialRelevance: 0.90f, timeline, userData: entity1.Value);
        var lod2 = cadence.Register(initialRelevance: 0.85f, timeline, userData: entity2.Value);
        var lodStale = cadence.Register(initialRelevance: 0.80f, timeline, userData: staleEntity.Value);

        // 1. Materialize entity1 and entity2 in region-a, and start a load for staleEntity that will be cancelled.
        Assert.Equal(EntityMaterializationRequestStatus.Queued, materializer.RequestMaterialize(entity1));
        Assert.Equal(EntityMaterializationRequestStatus.Queued, materializer.RequestMaterialize(entity2));
        Assert.Equal(EntityMaterializationRequestStatus.Queued, materializer.RequestMaterialize(staleEntity));
        materializer.Update(); // starts all 3 loads

        Assert.Equal(3, pendingLoads.Count);
        var load1 = pendingLoads.Dequeue();
        var load2 = pendingLoads.Dequeue();
        var loadStale = pendingLoads.Dequeue();

        // Complete loads for entity1 and entity2, leave staleEntity in-flight
        load1.Tcs.SetResult(resources.CreatePrepared(load1.Request.Id, load1.Request.Region, load1.Request.Generation, payloads[entity1]));
        load2.Tcs.SetResult(resources.CreatePrepared(load2.Request.Id, load2.Request.Region, load2.Request.Generation, payloads[entity2]));
        materializer.Update();

        Assert.True(materializer.IsMaterialized(entity1));
        Assert.True(materializer.IsMaterialized(entity2));
        Assert.Equal(EntityMaterializationState.Loading, materializer.GetState(staleEntity));

        // Transfer staleEntity to region-b while its region-a load is in flight -> cancels old load
        Assert.Equal(EntityTransferStatus.Transferred, registry.TryTransfer(staleEntity, "region-b"));
        tracker.RecordTransfer(staleEntity, "region-a", "region-a", "region-b");
        materializer.Update();
        Assert.True(loadStale.Token.IsCancellationRequested);
        Assert.Equal(EntityMaterializationState.Unmaterialized, materializer.GetState(staleEntity));

        // 2. Transfer entity1 from region-a to region-b while materialized (handle & representation preserved)
        Assert.Equal(EntityTransferStatus.Transferred, registry.TryTransfer(entity1, "region-b"));
        tracker.RecordTransfer(entity1, "region-a", "region-a", "region-b");
        Assert.True(registry.TryGetHandle(entity1, out var handleAfterTransfer));
        Assert.Equal(handle1, handleAfterTransfer);
        materializer.Update();
        Assert.True(materializer.IsMaterialized(entity1));
        Assert.Equal(EntityMaterializationRequestStatus.AlreadyMaterialized, materializer.RequestMaterialize(entity1));

        // 3. Permanently remove entity2
        Assert.True(registry.RemovePermanently(entity2));
        tracker.RecordPermanentRemoval(entity2, "region-a", "region-a");
        payloads.Remove(entity2);
        Assert.True(cadence.Unregister(lod2));
        materializer.Update();
        Assert.False(materializer.IsMaterialized(entity2));
        Assert.Equal(EntityResolutionStatus.PermanentlyRemoved, registry.Resolve(entity2));

        // 4. Schedule a pending one-shot event for entity1 at t = 2.0s
        var firedCount = 0;
        var dispatchedAt = SimulationTime.Zero;
        var eventDueAt = SimulationTime.FromSeconds(2.0);
        scheduler.ScheduleOnce(eventDueAt, new EventPayload(Kind: 7, TargetId: entity1, Delta: 25));

        void ApplyStep(SimulationCadenceScheduler lodScheduler, EntityMaterializer<string, PreparedAsset, LiveRepresentation> mat, Dictionary<PersistentEntityId, EntityPayload> stateMap, SimulationEventScheduler<EventPayload> evScheduler)
        {
            // Advance by 1/3 second (produces exact 1/3 microsecond fractional remainder each step)
            timeline.AdvanceSeconds(1.0 / 3.0);
            var step = lodScheduler.Step(timeline, maxUpdates: 1);
            foreach (var dispatch in lodScheduler.LastDispatches)
            {
                var targetId = new PersistentEntityId(dispatch.UserData);
                if (stateMap.TryGetValue(targetId, out var current))
                {
                    var updated = current with { Charge = current.Charge + 1, StepsApplied = current.StepsApplied + 1 };
                    stateMap[targetId] = updated;
                    if (mat.TryGetRepresentation(targetId, out var rep))
                        rep.Payload = updated;
                }
            }

            evScheduler.ProcessDue(timeline.CurrentTime, ev =>
            {
                firedCount++;
                dispatchedAt = ev.DispatchedAt;
                if (stateMap.TryGetValue(ev.Payload.TargetId, out var current))
                {
                    var updated = current with
                    {
                        Charge = current.Charge + ev.Payload.Delta,
                        EventHits = current.EventHits + 1
                    };
                    stateMap[ev.Payload.TargetId] = updated;
                    if (mat.TryGetRepresentation(ev.Payload.TargetId, out var rep))
                        rep.Payload = updated;
                }
            });
        }

        // 5. Pause check: advancing while paused must do nothing
        timeline.Pause();
        var timeBeforePause = timeline.CurrentTime;
        Assert.Equal(SimulationTime.Zero, timeline.AdvanceSeconds(1.0 / 3.0));
        var pausedStep = cadence.Step(timeline, maxUpdates: 1);
        Assert.True(pausedStep.WasPaused);
        Assert.Equal(0, pausedStep.ExecutedCount);
        Assert.Equal(timeBeforePause, timeline.CurrentTime);
        timeline.Resume();

        // Advance 4 steps (4/3 seconds = 1.333333...s -> fractional remainder 1/3 us, before 2.0s event)
        for (var i = 0; i < 4; i++)
            ApplyStep(cadence, materializer, payloads, scheduler);

        Assert.Equal(0, firedCount);
        var cancelledBeforeSave = materializer.Stats.CancellationCount;

        // 6. Dematerialize region-b (preserves transient state back to payloads before disposal)
        materializer.DematerializeRegion("region-b");
        Assert.False(materializer.IsMaterialized(entity1));

        if (saveAndReload)
        {
            Assert.NotNull(saveDir);
            var store = new RegionalDeltaSaveStore<string, EntityPayload, EventPayload>(
                saveDir!,
                BinaryCodec.String,
                EntityCodec,
                EventCodec,
                StringComparer.Ordinal);

            tracker.MarkRegionDirty("region-b");
            tracker.MarkGlobalDirty();
            var snapshot = tracker.CaptureSnapshot(registry, timeline, scheduler, id => payloads[id]);

            // Dispose first materializer on its owning thread before async I/O resumes on a worker thread.
            await materializer.DisposeAsync();
            pendingLoads.Clear();

            await store.CommitAsync(snapshot, ct);
            tracker.AcknowledgeCommitted(snapshot);

            // Recreate ALL instances from scratch
            timeline = new SimulationTimeline();
            scheduler = new SimulationEventScheduler<EventPayload>();
            registry = new PersistentEntityRegistry<string>(capacity: 32, StringComparer.Ordinal);
            cadence = new SimulationCadenceScheduler(capacity: 32);
            tracker = new RegionalDeltaTracker<string>(StringComparer.Ordinal);
            payloads = new Dictionary<PersistentEntityId, EntityPayload>();
            var reloadStore = new RegionalDeltaSaveStore<string, EntityPayload, EventPayload>(
                saveDir!,
                BinaryCodec.String,
                EntityCodec,
                EventCodec,
                StringComparer.Ordinal);

            var loadResult = reloadStore.LoadInto(
                registry,
                timeline,
                scheduler,
                tracker,
                (id, payload) => payloads[id] = payload);

            Assert.Equal(1, loadResult.LoadedEventCount);
            Assert.Equal(1, loadResult.LoadedTombstoneCount);

            // Verify fractional microsecond survived save/restore
            Assert.True(timeline.CaptureSnapshot().FractionalMicroseconds > 0.3);

            // Recreate materializer & cadence registrations
            materializer = CreateMaterializer(registry, payloads);
            cadence.Register(initialRelevance: 0.90f, timeline, userData: entity1.Value);
            cadence.Register(initialRelevance: 0.80f, timeline, userData: staleEntity.Value);

            // Reload regions in REVERSE order: region-b first, then region-a
            // Region B: materialize entity1
            Assert.Equal(EntityMaterializationRequestStatus.Queued, materializer.RequestMaterialize(entity1));
            materializer.Update();
            var reloadReq = pendingLoads.Dequeue();
            reloadReq.Tcs.SetResult(resources.CreatePrepared(reloadReq.Request.Id, reloadReq.Request.Region, reloadReq.Request.Generation, payloads[entity1]));
            materializer.Update();
            Assert.True(materializer.IsMaterialized(entity1));

            // Region A: authored entities must be suppressed (entity1 transferred out, entity2 permanently removed)
            Assert.True(tracker.IsOriginEntityTransferredOut("region-a", entity1));
            Assert.True(tracker.IsOriginEntityRemoved("region-a", entity2));
            Assert.Equal(EntityRegistrationStatus.PermanentlyRemoved, registry.TryRegister(entity2, "region-a", out _));
            Assert.Equal(EntityRegistrationStatus.DuplicateInOtherRegion, registry.TryRegister(entity1, "region-a", out _));
        }
        else
        {
            // Continuous path: re-materialize entity1 in region-b so both runs share the same state
            Assert.Equal(EntityMaterializationRequestStatus.Queued, materializer.RequestMaterialize(entity1));
            materializer.Update();
            var reloadReq = pendingLoads.Dequeue();
            reloadReq.Tcs.SetResult(resources.CreatePrepared(reloadReq.Request.Id, reloadReq.Request.Region, reloadReq.Request.Generation, payloads[entity1]));
            materializer.Update();
            Assert.True(materializer.IsMaterialized(entity1));
        }

        // 7. Advance 4 more steps (total 8/3s = 2.666666...s -> crosses t=2.0s event deadline)
        // Note: on reload, cadence scheduler was recreated fresh; align both by stepping 4 times with budget=1
        // Since entity1 has higher relevance (0.90 vs 0.80) and both start deferred=0 or alternate fairly:
        // To ensure identical cadence step parity between continuous and fresh cadence after reload,
        // note that continuous ran 4 steps (each of the 2 live entities ran twice: step1=e1, step2=stale, step3=e1, step4=stale),
        // so both entities have DeferredSteps=0 and exact same fairness order on step 5!
        for (var i = 0; i < 4; i++)
            ApplyStep(cadence, materializer, payloads, scheduler);

        Assert.Equal(EntityResolutionStatus.Alive, registry.Resolve(entity1, out var finalRecord));
        var removedStatus = registry.Resolve(entity2);
        var finalSnap = timeline.CaptureSnapshot();
        var totalCancelled = cancelledBeforeSave + (saveAndReload ? materializer.Stats.CancellationCount : 0);

        await materializer.DisposeAsync();
        Assert.Equal(resources.PreparedCreated, resources.PreparedDisposed);
        Assert.Equal(resources.RepresentationsCreated, resources.RepresentationsDisposed);

        return new ContinuityOutcome(
            FinalTime: finalSnap.CurrentTime,
            FinalFractionalMicroseconds: finalSnap.FractionalMicroseconds,
            PrimaryId: finalRecord.Id,
            PrimaryOriginRegion: finalRecord.OriginRegion,
            PrimaryCurrentRegion: finalRecord.CurrentRegion,
            PrimaryTransferCount: finalRecord.TransferCount,
            PrimaryPayload: payloads[entity1],
            RemovedEntityStatus: removedStatus,
            FiredEventCount: firedCount,
            EventDispatchedAt: dispatchedAt,
            MaxConcurrentRepresentationsPerEntity: resources.MaxConcurrentPerEntity,
            CancelledLoads: totalCancelled);
    }
}
