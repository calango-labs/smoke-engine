using Smoke.Core;
using System.Diagnostics.CodeAnalysis;

namespace Smoke.World;

/// <summary>Transient materialization lifecycle state of a logical entity.</summary>
public enum EntityMaterializationState : byte
{
    /// <summary>No active representation or pending materialization work.</summary>
    Unmaterialized = 0,

    /// <summary>Waiting for an available load slot to begin off-thread preparation.</summary>
    Queued = 1,

    /// <summary>Off-thread preparation is currently in flight.</summary>
    Loading = 2,

    /// <summary>Prepared data is staged and waiting for owner-thread publication.</summary>
    ReadyToPublish = 3,

    /// <summary>A live transient representation is published on the owner thread.</summary>
    Materialized = 4,

    /// <summary>Preparation or publication failed; the logical record remains intact and may be retried.</summary>
    Failed = 5
}

/// <summary>Reason why a materialized transient representation is being torn down.</summary>
public enum EntityDematerializationReason : byte
{
    /// <summary>Caller explicitly requested dematerialization of this entity.</summary>
    Requested = 0,

    /// <summary>The entity's owning region was dematerialized or unloaded.</summary>
    RegionUnloaded = 1,

    /// <summary>The logical entity was unloaded from <see cref="PersistentEntityRegistry{TRegionKey}"/>.</summary>
    LogicalUnloaded = 2,

    /// <summary>The logical entity was permanently removed (tombstoned).</summary>
    PermanentlyRemoved = 3,

    /// <summary>The materializer itself is being disposed.</summary>
    Disposing = 4
}

/// <summary>Outcome of requesting materialization for a <see cref="PersistentEntityId"/>.</summary>
public enum EntityMaterializationRequestStatus : byte
{
    Queued = 0,
    AlreadyMaterialized = 1,
    AlreadyInProgress = 2,
    InvalidId = 3,
    NotLoaded = 4,
    PermanentlyRemoved = 5
}

/// <summary>
/// Immutable snapshot of logical identity, temporary slot handle, owning region, and materialization
/// generation passed to off-thread preparation and owner-thread publication callbacks.
/// </summary>
public readonly record struct EntityMaterializationRequest<TRegionKey>(
    PersistentEntityId Id,
    SlotHandle Handle,
    TRegionKey Region,
    ulong Generation)
    where TRegionKey : notnull;

/// <summary>
/// Context passed to the preservation callback immediately before a transient representation is disposed.
/// </summary>
public readonly record struct EntityDematerializationContext<TRegionKey>(
    PersistentEntityId Id,
    SlotHandle Handle,
    TRegionKey Region,
    ulong Generation,
    EntityDematerializationReason Reason)
    where TRegionKey : notnull;

/// <summary>Configuration budgets and affinity checks for <see cref="EntityMaterializer{TRegionKey, TPrepared, TRepresentation}"/>.</summary>
public sealed record EntityMaterializerOptions
{
    public int MaxConcurrentLoads { get; init; } = 4;
    public int MaxPublishPerUpdate { get; init; } = 4;

    /// <summary>When true, throws if owner-thread methods are called from a different OS thread than the constructor.</summary>
    public bool EnforceStrictThreadAffinity { get; init; } = true;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxConcurrentLoads);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxPublishPerUpdate);
    }
}

/// <summary>Point-in-time counters for entity materialization lifecycle activity.</summary>
public readonly record struct EntityMaterializerStats(
    int QueuedCount,
    int InFlightLoadCount,
    int ReadyToPublishCount,
    int MaterializedCount,
    int FailedCount,
    int RetiredLoadCount,
    int PublishCount,
    int DematerializeCount,
    int CancellationCount,
    int StaleCompletionCount,
    int PrepareFailureCount,
    int PublishFailureCount);

/// <summary>
/// Explicit opt-in coordinator bridging durable logical records in <see cref="PersistentEntityRegistry{TRegionKey}"/>
/// with transient materialized representations. Prepares data asynchronously off the scene thread, validates
/// entity ID, slot handle, region, and generation before publishing on the owner thread, preserves transient
/// state before disposal, guarantees single disposal of prepared and materialized resources, and never erases
/// or tombstones logical records when dematerializing.
/// </summary>
public sealed class EntityMaterializer<TRegionKey, TPrepared, TRepresentation> : IAsyncDisposable
    where TRegionKey : notnull
    where TPrepared : class
    where TRepresentation : class
{
    private const int MaxRecycledEntries = 128;

    private sealed class MaterializationEntry
    {
        public PersistentEntityId Id;
        public SlotHandle Handle;
        public TRegionKey Region = default!;
        public ulong Generation;
        public EntityMaterializationState State;
        public TPrepared? StagedPrepared;
        public TRepresentation? Representation;
        public CancellationTokenSource? ActiveCts;
        public Task<TPrepared>? ActiveTask;
        public ulong ActiveTaskGeneration;

        public void Reset()
        {
            Id = PersistentEntityId.Invalid;
            Handle = SlotHandle.Invalid;
            Region = default!;
            Generation = 0;
            State = EntityMaterializationState.Unmaterialized;
            StagedPrepared = null;
            Representation = null;
            ActiveCts = null;
            ActiveTask = null;
            ActiveTaskGeneration = 0;
        }
    }

    private readonly record struct RetiredLoad(
        Task<TPrepared> Task,
        CancellationTokenSource Cts);

    private readonly PersistentEntityRegistry<TRegionKey> _registry;
    private readonly IEqualityComparer<TRegionKey> _regionComparer;
    private readonly Func<EntityMaterializationRequest<TRegionKey>, CancellationToken, Task<TPrepared>> _prepareAsync;
    private readonly Func<EntityMaterializationRequest<TRegionKey>, TPrepared, TRepresentation> _publishOnOwnerThread;
    private readonly Action<EntityDematerializationContext<TRegionKey>, TRepresentation>? _preserveOnOwnerThread;
    private readonly Action<TPrepared> _disposePrepared;
    private readonly Action<TRepresentation> _disposeRepresentation;
    private readonly EntityMaterializerOptions _options;
    private readonly int _ownerThreadId;

    private readonly List<MaterializationEntry> _entries = [];
    private readonly Dictionary<PersistentEntityId, MaterializationEntry> _entriesById = [];
    private readonly Stack<MaterializationEntry> _recycledEntries = new();
    private readonly List<RetiredLoad> _retiredLoads = [];
    private PersistentEntityId[] _regionScratch = [];

    private ulong _nextGeneration = 1;
    private bool _disposed;

    private int _queuedCount;
    private int _inFlightCount;
    private int _readyToPublishCount;
    private int _materializedCount;
    private int _failedCount;
    private int _publishCount;
    private int _dematerializeCount;
    private int _cancellationCount;
    private int _staleCompletionCount;
    private int _prepareFailureCount;
    private int _publishFailureCount;

    public EntityMaterializer(
        PersistentEntityRegistry<TRegionKey> registry,
        Func<EntityMaterializationRequest<TRegionKey>, CancellationToken, Task<TPrepared>> prepareAsync,
        Func<EntityMaterializationRequest<TRegionKey>, TPrepared, TRepresentation> publishOnOwnerThread,
        Action<EntityDematerializationContext<TRegionKey>, TRepresentation>? preserveOnOwnerThread,
        Action<TPrepared> disposePrepared,
        Action<TRepresentation> disposeRepresentation,
        EntityMaterializerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(prepareAsync);
        ArgumentNullException.ThrowIfNull(publishOnOwnerThread);
        ArgumentNullException.ThrowIfNull(disposePrepared);
        ArgumentNullException.ThrowIfNull(disposeRepresentation);

        _options = options ?? new EntityMaterializerOptions();
        _options.Validate();

        _registry = registry;
        _regionComparer = registry.RegionComparer;
        _prepareAsync = prepareAsync;
        _publishOnOwnerThread = publishOnOwnerThread;
        _preserveOnOwnerThread = preserveOnOwnerThread;
        _disposePrepared = disposePrepared;
        _disposeRepresentation = disposeRepresentation;
        _ownerThreadId = Environment.CurrentManagedThreadId;
    }

    public EntityMaterializerStats Stats
    {
        get
        {
            AssertOwnerThread();
            return new EntityMaterializerStats(
                _queuedCount,
                _inFlightCount,
                _readyToPublishCount,
                _materializedCount,
                _failedCount,
                _retiredLoads.Count,
                _publishCount,
                _dematerializeCount,
                _cancellationCount,
                _staleCompletionCount,
                _prepareFailureCount,
                _publishFailureCount);
        }
    }

    public EntityMaterializationState GetState(PersistentEntityId id)
    {
        AssertOwnerThread();
        return id.IsValid && _entriesById.TryGetValue(id, out var entry)
            ? entry.State
            : EntityMaterializationState.Unmaterialized;
    }

    public bool IsMaterialized(PersistentEntityId id) =>
        GetState(id) == EntityMaterializationState.Materialized;

    public bool TryGetRepresentation(PersistentEntityId id, [NotNullWhen(true)] out TRepresentation? representation)
    {
        AssertOwnerThread();
        if (id.IsValid &&
            _entriesById.TryGetValue(id, out var entry) &&
            entry.State == EntityMaterializationState.Materialized &&
            entry.Representation is not null)
        {
            representation = entry.Representation;
            return true;
        }

        representation = null;
        return false;
    }

    /// <summary>
    /// Requests materialization of a live logical entity in <see cref="PersistentEntityRegistry{TRegionKey}"/>.
    /// If an obsolete load is in progress for a prior region or handle, cancels and retires it before queuing
    /// a fresh load with a higher generation.
    /// </summary>
    public EntityMaterializationRequestStatus RequestMaterialize(PersistentEntityId id)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AssertOwnerThread();

        var resolution = _registry.Resolve(id, out var record);
        if (resolution != EntityResolutionStatus.Alive)
        {
            return resolution switch
            {
                EntityResolutionStatus.Invalid => EntityMaterializationRequestStatus.InvalidId,
                EntityResolutionStatus.PermanentlyRemoved => EntityMaterializationRequestStatus.PermanentlyRemoved,
                _ => EntityMaterializationRequestStatus.NotLoaded
            };
        }

        if (_entriesById.TryGetValue(id, out var existing))
        {
            if (existing.State == EntityMaterializationState.Materialized)
            {
                if (existing.Handle == record.Handle)
                {
                    // Same live logical entity (possibly transferred to a new region): keep single representation.
                    existing.Region = record.CurrentRegion;
                    return EntityMaterializationRequestStatus.AlreadyMaterialized;
                }

                TeardownEntry(existing, EntityDematerializationReason.LogicalUnloaded, countAsStale: false);
            }
            else if (existing.State is EntityMaterializationState.Queued
                     or EntityMaterializationState.Loading
                     or EntityMaterializationState.ReadyToPublish)
            {
                if (existing.Handle == record.Handle &&
                    _regionComparer.Equals(existing.Region, record.CurrentRegion))
                {
                    return EntityMaterializationRequestStatus.AlreadyInProgress;
                }

                TeardownEntry(existing, EntityDematerializationReason.Requested, countAsStale: false);
            }
            else if (existing.State == EntityMaterializationState.Failed)
            {
                TeardownEntry(existing, EntityDematerializationReason.Requested, countAsStale: false);
            }
        }

        var entry = RentEntry(id, record.Handle, record.CurrentRegion);
        _entries.Add(entry);
        _entriesById.Add(id, entry);
        _queuedCount++;
        return EntityMaterializationRequestStatus.Queued;
    }

    /// <summary>
    /// Requests materialization for every live logical entity currently owned by <paramref name="region"/>.
    /// Returns the number of newly queued entities.
    /// </summary>
    public int RequestMaterializeRegion(TRegionKey region)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AssertOwnerThread();
        if (region is null)
            throw new ArgumentNullException(nameof(region));

        var count = _registry.GetRegionEntityCount(region);
        if (count == 0)
            return 0;

        if (_regionScratch.Length < count)
            _regionScratch = new PersistentEntityId[count];

        var copied = _registry.CopyRegionEntities(region, _regionScratch.AsSpan(0, count));
        var queued = 0;
        for (var i = 0; i < copied; i++)
        {
            if (RequestMaterialize(_regionScratch[i]) == EntityMaterializationRequestStatus.Queued)
                queued++;
        }

        return queued;
    }

    /// <summary>
    /// Dematerializes or cancels the transient representation for <paramref name="id"/> without modifying
    /// or tombstoning its logical record in <see cref="PersistentEntityRegistry{TRegionKey}"/>.
    /// </summary>
    public bool Dematerialize(
        PersistentEntityId id,
        EntityDematerializationReason reason = EntityDematerializationReason.Requested)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AssertOwnerThread();

        if (!id.IsValid || !_entriesById.TryGetValue(id, out var entry))
            return false;

        TeardownEntry(entry, reason, countAsStale: false);
        return true;
    }

    /// <summary>
    /// Dematerializes or cancels transient representations belonging to <paramref name="region"/> without
    /// modifying logical records. Entities that have already transferred to another region keep their live
    /// representation intact; obsolete in-flight loads targeted at <paramref name="region"/> are cancelled.
    /// </summary>
    public int DematerializeRegion(TRegionKey region)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AssertOwnerThread();
        if (region is null)
            throw new ArgumentNullException(nameof(region));

        var removed = 0;
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            var entry = _entries[i];
            var resolution = _registry.Resolve(entry.Id, out var record);
            if (resolution == EntityResolutionStatus.Alive && record.Handle == entry.Handle)
            {
                if (_regionComparer.Equals(record.CurrentRegion, region))
                {
                    TeardownEntryAt(i, EntityDematerializationReason.RegionUnloaded, countAsStale: false);
                    removed++;
                }
                else if (entry.State == EntityMaterializationState.Materialized)
                {
                    // Transferred out of this region while materialized: keep its single live representation.
                    entry.Region = record.CurrentRegion;
                }
                else if (_regionComparer.Equals(entry.Region, region))
                {
                    // Pending load was targeted at the unloading region, while the entity moved elsewhere.
                    TeardownEntryAt(i, EntityDematerializationReason.RegionUnloaded, countAsStale: false);
                    removed++;
                }
            }
            else if (_regionComparer.Equals(entry.Region, region))
            {
                var reason = resolution == EntityResolutionStatus.PermanentlyRemoved
                    ? EntityDematerializationReason.PermanentlyRemoved
                    : EntityDematerializationReason.LogicalUnloaded;
                TeardownEntryAt(i, reason, countAsStale: false);
                removed++;
            }
        }

        return removed;
    }

    /// <summary>
    /// Advances materialization on the owner thread: disposes completed retired loads, reconciles with
    /// logical registry changes, collects completed preparations, publishes ready representations within
    /// <see cref="EntityMaterializerOptions.MaxPublishPerUpdate"/>, and starts queued preparations within
    /// <see cref="EntityMaterializerOptions.MaxConcurrentLoads"/>.
    /// Zero managed allocations in steady state when no loads start or complete.
    /// </summary>
    public void Update()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AssertOwnerThread();

        DrainRetiredLoads();
        ReconcileWithRegistry();
        CollectCompletedLoads();
        PublishReadyEntries();
        StartQueuedLoads();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        AssertOwnerThread();
        _disposed = true;

        Exception? firstException = null;
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            try
            {
                TeardownEntryAt(i, EntityDematerializationReason.Disposing, countAsStale: false);
            }
            catch (Exception ex)
            {
                firstException ??= ex;
            }
        }

        _entries.Clear();
        _entriesById.Clear();
        _recycledEntries.Clear();
        _queuedCount = 0;
        _inFlightCount = 0;
        _readyToPublishCount = 0;
        _materializedCount = 0;
        _failedCount = 0;

        if (_retiredLoads.Count > 0)
        {
            for (var i = 0; i < _retiredLoads.Count; i++)
            {
                var retired = _retiredLoads[i];
                using (retired.Cts)
                {
                    try
                    {
                        var prepared = await retired.Task.ConfigureAwait(false);
                        if (prepared is not null)
                            _disposePrepared(prepared);
                    }
                    catch
                    {
                        // Retired task failure or cancellation is intentionally observed and ignored on shutdown.
                    }
                }
            }

            _retiredLoads.Clear();
        }

        if (firstException is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstException).Throw();
    }

    private void DrainRetiredLoads()
    {
        for (var i = _retiredLoads.Count - 1; i >= 0; i--)
        {
            var retired = _retiredLoads[i];
            if (!retired.Task.IsCompleted)
                continue;

            _retiredLoads.RemoveAt(i);
            retired.Cts.Dispose();
            DisposeCompletedRetiredTask(retired.Task);
        }
    }

    private void DisposeCompletedRetiredTask(Task<TPrepared> task)
    {
        if (task.IsCompletedSuccessfully)
        {
            _staleCompletionCount++;
            var prepared = task.Result;
            if (prepared is not null)
                _disposePrepared(prepared);
        }
        else if (task.IsFaulted)
        {
            _ = task.Exception;
        }
    }

    private void ReconcileWithRegistry()
    {
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            var entry = _entries[i];
            var resolution = _registry.Resolve(entry.Id, out var record);
            if (resolution != EntityResolutionStatus.Alive || record.Handle != entry.Handle)
            {
                var reason = resolution == EntityResolutionStatus.PermanentlyRemoved
                    ? EntityDematerializationReason.PermanentlyRemoved
                    : EntityDematerializationReason.LogicalUnloaded;
                var countAsStale = entry.State == EntityMaterializationState.ReadyToPublish;
                TeardownEntryAt(i, reason, countAsStale);
                continue;
            }

            if (!_regionComparer.Equals(entry.Region, record.CurrentRegion))
            {
                if (entry.State == EntityMaterializationState.Materialized)
                {
                    entry.Region = record.CurrentRegion;
                }
                else
                {
                    // Queued, Loading, ReadyToPublish, or Failed for an outdated region: discard without publishing.
                    var countAsStale = entry.State == EntityMaterializationState.ReadyToPublish;
                    TeardownEntryAt(i, EntityDematerializationReason.RegionUnloaded, countAsStale);
                }
            }
        }
    }

    private void CollectCompletedLoads()
    {
        if (_inFlightCount == 0)
            return;

        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            var entry = _entries[i];
            if (entry.State != EntityMaterializationState.Loading ||
                entry.ActiveTask is null ||
                !entry.ActiveTask.IsCompleted)
            {
                continue;
            }

            var task = entry.ActiveTask;
            var taskGen = entry.ActiveTaskGeneration;
            var cts = entry.ActiveCts;
            entry.ActiveTask = null;
            entry.ActiveCts = null;
            _inFlightCount--;

            cts?.Dispose();

            var isValid = taskGen == entry.Generation &&
                _registry.Resolve(entry.Id, out var record) == EntityResolutionStatus.Alive &&
                record.Handle == entry.Handle &&
                _regionComparer.Equals(record.CurrentRegion, entry.Region);

            if (task.IsCompletedSuccessfully)
            {
                var prepared = task.Result;
                if (!isValid)
                {
                    _staleCompletionCount++;
                    if (prepared is not null)
                        _disposePrepared(prepared);
                    RemoveAndRecycleEntryAt(i);
                }
                else if (prepared is null)
                {
                    _prepareFailureCount++;
                    entry.State = EntityMaterializationState.Failed;
                    _failedCount++;
                }
                else
                {
                    entry.StagedPrepared = prepared;
                    entry.State = EntityMaterializationState.ReadyToPublish;
                    _readyToPublishCount++;
                }
            }
            else if (task.IsCanceled)
            {
                RemoveAndRecycleEntryAt(i);
            }
            else
            {
                _ = task.Exception;
                if (isValid)
                {
                    _prepareFailureCount++;
                    entry.State = EntityMaterializationState.Failed;
                    _failedCount++;
                }
                else
                {
                    RemoveAndRecycleEntryAt(i);
                }
            }
        }
    }

    private void PublishReadyEntries()
    {
        if (_readyToPublishCount == 0)
            return;

        var publishedThisUpdate = 0;
        var index = 0;
        while (index < _entries.Count && publishedThisUpdate < _options.MaxPublishPerUpdate && _readyToPublishCount > 0)
        {
            var entry = _entries[index];
            if (entry.State != EntityMaterializationState.ReadyToPublish || entry.StagedPrepared is null)
            {
                index++;
                continue;
            }

            var prepared = entry.StagedPrepared;
            entry.StagedPrepared = null;
            _readyToPublishCount--;

            var isValid = _registry.Resolve(entry.Id, out var record) == EntityResolutionStatus.Alive &&
                record.Handle == entry.Handle &&
                _regionComparer.Equals(record.CurrentRegion, entry.Region);

            if (!isValid)
            {
                _staleCompletionCount++;
                _disposePrepared(prepared);
                RemoveAndRecycleEntryAt(index);
                continue;
            }

            var request = new EntityMaterializationRequest<TRegionKey>(
                entry.Id,
                entry.Handle,
                entry.Region,
                entry.Generation);

            try
            {
                var representation = _publishOnOwnerThread(request, prepared)
                    ?? throw new InvalidOperationException("Entity materialization publish callback returned null.");
                entry.Representation = representation;
                entry.State = EntityMaterializationState.Materialized;
                _materializedCount++;
                _publishCount++;
                publishedThisUpdate++;
            }
            catch
            {
                _disposePrepared(prepared);
                _publishFailureCount++;
                entry.State = EntityMaterializationState.Failed;
                _failedCount++;
            }

            index++;
        }
    }

    private void StartQueuedLoads()
    {
        if (_queuedCount == 0 || _inFlightCount >= _options.MaxConcurrentLoads)
            return;

        var index = 0;
        while (index < _entries.Count && _queuedCount > 0 && _inFlightCount < _options.MaxConcurrentLoads)
        {
            var entry = _entries[index];
            if (entry.State != EntityMaterializationState.Queued)
            {
                index++;
                continue;
            }

            var isValid = _registry.Resolve(entry.Id, out var record) == EntityResolutionStatus.Alive &&
                record.Handle == entry.Handle &&
                _regionComparer.Equals(record.CurrentRegion, entry.Region);

            if (!isValid)
            {
                _queuedCount--;
                RemoveAndRecycleEntryAt(index);
                continue;
            }

            _queuedCount--;
            var cts = new CancellationTokenSource();
            var request = new EntityMaterializationRequest<TRegionKey>(
                entry.Id,
                entry.Handle,
                entry.Region,
                entry.Generation);

            try
            {
                var task = _prepareAsync(request, cts.Token)
                    ?? throw new InvalidOperationException("Entity materialization prepare callback returned a null task.");
                entry.ActiveCts = cts;
                entry.ActiveTask = task;
                entry.ActiveTaskGeneration = entry.Generation;
                entry.State = EntityMaterializationState.Loading;
                _inFlightCount++;
            }
            catch
            {
                cts.Dispose();
                _prepareFailureCount++;
                entry.State = EntityMaterializationState.Failed;
                _failedCount++;
            }

            index++;
        }
    }

    private void TeardownEntry(
        MaterializationEntry entry,
        EntityDematerializationReason reason,
        bool countAsStale)
    {
        var index = _entries.IndexOf(entry);
        if (index >= 0)
            TeardownEntryAt(index, reason, countAsStale);
    }

    private void TeardownEntryAt(
        int index,
        EntityDematerializationReason reason,
        bool countAsStale)
    {
        var entry = _entries[index];
        var id = entry.Id;
        var handle = entry.Handle;
        var region = entry.Region;
        var generation = entry.Generation;
        var state = entry.State;
        var stagedPrepared = entry.StagedPrepared;
        var representation = entry.Representation;
        var activeCts = entry.ActiveCts;
        var activeTask = entry.ActiveTask;

        RemoveAndRecycleEntryAt(index);

        switch (state)
        {
            case EntityMaterializationState.Queued:
                _queuedCount--;
                break;

            case EntityMaterializationState.Loading:
                _inFlightCount--;
                _cancellationCount++;
                if (activeCts is not null)
                {
                    if (activeTask is not null && activeTask.IsCompleted)
                    {
                        activeCts.Dispose();
                        DisposeCompletedRetiredTask(activeTask);
                    }
                    else
                    {
                        activeCts.Cancel();
                        if (activeTask is not null)
                            _retiredLoads.Add(new RetiredLoad(activeTask, activeCts));
                        else
                            activeCts.Dispose();
                    }
                }
                break;

            case EntityMaterializationState.ReadyToPublish:
                _readyToPublishCount--;
                if (countAsStale)
                    _staleCompletionCount++;
                else
                    _cancellationCount++;
                if (stagedPrepared is not null)
                    _disposePrepared(stagedPrepared);
                break;

            case EntityMaterializationState.Materialized:
                _materializedCount--;
                _dematerializeCount++;
                if (representation is not null)
                {
                    var context = new EntityDematerializationContext<TRegionKey>(
                        id,
                        handle,
                        region,
                        generation,
                        reason);
                    try
                    {
                        _preserveOnOwnerThread?.Invoke(context, representation);
                    }
                    finally
                    {
                        _disposeRepresentation(representation);
                    }
                }
                break;

            case EntityMaterializationState.Failed:
                _failedCount--;
                break;
        }
    }

    private MaterializationEntry RentEntry(PersistentEntityId id, SlotHandle handle, TRegionKey region)
    {
        var entry = _recycledEntries.Count > 0 ? _recycledEntries.Pop() : new MaterializationEntry();
        entry.Id = id;
        entry.Handle = handle;
        entry.Region = region;
        entry.Generation = _nextGeneration++;
        entry.State = EntityMaterializationState.Queued;
        return entry;
    }

    private void RemoveAndRecycleEntryAt(int index)
    {
        var entry = _entries[index];
        _entriesById.Remove(entry.Id);
        _entries.RemoveAt(index);
        entry.Reset();
        if (_recycledEntries.Count < MaxRecycledEntries)
            _recycledEntries.Push(entry);
    }

    private void AssertOwnerThread()
    {
        if (_options.EnforceStrictThreadAffinity && Environment.CurrentManagedThreadId != _ownerThreadId)
            throw new InvalidOperationException("EntityMaterializer must only be accessed on its owning thread.");
    }
}
