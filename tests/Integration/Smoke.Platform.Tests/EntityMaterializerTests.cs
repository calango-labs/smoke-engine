using Smoke.Core;
using Smoke.Physics;
using Smoke.World;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class EntityMaterializerTests
{
    private sealed class ResourceTracker
    {
        public int PreparedCreated;
        public int PreparedDisposed;
        public int RepresentationCreated;
        public int RepresentationDisposed;
        public int LiveRepresentations;
        public int PeakLiveRepresentations;

        public TrackedPrepared CreatePrepared(PersistentEntityId id, string region, ulong generation, int initialValue = 0)
        {
            Interlocked.Increment(ref PreparedCreated);
            return new TrackedPrepared(id, region, generation, initialValue, this);
        }

        public TrackedRepresentation CreateRepresentation(TrackedPrepared prepared)
        {
            Interlocked.Increment(ref RepresentationCreated);
            var live = Interlocked.Increment(ref LiveRepresentations);
            while (true)
            {
                var peak = Volatile.Read(ref PeakLiveRepresentations);
                if (live <= peak || Interlocked.CompareExchange(ref PeakLiveRepresentations, live, peak) == peak)
                    break;
            }

            return new TrackedRepresentation(prepared.Id, prepared.Region, prepared.Generation, prepared.InitialValue, this);
        }

        internal void OnPreparedDisposed() => Interlocked.Increment(ref PreparedDisposed);

        internal void OnRepresentationDisposed()
        {
            Interlocked.Increment(ref RepresentationDisposed);
            Interlocked.Decrement(ref LiveRepresentations);
        }
    }

    private sealed class TrackedPrepared(
        PersistentEntityId id,
        string region,
        ulong generation,
        int initialValue,
        ResourceTracker tracker)
    {
        private int _disposeCount;

        public PersistentEntityId Id { get; } = id;
        public string Region { get; } = region;
        public ulong Generation { get; } = generation;
        public int InitialValue { get; } = initialValue;
        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public void Dispose()
        {
            var count = Interlocked.Increment(ref _disposeCount);
            Assert.Equal(1, count);
            tracker.OnPreparedDisposed();
        }
    }

    private sealed class TrackedRepresentation(
        PersistentEntityId id,
        string region,
        ulong generation,
        int value,
        ResourceTracker tracker)
    {
        private int _disposeCount;

        public PersistentEntityId Id { get; } = id;
        public string Region { get; } = region;
        public ulong Generation { get; } = generation;
        public int Value { get; set; } = value;
        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public void Dispose()
        {
            var count = Interlocked.Increment(ref _disposeCount);
            Assert.Equal(1, count);
            tracker.OnRepresentationDisposed();
        }
    }

    [Fact]
    public async Task DematerializePreservesStateBeforeDisposalWithoutErasingOrTombstoningLogicalRecord()
    {
        var registry = new PersistentEntityRegistry<string>(capacity: 8, StringComparer.Ordinal);
        var id = PersistentEntityId.FromStableKey("sector-a/terminal-01");
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(id, "sector-a", out var originalHandle));

        var tracker = new ResourceTracker();
        var logicalState = new Dictionary<PersistentEntityId, int> { [id] = 10 };
        var events = new List<string>();
        var pending = new Queue<TaskCompletionSource<TrackedPrepared>>();

        await using var materializer = new EntityMaterializer<string, TrackedPrepared, TrackedRepresentation>(
            registry,
            prepareAsync: (req, _) =>
            {
                var tcs = new TaskCompletionSource<TrackedPrepared>(TaskCreationOptions.RunContinuationsAsynchronously);
                pending.Enqueue(tcs);
                return tcs.Task;
            },
            publishOnOwnerThread: (req, prepared) =>
            {
                events.Add($"publish:{req.Generation}");
                var rep = tracker.CreateRepresentation(prepared);
                prepared.Dispose();
                return rep;
            },
            preserveOnOwnerThread: (ctx, rep) =>
            {
                events.Add($"preserve:{ctx.Reason}:{rep.Value}");
                logicalState[ctx.Id] = rep.Value;
            },
            disposePrepared: p => p.Dispose(),
            disposeRepresentation: r =>
            {
                events.Add($"dispose:{r.Value}");
                r.Dispose();
            });

        Assert.Equal(EntityMaterializationRequestStatus.Queued, materializer.RequestMaterialize(id));
        materializer.Update();
        Assert.Equal(EntityMaterializationState.Loading, materializer.GetState(id));

        var tcs1 = pending.Dequeue();
        tcs1.SetResult(tracker.CreatePrepared(id, "sector-a", 1, logicalState[id]));
        materializer.Update();

        Assert.True(materializer.TryGetRepresentation(id, out var rep1));
        Assert.Equal(10, rep1.Value);

        // Mutate transient representation state before dematerialization.
        rep1.Value = 42;
        Assert.True(materializer.Dematerialize(id));
        Assert.False(materializer.IsMaterialized(id));
        Assert.Equal(EntityMaterializationState.Unmaterialized, materializer.GetState(id));

        // Preserve ran strictly before dispose, and representation was disposed exactly once.
        Assert.Equal(["publish:1", "preserve:Requested:42", "dispose:42"], events);
        Assert.Equal(1, rep1.DisposeCount);
        Assert.Equal(42, logicalState[id]);

        // Logical record remains Alive with the exact same SlotHandle (neither NotLoaded nor PermanentlyRemoved).
        Assert.Equal(EntityResolutionStatus.Alive, registry.Resolve(id, out var record));
        Assert.Equal(originalHandle, record.Handle);
        Assert.False(registry.IsPermanentlyRemoved(id));

        // Re-materializing picks up the preserved state without re-registering.
        Assert.Equal(EntityMaterializationRequestStatus.Queued, materializer.RequestMaterialize(id));
        materializer.Update();
        var tcs2 = pending.Dequeue();
        tcs2.SetResult(tracker.CreatePrepared(id, "sector-a", 2, logicalState[id]));
        materializer.Update();

        Assert.True(materializer.TryGetRepresentation(id, out var rep2));
        Assert.Equal(42, rep2.Value);
        Assert.Equal(1, tracker.LiveRepresentations);

        await materializer.DisposeAsync();
        Assert.Equal(tracker.PreparedCreated, tracker.PreparedDisposed);
        Assert.Equal(tracker.RepresentationCreated, tracker.RepresentationDisposed);
        Assert.Equal(0, tracker.LiveRepresentations);
    }

    [Fact]
    public async Task CancelFollowedByReloadDiscardsStaleCompletionAndNeverReplacesNewRepresentation()
    {
        var registry = new PersistentEntityRegistry<string>(capacity: 8, StringComparer.Ordinal);
        var id = PersistentEntityId.FromStableKey("sector-a/beacon-01");
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(id, "sector-a", out _));

        var tracker = new ResourceTracker();
        var loads = new List<(EntityMaterializationRequest<string> Request, CancellationToken Token, TaskCompletionSource<TrackedPrepared> Tcs)>();

        await using var materializer = new EntityMaterializer<string, TrackedPrepared, TrackedRepresentation>(
            registry,
            prepareAsync: (req, ct) =>
            {
                var tcs = new TaskCompletionSource<TrackedPrepared>(TaskCreationOptions.RunContinuationsAsynchronously);
                loads.Add((req, ct, tcs));
                return tcs.Task;
            },
            publishOnOwnerThread: (_, prepared) =>
            {
                var rep = tracker.CreateRepresentation(prepared);
                prepared.Dispose();
                return rep;
            },
            preserveOnOwnerThread: null,
            disposePrepared: p => p.Dispose(),
            disposeRepresentation: r => r.Dispose());

        // Start generation 1.
        Assert.Equal(EntityMaterializationRequestStatus.Queued, materializer.RequestMaterialize(id));
        materializer.Update();
        Assert.Single(loads);
        var load1 = loads[0];

        // Cancel generation 1, then immediately request reload (generation 2).
        Assert.True(materializer.Dematerialize(id));
        Assert.True(load1.Token.IsCancellationRequested);
        Assert.Equal(1, materializer.Stats.CancellationCount);

        Assert.Equal(EntityMaterializationRequestStatus.Queued, materializer.RequestMaterialize(id));
        materializer.Update();
        Assert.Equal(2, loads.Count);
        var load2 = loads[1];
        Assert.True(load2.Request.Generation > load1.Request.Generation);

        // Complete generation 2 first and publish it.
        var prepared2 = tracker.CreatePrepared(id, "sector-a", load2.Request.Generation, initialValue: 200);
        load2.Tcs.SetResult(prepared2);
        materializer.Update();

        Assert.True(materializer.TryGetRepresentation(id, out var rep2));
        Assert.Equal(load2.Request.Generation, rep2.Generation);
        Assert.Equal(200, rep2.Value);

        // Now complete the stale generation 1 task (simulating a worker that finished after cancellation).
        var stalePrepared1 = tracker.CreatePrepared(id, "sector-a", load1.Request.Generation, initialValue: 100);
        load1.Tcs.SetResult(stalePrepared1);
        materializer.Update();

        // Stale result was discarded and disposed once; generation 2 representation remains untouched.
        Assert.Equal(1, stalePrepared1.DisposeCount);
        Assert.Equal(1, materializer.Stats.StaleCompletionCount);
        Assert.Equal(0, materializer.Stats.RetiredLoadCount);
        Assert.True(materializer.TryGetRepresentation(id, out var currentRep));
        Assert.Same(rep2, currentRep);
        Assert.Equal(1, tracker.PeakLiveRepresentations);

        await materializer.DisposeAsync();
        Assert.Equal(tracker.PreparedCreated, tracker.PreparedDisposed);
        Assert.Equal(tracker.RepresentationCreated, tracker.RepresentationDisposed);
    }

    [Fact]
    public async Task PermanentlyRemovedEntityIsNeverRecreatedByLateOrStagedCompletion()
    {
        var registry = new PersistentEntityRegistry<string>(capacity: 8, StringComparer.Ordinal);
        var idLoading = PersistentEntityId.FromStableKey("sector-a/crate-loading");
        var idStaged = PersistentEntityId.FromStableKey("sector-a/crate-staged");
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(idLoading, "sector-a", out _));
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(idStaged, "sector-a", out _));

        var tracker = new ResourceTracker();
        var tcsById = new Dictionary<PersistentEntityId, TaskCompletionSource<TrackedPrepared>>();
        var publishCalls = 0;

        await using var materializer = new EntityMaterializer<string, TrackedPrepared, TrackedRepresentation>(
            registry,
            prepareAsync: (req, _) =>
            {
                var tcs = new TaskCompletionSource<TrackedPrepared>(TaskCreationOptions.RunContinuationsAsynchronously);
                tcsById[req.Id] = tcs;
                return tcs.Task;
            },
            publishOnOwnerThread: (_, prepared) =>
            {
                publishCalls++;
                var rep = tracker.CreateRepresentation(prepared);
                prepared.Dispose();
                return rep;
            },
            preserveOnOwnerThread: null,
            disposePrepared: p => p.Dispose(),
            disposeRepresentation: r => r.Dispose(),
            options: new EntityMaterializerOptions { MaxConcurrentLoads = 4, MaxPublishPerUpdate = 1 });

        Assert.Equal(2, materializer.RequestMaterializeRegion("sector-a"));
        materializer.Update();

        // Complete idStaged so it becomes ReadyToPublish, while idLoading stays in-flight.
        var stagedPrepared = tracker.CreatePrepared(idStaged, "sector-a", 2);
        // Remove idStaged BEFORE Update collects it, and remove idLoading while still in-flight.
        Assert.True(registry.RemovePermanently(idStaged));
        tcsById[idStaged].SetResult(stagedPrepared);
        Assert.True(registry.RemovePermanently(idLoading));

        materializer.Update();

        // Now idLoading finishes late after permanent removal.
        var latePrepared = tracker.CreatePrepared(idLoading, "sector-a", 1);
        tcsById[idLoading].SetResult(latePrepared);
        materializer.Update();

        Assert.Equal(0, publishCalls);
        Assert.Equal(0, tracker.RepresentationCreated);
        Assert.Equal(1, stagedPrepared.DisposeCount);
        Assert.Equal(1, latePrepared.DisposeCount);
        Assert.Equal(EntityResolutionStatus.PermanentlyRemoved, registry.Resolve(idLoading));
        Assert.Equal(EntityResolutionStatus.PermanentlyRemoved, registry.Resolve(idStaged));
        Assert.Equal(EntityMaterializationRequestStatus.PermanentlyRemoved, materializer.RequestMaterialize(idLoading));
        Assert.Equal(EntityMaterializationState.Unmaterialized, materializer.GetState(idLoading));
        Assert.Equal(EntityMaterializationState.Unmaterialized, materializer.GetState(idStaged));

        await materializer.DisposeAsync();
        Assert.Equal(tracker.PreparedCreated, tracker.PreparedDisposed);
    }

    [Fact]
    public async Task PartialFailureInPrepareAndPublishIsolatesFailuresDisposesOnceAndAllowsRetry()
    {
        var registry = new PersistentEntityRegistry<string>(capacity: 8, StringComparer.Ordinal);
        var idPrepareFail = PersistentEntityId.FromStableKey("sector-a/e1");
        var idPublishFail = PersistentEntityId.FromStableKey("sector-a/e2");
        var idSuccess = PersistentEntityId.FromStableKey("sector-a/e3");
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(idPrepareFail, "sector-a", out _));
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(idPublishFail, "sector-a", out _));
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(idSuccess, "sector-a", out _));

        var tracker = new ResourceTracker();
        var tcsById = new Dictionary<PersistentEntityId, TaskCompletionSource<TrackedPrepared>>();
        var failPublishOnce = true;

        await using var materializer = new EntityMaterializer<string, TrackedPrepared, TrackedRepresentation>(
            registry,
            prepareAsync: (req, _) =>
            {
                var tcs = new TaskCompletionSource<TrackedPrepared>(TaskCreationOptions.RunContinuationsAsynchronously);
                tcsById[req.Id] = tcs;
                return tcs.Task;
            },
            publishOnOwnerThread: (req, prepared) =>
            {
                if (req.Id == idPublishFail && failPublishOnce)
                {
                    failPublishOnce = false;
                    throw new InvalidOperationException("Simulated partial publish failure.");
                }

                var rep = tracker.CreateRepresentation(prepared);
                prepared.Dispose();
                return rep;
            },
            preserveOnOwnerThread: null,
            disposePrepared: p => p.Dispose(),
            disposeRepresentation: r => r.Dispose());

        Assert.Equal(3, materializer.RequestMaterializeRegion("sector-a"));
        materializer.Update();

        // Trigger partial failures: e1 faults during prepare, e2 faults during publish, e3 succeeds.
        tcsById[idPrepareFail].SetException(new IOException("Simulated prepare failure."));
        var e2Prepared = tracker.CreatePrepared(idPublishFail, "sector-a", 2);
        var e3Prepared = tracker.CreatePrepared(idSuccess, "sector-a", 3);
        tcsById[idPublishFail].SetResult(e2Prepared);
        tcsById[idSuccess].SetResult(e3Prepared);

        materializer.Update();

        Assert.Equal(EntityMaterializationState.Failed, materializer.GetState(idPrepareFail));
        Assert.Equal(EntityMaterializationState.Failed, materializer.GetState(idPublishFail));
        Assert.Equal(EntityMaterializationState.Materialized, materializer.GetState(idSuccess));
        Assert.Equal(1, materializer.Stats.PrepareFailureCount);
        Assert.Equal(1, materializer.Stats.PublishFailureCount);
        Assert.Equal(1, materializer.Stats.PublishCount);
        Assert.Equal(1, e2Prepared.DisposeCount);
        Assert.Equal(1, e3Prepared.DisposeCount);

        // All logical records remain intact in the registry.
        Assert.Equal(EntityResolutionStatus.Alive, registry.Resolve(idPrepareFail));
        Assert.Equal(EntityResolutionStatus.Alive, registry.Resolve(idPublishFail));
        Assert.Equal(EntityResolutionStatus.Alive, registry.Resolve(idSuccess));

        // Retrying the two failed entities succeeds cleanly.
        Assert.Equal(EntityMaterializationRequestStatus.Queued, materializer.RequestMaterialize(idPrepareFail));
        Assert.Equal(EntityMaterializationRequestStatus.Queued, materializer.RequestMaterialize(idPublishFail));
        materializer.Update();

        tcsById[idPrepareFail].SetResult(tracker.CreatePrepared(idPrepareFail, "sector-a", 4));
        tcsById[idPublishFail].SetResult(tracker.CreatePrepared(idPublishFail, "sector-a", 5));
        materializer.Update();

        Assert.True(materializer.IsMaterialized(idPrepareFail));
        Assert.True(materializer.IsMaterialized(idPublishFail));
        Assert.True(materializer.IsMaterialized(idSuccess));
        Assert.Equal(3, materializer.Stats.MaterializedCount);

        await materializer.DisposeAsync();
        Assert.Equal(tracker.PreparedCreated, tracker.PreparedDisposed);
        Assert.Equal(tracker.RepresentationCreated, tracker.RepresentationDisposed);
        Assert.Equal(0, tracker.LiveRepresentations);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TransferDuringLoadMaintainsSingleRepresentationRegardlessOfCompletionOrder(bool staleCompletesFirst)
    {
        var registry = new PersistentEntityRegistry<string>(capacity: 8, StringComparer.Ordinal);
        var id = PersistentEntityId.FromStableKey("region-a/courier-01");
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(id, "region-a", out _));

        var tracker = new ResourceTracker();
        var loads = new List<(EntityMaterializationRequest<string> Request, CancellationToken Token, TaskCompletionSource<TrackedPrepared> Tcs)>();

        await using var materializer = new EntityMaterializer<string, TrackedPrepared, TrackedRepresentation>(
            registry,
            prepareAsync: (req, ct) =>
            {
                var tcs = new TaskCompletionSource<TrackedPrepared>(TaskCreationOptions.RunContinuationsAsynchronously);
                loads.Add((req, ct, tcs));
                return tcs.Task;
            },
            publishOnOwnerThread: (_, prepared) =>
            {
                var rep = tracker.CreateRepresentation(prepared);
                prepared.Dispose();
                return rep;
            },
            preserveOnOwnerThread: null,
            disposePrepared: p => p.Dispose(),
            disposeRepresentation: r => r.Dispose());

        // Start load for region-a.
        Assert.Equal(1, materializer.RequestMaterializeRegion("region-a"));
        materializer.Update();
        Assert.Single(loads);
        var loadA = loads[0];
        Assert.Equal("region-a", loadA.Request.Region);

        // Transfer A -> B while loadA is in flight, then region-b requests materialization.
        Assert.Equal(EntityTransferStatus.Transferred, registry.TryTransfer(id, "region-b"));
        Assert.Equal(1, materializer.RequestMaterializeRegion("region-b"));
        Assert.True(loadA.Token.IsCancellationRequested);

        materializer.Update();
        Assert.Equal(2, loads.Count);
        var loadB = loads[1];
        Assert.Equal("region-b", loadB.Request.Region);

        var preparedA = tracker.CreatePrepared(id, "region-a", loadA.Request.Generation, initialValue: 1);
        var preparedB = tracker.CreatePrepared(id, "region-b", loadB.Request.Generation, initialValue: 2);

        if (staleCompletesFirst)
        {
            loadA.Tcs.SetResult(preparedA);
            materializer.Update();
            Assert.False(materializer.IsMaterialized(id));

            loadB.Tcs.SetResult(preparedB);
            materializer.Update();
        }
        else
        {
            loadB.Tcs.SetResult(preparedB);
            materializer.Update();
            Assert.True(materializer.IsMaterialized(id));

            loadA.Tcs.SetResult(preparedA);
            materializer.Update();
        }

        // Single representation exists, belonging to region-b, and stale region-a prepared data was disposed once.
        Assert.Equal(1, tracker.LiveRepresentations);
        Assert.Equal(1, tracker.PeakLiveRepresentations);
        Assert.True(materializer.TryGetRepresentation(id, out var rep));
        Assert.Equal("region-b", rep.Region);
        Assert.Equal(2, rep.Value);
        Assert.Equal(1, preparedA.DisposeCount);
        Assert.Equal(1, preparedB.DisposeCount);
        Assert.Equal(1, materializer.Stats.StaleCompletionCount);

        await materializer.DisposeAsync();
        Assert.Equal(tracker.PreparedCreated, tracker.PreparedDisposed);
        Assert.Equal(tracker.RepresentationCreated, tracker.RepresentationDisposed);
    }

    [Fact]
    public async Task TransferDuringRegionUnloadPreservesSingleLiveRepresentationUntilDestinationUnloads()
    {
        var registry = new PersistentEntityRegistry<string>(capacity: 8, StringComparer.Ordinal);
        var id = PersistentEntityId.FromStableKey("region-a/rover-01");
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(id, "region-a", out _));

        var tracker = new ResourceTracker();
        var preservedContexts = new List<EntityDematerializationContext<string>>();
        var pending = new Queue<TaskCompletionSource<TrackedPrepared>>();

        await using var materializer = new EntityMaterializer<string, TrackedPrepared, TrackedRepresentation>(
            registry,
            prepareAsync: (_, _) =>
            {
                var tcs = new TaskCompletionSource<TrackedPrepared>(TaskCreationOptions.RunContinuationsAsynchronously);
                pending.Enqueue(tcs);
                return tcs.Task;
            },
            publishOnOwnerThread: (_, prepared) =>
            {
                var rep = tracker.CreateRepresentation(prepared);
                prepared.Dispose();
                return rep;
            },
            preserveOnOwnerThread: (ctx, _) => preservedContexts.Add(ctx),
            disposePrepared: p => p.Dispose(),
            disposeRepresentation: r => r.Dispose());

        // Materialize in region-a.
        Assert.Equal(1, materializer.RequestMaterializeRegion("region-a"));
        materializer.Update();
        pending.Dequeue().SetResult(tracker.CreatePrepared(id, "region-a", 1, initialValue: 77));
        materializer.Update();
        Assert.True(materializer.TryGetRepresentation(id, out var repA));

        // Transfer A -> B, then unload region-a: live representation must stay active under region-b.
        Assert.Equal(EntityTransferStatus.Transferred, registry.TryTransfer(id, "region-b"));
        Assert.Equal(0, materializer.DematerializeRegion("region-a"));
        Assert.True(materializer.TryGetRepresentation(id, out var repAfterUnloadA));
        Assert.Same(repA, repAfterUnloadA);
        Assert.Equal(1, tracker.LiveRepresentations);
        Assert.Empty(preservedContexts);

        // Requesting region-b materialization does not duplicate the already-live representation.
        Assert.Equal(0, materializer.RequestMaterializeRegion("region-b"));
        Assert.Equal(1, tracker.LiveRepresentations);
        Assert.Equal(1, tracker.PeakLiveRepresentations);

        // Unloading region-b now preserves and disposes the representation exactly once.
        Assert.Equal(1, materializer.DematerializeRegion("region-b"));
        Assert.Equal(0, tracker.LiveRepresentations);
        Assert.Single(preservedContexts);
        Assert.Equal("region-b", preservedContexts[0].Region);
        Assert.Equal(EntityDematerializationReason.RegionUnloaded, preservedContexts[0].Reason);
        Assert.Equal(1, repA.DisposeCount);

        await materializer.DisposeAsync();
        Assert.Equal(tracker.PreparedCreated, tracker.PreparedDisposed);
        Assert.Equal(tracker.RepresentationCreated, tracker.RepresentationDisposed);
    }

    [Fact]
    public async Task SlotReuseInvalidatesStaleLoadForPriorHandle()
    {
        var registry = new PersistentEntityRegistry<string>(capacity: 1, StringComparer.Ordinal);
        var id = PersistentEntityId.FromStableKey("sector-a/reloaded-slot");
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(id, "sector-a", out var handle1));

        var tracker = new ResourceTracker();
        var pending = new Queue<TaskCompletionSource<TrackedPrepared>>();

        await using var materializer = new EntityMaterializer<string, TrackedPrepared, TrackedRepresentation>(
            registry,
            prepareAsync: (_, _) =>
            {
                var tcs = new TaskCompletionSource<TrackedPrepared>(TaskCreationOptions.RunContinuationsAsynchronously);
                pending.Enqueue(tcs);
                return tcs.Task;
            },
            publishOnOwnerThread: (_, prepared) =>
            {
                var rep = tracker.CreateRepresentation(prepared);
                prepared.Dispose();
                return rep;
            },
            preserveOnOwnerThread: null,
            disposePrepared: p => p.Dispose(),
            disposeRepresentation: r => r.Dispose());

        Assert.Equal(EntityMaterializationRequestStatus.Queued, materializer.RequestMaterialize(id));
        materializer.Update();
        var tcs1 = pending.Dequeue();

        // Logical unload + immediate re-register reuses slot index 0 with a new SlotHandle generation.
        Assert.True(registry.Unload(handle1));
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(id, "sector-a", out var handle2));
        Assert.Equal(handle1.Index, handle2.Index);
        Assert.NotEqual(handle1.Generation, handle2.Generation);

        // Stale completion for handle1 is rejected and disposed once.
        var stalePrepared = tracker.CreatePrepared(id, "sector-a", 1, initialValue: 10);
        tcs1.SetResult(stalePrepared);
        materializer.Update();

        Assert.False(materializer.IsMaterialized(id));
        Assert.Equal(1, stalePrepared.DisposeCount);
        Assert.Equal(1, materializer.Stats.StaleCompletionCount);

        // Fresh materialization for handle2 publishes cleanly.
        Assert.Equal(EntityMaterializationRequestStatus.Queued, materializer.RequestMaterialize(id));
        materializer.Update();
        var tcs2 = pending.Dequeue();
        tcs2.SetResult(tracker.CreatePrepared(id, "sector-a", 2, initialValue: 20));
        materializer.Update();

        Assert.True(materializer.TryGetRepresentation(id, out var rep2));
        Assert.Equal(20, rep2.Value);

        await materializer.DisposeAsync();
        Assert.Equal(tracker.PreparedCreated, tracker.PreparedDisposed);
        Assert.Equal(tracker.RepresentationCreated, tracker.RepresentationDisposed);
    }

    [Fact]
    public void OffThreadPreparationPublishesStrictlyOnOwnerThreadAndEnforcesThreadAffinity()
    {
        var testToken = TestContext.Current.CancellationToken;
        Exception? threadFailure = null;
        var ownerThread = new Thread(() =>
        {
            try
            {
                var ownerThreadId = Environment.CurrentManagedThreadId;
                var registry = new PersistentEntityRegistry<string>(capacity: 4, StringComparer.Ordinal);
                var id = PersistentEntityId.FromStableKey("sector-a/worker-test");
                Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(id, "sector-a", out _));

                var tracker = new ResourceTracker();
                using var allowPrepareFinish = new ManualResetEventSlim(false);
                using var prepareDone = new ManualResetEventSlim(false);
                var prepareThreadId = -1;
                var publishThreadId = -1;
                var preserveThreadId = -1;
                var disposeThreadId = -1;

                var materializer = new EntityMaterializer<string, TrackedPrepared, TrackedRepresentation>(
                    registry,
                    prepareAsync: (req, ct) => Task.Run(() =>
                    {
                        allowPrepareFinish.Wait(ct);
                        prepareThreadId = Environment.CurrentManagedThreadId;
                        var prepared = tracker.CreatePrepared(req.Id, req.Region, req.Generation);
                        prepareDone.Set();
                        return prepared;
                    }, ct),
                    publishOnOwnerThread: (_, prepared) =>
                    {
                        publishThreadId = Environment.CurrentManagedThreadId;
                        var rep = tracker.CreateRepresentation(prepared);
                        prepared.Dispose();
                        return rep;
                    },
                    preserveOnOwnerThread: (_, _) => preserveThreadId = Environment.CurrentManagedThreadId,
                    disposePrepared: p => p.Dispose(),
                    disposeRepresentation: r =>
                    {
                        disposeThreadId = Environment.CurrentManagedThreadId;
                        r.Dispose();
                    },
                    options: new EntityMaterializerOptions { EnforceStrictThreadAffinity = true });

                try
                {
                    // Non-owner thread access throws.
                    var crossThreadEx = Assert.Throws<AggregateException>(() =>
                        Task.Run(() => materializer.Update(), testToken).Wait(testToken));
                    Assert.IsType<InvalidOperationException>(crossThreadEx.InnerException);
                    var disposalError = Assert.Throws<AggregateException>(() =>
                        Task.Run(async () => await materializer.DisposeAsync(), testToken).Wait(testToken));
                    Assert.IsType<InvalidOperationException>(disposalError.InnerException);

                    Assert.Equal(EntityMaterializationRequestStatus.Queued, materializer.RequestMaterialize(id));
                    materializer.Update();
                    Assert.Equal(EntityMaterializationState.Loading, materializer.GetState(id));

                    allowPrepareFinish.Set();
                    Assert.True(prepareDone.Wait(TimeSpan.FromSeconds(5)));

                    // Poll deterministically on the pinned owner thread until the worker Task finishes returning.
                    var spins = 0;
                    while (materializer.GetState(id) == EntityMaterializationState.Loading && spins++ < 100_000)
                    {
                        Thread.Yield();
                        materializer.Update();
                    }

                    Assert.True(materializer.IsMaterialized(id));
                    Assert.NotEqual(ownerThreadId, prepareThreadId);
                    Assert.Equal(ownerThreadId, publishThreadId);

                    Assert.True(materializer.Dematerialize(id));
                    Assert.Equal(ownerThreadId, preserveThreadId);
                    Assert.Equal(ownerThreadId, disposeThreadId);
                }
                finally
                {
                    materializer.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }

                Assert.Equal(tracker.PreparedCreated, tracker.PreparedDisposed);
                Assert.Equal(tracker.RepresentationCreated, tracker.RepresentationDisposed);
            }
            catch (Exception ex)
            {
                threadFailure = ex;
            }
        })
        {
            IsBackground = true
        };

        ownerThread.Start();
        Assert.True(ownerThread.Join(TimeSpan.FromSeconds(10)));
        if (threadFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(threadFailure).Throw();
    }

    [Fact]
    public async Task ComposesWithWorldRegionStreamerToMaterializePreserveAndReloadAcrossRegions()
    {
        var registry = new PersistentEntityRegistry<string>(capacity: 16, StringComparer.Ordinal);
        var idA = PersistentEntityId.FromStableKey("region-a/switch");
        var idB = PersistentEntityId.FromStableKey("region-b/gate");
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(idA, "region-a", out _));
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(idB, "region-b", out _));

        var durableValues = new Dictionary<PersistentEntityId, int> { [idA] = 1, [idB] = 2 };
        var tracker = new ResourceTracker();
        var regionLoads = new Dictionary<string, TaskCompletionSource<object>>(StringComparer.Ordinal);
        var entityLoads = new Dictionary<PersistentEntityId, TaskCompletionSource<TrackedPrepared>>();

        await using var materializer = new EntityMaterializer<string, TrackedPrepared, TrackedRepresentation>(
            registry,
            prepareAsync: (req, _) =>
            {
                var tcs = new TaskCompletionSource<TrackedPrepared>(TaskCreationOptions.RunContinuationsAsynchronously);
                entityLoads[req.Id] = tcs;
                return tcs.Task;
            },
            publishOnOwnerThread: (_, prepared) =>
            {
                var rep = tracker.CreateRepresentation(prepared);
                prepared.Dispose();
                return rep;
            },
            preserveOnOwnerThread: (ctx, rep) => durableValues[ctx.Id] = rep.Value,
            disposePrepared: p => p.Dispose(),
            disposeRepresentation: r => r.Dispose());

        var regions = new[]
        {
            new WorldRegionDescriptor("region-a", new Vector3(-5, -5, -5), new Vector3(5, 5, 5), 1024),
            new WorldRegionDescriptor("region-b", new Vector3(45, -5, -5), new Vector3(55, 5, 5), 1024)
        };

        await using var streamer = new WorldRegionStreamer<object>(
            regions,
            loadAsync: (desc, _, _) =>
            {
                var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                regionLoads[desc.RegionId] = tcs;
                return tcs.Task;
            },
            publishOnOwnerThread: (desc, _) => materializer.RequestMaterializeRegion(desc.RegionId),
            unpublishOnOwnerThread: (desc, _) => materializer.DematerializeRegion(desc.RegionId),
            disposePayload: _ => { },
            options: new WorldRegionStreamerOptions
            {
                MaxResidentRegions = 1,
                MaxConcurrentLoads = 1,
                MaxPublishPerUpdate = 1,
                EnterRadiusMeters = 10f,
                ExitRadiusMeters = 15f
            });

        // Enter region-a, complete region load and entity preparation.
        streamer.Update(Vector3.Zero);
        regionLoads["region-a"].SetResult(new object());
        streamer.Update(Vector3.Zero);
        materializer.Update();
        entityLoads[idA].SetResult(tracker.CreatePrepared(idA, "region-a", 1, durableValues[idA]));
        materializer.Update();

        Assert.True(materializer.TryGetRepresentation(idA, out var repA1));
        repA1.Value = 99;

        // Move to region-b: region-a evicts and dematerializes idA (preserving 99) while keeping idA logically Alive.
        streamer.Update(new Vector3(50, 0, 0));
        Assert.False(materializer.IsMaterialized(idA));
        Assert.Equal(99, durableValues[idA]);
        Assert.Equal(EntityResolutionStatus.Alive, registry.Resolve(idA));

        regionLoads["region-b"].SetResult(new object());
        streamer.Update(new Vector3(50, 0, 0));
        materializer.Update();
        entityLoads[idB].SetResult(tracker.CreatePrepared(idB, "region-b", 2, durableValues[idB]));
        materializer.Update();
        Assert.True(materializer.IsMaterialized(idB));

        // Return to region-a: idA re-materializes with preserved value 99.
        streamer.Update(Vector3.Zero);
        regionLoads["region-a"].SetResult(new object());
        streamer.Update(Vector3.Zero);
        materializer.Update();
        entityLoads[idA].SetResult(tracker.CreatePrepared(idA, "region-a", 3, durableValues[idA]));
        materializer.Update();

        Assert.True(materializer.TryGetRepresentation(idA, out var repA2));
        Assert.Equal(99, repA2.Value);
        Assert.False(materializer.IsMaterialized(idB));

        await streamer.DisposeAsync();
        await materializer.DisposeAsync();
        Assert.Equal(tracker.PreparedCreated, tracker.PreparedDisposed);
        Assert.Equal(tracker.RepresentationCreated, tracker.RepresentationDisposed);
        Assert.Equal(0, tracker.LiveRepresentations);
    }

    private sealed class PhysicsEntityRep(PhysicsBodyId bodyId)
    {
        public PhysicsBodyId BodyId { get; } = bodyId;
        public int DisposeCount { get; private set; }

        public void MarkDisposed()
        {
            DisposeCount++;
            Assert.Equal(1, DisposeCount);
        }
    }

    [Fact]
    public async Task ComposesWithGridChunkResidencyActivationQueueAndPhysicsHibernation()
    {
        using var physics = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        var residency = new GridChunkResidency(gridWidth: 5, gridHeight: 1, chunkSizeMeters: 10f, activeRadiusChunks: 0, backgroundRadiusChunks: 1);
        var activationQueue = new ChunkActivationQueue(width: 5, height: 1);
        var hibernation = new ChunkPhysicsHibernationCoordinator(initialCapacity: 8);
        var registry = new PersistentEntityRegistry<GridChunkCoord>(capacity: 8);

        var chunk0 = new GridChunkCoord(0, 0);
        var entity0 = PersistentEntityId.FromStableKey("chunk-0-0/cargo");
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(entity0, chunk0, out _));

        var savedPositions = new Dictionary<PersistentEntityId, Vector3>
        {
            [entity0] = new Vector3(5f, 3f, 5f)
        };
        var pendingLoads = new Dictionary<PersistentEntityId, TaskCompletionSource<Vector3[]>>();

        await using var materializer = new EntityMaterializer<GridChunkCoord, Vector3[], PhysicsEntityRep>(
            registry,
            prepareAsync: (req, _) =>
            {
                var tcs = new TaskCompletionSource<Vector3[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                pendingLoads[req.Id] = tcs;
                return tcs.Task;
            },
            publishOnOwnerThread: (_, preparedPos) =>
            {
                var body = physics.AddDynamicBox(new Vector3(1f), preparedPos[0], mass: 10f);
                hibernation.Register(body);
                return new PhysicsEntityRep(body);
            },
            preserveOnOwnerThread: (ctx, rep) =>
            {
                savedPositions[ctx.Id] = physics.GetBodyState(rep.BodyId).Position;
            },
            disposePrepared: _ => { },
            disposeRepresentation: rep =>
            {
                hibernation.Unregister(rep.BodyId);
                physics.RemoveBody(rep.BodyId);
                rep.MarkDisposed();
            });

        var transitionBuffer = new GridChunkTransition[8];

        void StepGrid(Vector3 focus)
        {
            var count = residency.Update(focus, transitionBuffer);
            for (var i = 0; i < count; i++)
            {
                var t = transitionBuffer[i];
                var chunkIndex = t.Coord.Z * residency.GridWidth + t.Coord.X;
                if (t.Current == GridResidencyTier.Active)
                {
                    activationQueue.Enqueue(chunkIndex);
                }
                else if (t.Current == GridResidencyTier.Unloaded)
                {
                    activationQueue.Remove(chunkIndex);
                    materializer.DematerializeRegion(t.Coord);
                }
            }

            var focusCoord = GridChunkCoord.FromWorldPositionClamped(focus, residency.ChunkSizeMeters, residency.GridWidth, residency.GridHeight);
            while (activationQueue.TryTakeNearest(focusCoord, out var idx))
            {
                var coord = new GridChunkCoord(idx % residency.GridWidth, idx / residency.GridWidth);
                materializer.RequestMaterializeRegion(coord);
            }

            materializer.Update();
            hibernation.Update(physics, residency, static (r, pos) =>
                r.GetTier(GridChunkCoord.FromWorldPositionClamped(pos, r.ChunkSizeMeters, r.GridWidth, r.GridHeight)) == GridResidencyTier.Active);
        }

        // 1. Focus at chunk (0,0): Active -> queued in ChunkActivationQueue -> materialized with live physics body.
        StepGrid(new Vector3(5f, 0f, 5f));
        pendingLoads[entity0].SetResult([savedPositions[entity0]]);
        StepGrid(new Vector3(5f, 0f, 5f));

        Assert.True(materializer.TryGetRepresentation(entity0, out var rep));
        Assert.False(hibernation.IsFrozen(rep.BodyId));

        // 2. Move focus to chunk (1,0): chunk (0,0) transitions Active -> Background.
        // Representation stays materialized, but physics body hibernates (frozen) to prevent void falls.
        StepGrid(new Vector3(15f, 0f, 5f));
        Assert.True(materializer.IsMaterialized(entity0));
        Assert.True(hibernation.IsFrozen(rep.BodyId));

        // 3. Move focus to chunk (3,0): chunk (0,0) transitions Background -> Unloaded.
        // Entity dematerializes, preserves position, unregisters & removes physics body once, logical record stays Alive.
        StepGrid(new Vector3(35f, 0f, 5f));
        Assert.False(materializer.IsMaterialized(entity0));
        Assert.Equal(1, rep.DisposeCount);
        Assert.Equal(0, hibernation.TrackedCount);
        Assert.Equal(EntityResolutionStatus.Alive, registry.Resolve(entity0));

        await materializer.DisposeAsync();
    }

    [Fact]
    public async Task SteadyStateUpdateWithMaterializedEntitiesAllocatesZeroBytes()
    {
        var registry = new PersistentEntityRegistry<int>(capacity: 8);
        var id1 = registry.AllocateId();
        var id2 = registry.AllocateId();
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(id1, 1, out _));
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(id2, 1, out _));

        var prepared1 = new object();
        var prepared2 = new object();
        var rep1 = new object();
        var rep2 = new object();

        await using var materializer = new EntityMaterializer<int, object, object>(
            registry,
            prepareAsync: (req, _) => Task.FromResult(req.Id == id1 ? prepared1 : prepared2),
            publishOnOwnerThread: (req, _) => req.Id == id1 ? rep1 : rep2,
            preserveOnOwnerThread: null,
            disposePrepared: _ => { },
            disposeRepresentation: _ => { });

        Assert.Equal(2, materializer.RequestMaterializeRegion(1));
        materializer.Update(); // starts loads
        materializer.Update(); // collects & publishes
        Assert.Equal(2, materializer.Stats.MaterializedCount);

        // Warm up steady-state Update path.
        materializer.Update();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++)
            materializer.Update();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0L, allocated);
        await materializer.DisposeAsync();
    }
}
