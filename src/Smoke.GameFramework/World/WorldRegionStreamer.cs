using System.Numerics;

namespace Smoke.World;

/// <summary>Lightweight 3D spatial descriptor for a streamable world region.</summary>
public sealed record WorldRegionDescriptor(
    string RegionId,
    Vector3 BoundsMin,
    Vector3 BoundsMax,
    long EstimatedBytes,
    string[]? SharedDependencyKeys = null)
{
    /// <summary>3D Euclidean distance from <paramref name="point"/> to this region's AABB (0 when inside).</summary>
    public float DistanceToPoint3D(Vector3 point)
    {
        var clamped = Vector3.Clamp(point, BoundsMin, BoundsMax);
        return Vector3.Distance(point, clamped);
    }
}

public enum WorldRegionState : byte
{
    Unloaded = 0,
    Queued = 1,
    Loading = 2,
    ReadyToPublish = 3,
    Resident = 4,
    Failed = 5,
    ExceedsMemoryBudget = 6
}

public sealed record WorldRegionStreamerOptions
{
    public int MaxResidentRegions { get; init; } = 2;
    public int MaxConcurrentLoads { get; init; } = 2;
    public int MaxPublishPerUpdate { get; init; } = 1;
    public long MemoryBudgetBytes { get; init; } = long.MaxValue;
    public float EnterRadiusMeters { get; init; } = 12f;
    public float ExitRadiusMeters { get; init; } = 18f;
    public int MaxRetries { get; init; } = 2;
    public int RetryCooldownUpdates { get; init; } = 10;
    /// <summary>When true, throws if Update or queries are invoked from a different OS thread than the constructor.</summary>
    public bool EnforceStrictThreadAffinity { get; init; } = true;
    /// <summary>Optional consumer priority function (lower loads first). Ties break deterministically by RegionId.</summary>
    public Func<WorldRegionDescriptor, Vector3, float>? PriorityEvaluator { get; init; }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxResidentRegions);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxConcurrentLoads);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxPublishPerUpdate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MemoryBudgetBytes);
        if (!float.IsFinite(EnterRadiusMeters) || EnterRadiusMeters < 0f)
            throw new ArgumentOutOfRangeException(nameof(EnterRadiusMeters));
        if (!float.IsFinite(ExitRadiusMeters) || ExitRadiusMeters < EnterRadiusMeters)
            throw new ArgumentOutOfRangeException(nameof(ExitRadiusMeters), "ExitRadiusMeters must be >= EnterRadiusMeters.");
        ArgumentOutOfRangeException.ThrowIfNegative(MaxRetries);
        ArgumentOutOfRangeException.ThrowIfNegative(RetryCooldownUpdates);
    }
}

public readonly record struct WorldRegionStreamerStats(
    int ResidentCount,
    int InFlightLoadCount,
    int PendingPublishCount,
    long AccountedBytes,
    int PeakResidentCount,
    int PeakInFlightCount,
    long PeakAccountedBytes,
    int ActivationCount,
    int EvictionCount,
    int CancellationCount,
    int StaleCompletionCount,
    int LoadFailureCount,
    int RetryCount);

/// <summary>
/// Explicit opt-in 3D region streamer with hysteresis, residency/concurrency/publish/memory budgets,
/// generation-guarded stale-completion rejection, owner-thread publication/unpublication, and zero
/// steady-state allocations when the interest set is stable.
/// </summary>
public sealed class WorldRegionStreamer<TPayload> : IAsyncDisposable
    where TPayload : class
{
    private sealed class RegionSlot
    {
        public required WorldRegionDescriptor Descriptor;
        public WorldRegionState State;
        public ulong Generation;
        public TPayload? ResidentPayload;
        public TPayload? StagedPayload;
        public CancellationTokenSource? ActiveCts;
        public Task<TPayload>? ActiveTask;
        public ulong ActiveTaskGeneration;
        public int FailureCount;
        public long NextRetryUpdate;
        public bool ReservedBytes;
        public bool Desired;
        public float LastPriority;
    }

    private readonly Func<WorldRegionDescriptor, ulong, CancellationToken, Task<TPayload>> _loadAsync;
    private readonly Action<WorldRegionDescriptor, TPayload> _publishOnOwnerThread;
    private readonly Action<WorldRegionDescriptor, TPayload> _unpublishOnOwnerThread;
    private readonly Action<TPayload> _disposePayload;
    private readonly WorldRegionStreamerOptions _options;
    private readonly int _ownerThreadId;
    private readonly RegionSlot[] _slots;
    private readonly Dictionary<string, int> _slotIndexById;
    private readonly int[] _candidateOrder;
    private readonly List<Task> _retiredTasks = [];

    private Vector3 _lastInterestPosition = new(float.NaN);
    private bool _hasStableInterest;
    private long _updateCounter;
    private ulong _nextGeneration = 1;
    private bool _disposed;

    // Accounted stats
    private int _residentCount;
    private int _inFlightCount;
    private int _pendingPublishCount;
    private long _accountedBytes;
    private int _peakResidentCount;
    private int _peakInFlightCount;
    private long _peakAccountedBytes;
    private int _activationCount;
    private int _evictionCount;
    private int _cancellationCount;
    private int _staleCompletionCount;
    private int _loadFailureCount;
    private int _retryCount;

    public WorldRegionStreamer(
        IReadOnlyList<WorldRegionDescriptor> regions,
        Func<WorldRegionDescriptor, ulong, CancellationToken, Task<TPayload>> loadAsync,
        Action<WorldRegionDescriptor, TPayload> publishOnOwnerThread,
        Action<WorldRegionDescriptor, TPayload> unpublishOnOwnerThread,
        Action<TPayload> disposePayload,
        WorldRegionStreamerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(loadAsync);
        ArgumentNullException.ThrowIfNull(publishOnOwnerThread);
        ArgumentNullException.ThrowIfNull(unpublishOnOwnerThread);
        ArgumentNullException.ThrowIfNull(disposePayload);

        _options = options ?? new WorldRegionStreamerOptions();
        _options.Validate();
        _loadAsync = loadAsync;
        _publishOnOwnerThread = publishOnOwnerThread;
        _unpublishOnOwnerThread = unpublishOnOwnerThread;
        _disposePayload = disposePayload;
        _ownerThreadId = Environment.CurrentManagedThreadId;

        _slots = new RegionSlot[regions.Count];
        _slotIndexById = new Dictionary<string, int>(regions.Count, StringComparer.Ordinal);
        _candidateOrder = new int[regions.Count];

        for (var i = 0; i < regions.Count; i++)
        {
            var r = regions[i] ?? throw new ArgumentException("Region descriptor cannot be null.", nameof(regions));
            if (!_slotIndexById.TryAdd(r.RegionId, i))
                throw new ArgumentException($"Duplicate regionId '{r.RegionId}'.", nameof(regions));
            _slots[i] = new RegionSlot { Descriptor = r, State = WorldRegionState.Unloaded };
            _candidateOrder[i] = i;
        }
    }

    public WorldRegionStreamerStats Stats => new(
        _residentCount, _inFlightCount, _pendingPublishCount, _accountedBytes,
        _peakResidentCount, _peakInFlightCount, _peakAccountedBytes,
        _activationCount, _evictionCount, _cancellationCount, _staleCompletionCount,
        _loadFailureCount, _retryCount);

    public WorldRegionState GetState(string regionId)
    {
        AssertOwnerThread();
        return _slotIndexById.TryGetValue(regionId, out var idx) ? _slots[idx].State : WorldRegionState.Unloaded;
    }

    public TPayload? GetResidentPayload(string regionId)
    {
        AssertOwnerThread();
        return _slotIndexById.TryGetValue(regionId, out var idx) && _slots[idx].State == WorldRegionState.Resident
            ? _slots[idx].ResidentPayload
            : null;
    }

    public bool IsResident(string regionId) => GetState(regionId) == WorldRegionState.Resident;

    /// <summary>Explicitly resets a failed region so it may be retried on the next update.</summary>
    public void RequestRetry(string regionId)
    {
        AssertOwnerThread();
        if (_slotIndexById.TryGetValue(regionId, out var idx))
        {
            var slot = _slots[idx];
            if (slot.State == WorldRegionState.Failed)
            {
                slot.State = WorldRegionState.Unloaded;
                slot.FailureCount = 0;
                slot.NextRetryUpdate = 0;
                _hasStableInterest = false;
            }
        }
    }

    /// <summary>
    /// Advances streaming on the owner thread: collects completed worker loads, enforces budgets and hysteresis,
    /// starts bounded background loads, and publishes at most <c>MaxPublishPerUpdate</c> ready regions.
    /// Zero managed allocations when interest and state are stable.
    /// </summary>
    public void Update(Vector3 interestPosition)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AssertOwnerThread();
        _updateCounter++;

        // Clean up finished retired tasks without allocating
        for (var i = _retiredTasks.Count - 1; i >= 0; i--)
        {
            if (_retiredTasks[i].IsCompleted)
                _retiredTasks.RemoveAt(i);
        }

        // Fast zero-allocation steady-state exit when interest hasn't moved and no async/retry work is pending
        var interestMoved = !_hasStableInterest || Vector3.DistanceSquared(interestPosition, _lastInterestPosition) > 1e-6f;
        if (!interestMoved && _inFlightCount == 0 && _pendingPublishCount == 0 && !HasPendingWork())
            return;

        _lastInterestPosition = interestPosition;
        _hasStableInterest = true;

        // 1. Collect finished worker loads
        CollectCompletedLoads();

        // 2. Evaluate desired set with 3D hysteresis and deterministic priority
        EvaluateDesiredSet(interestPosition);

        // 3. Evict / cancel regions no longer desired or exceeding MaxResidentRegions
        EvictUndesiredAndExcess();

        // 4. Publish ready regions on owner thread up to MaxPublishPerUpdate
        PublishReadyRegions();

        // 5. Start new background loads up to MaxConcurrentLoads & MemoryBudgetBytes
        StartQueuedLoads();

        // Update peaks
        if (_residentCount > _peakResidentCount) _peakResidentCount = _residentCount;
        if (_inFlightCount > _peakInFlightCount) _peakInFlightCount = _inFlightCount;
        if (_accountedBytes > _peakAccountedBytes) _peakAccountedBytes = _accountedBytes;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;

        for (var i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            if (slot.ActiveCts is not null)
            {
                slot.ActiveCts.Cancel();
                if (slot.ActiveTask is not null)
                    _retiredTasks.Add(RetireTaskAsync(slot.ActiveTask, slot.ActiveCts, _disposePayload));
                else
                    slot.ActiveCts.Dispose();
                slot.ActiveCts = null;
                slot.ActiveTask = null;
            }

            if (slot.StagedPayload is not null)
            {
                _disposePayload(slot.StagedPayload);
                slot.StagedPayload = null;
            }

            if (slot.ResidentPayload is not null)
            {
                _unpublishOnOwnerThread(slot.Descriptor, slot.ResidentPayload);
                _disposePayload(slot.ResidentPayload);
                slot.ResidentPayload = null;
            }

            ReleaseReservation(slot);
            slot.State = WorldRegionState.Unloaded;
        }

        _residentCount = 0;
        _inFlightCount = 0;
        _pendingPublishCount = 0;

        if (_retiredTasks.Count > 0)
        {
            await Task.WhenAll(_retiredTasks).ConfigureAwait(false);
            _retiredTasks.Clear();
        }
    }

    private bool HasPendingWork()
    {
        for (var i = 0; i < _slots.Length; i++)
        {
            var st = _slots[i].State;
            if (st == WorldRegionState.Queued ||
                (st == WorldRegionState.Failed && _slots[i].FailureCount <= _options.MaxRetries && _updateCounter >= _slots[i].NextRetryUpdate))
                return true;
        }
        return false;
    }

    private void CollectCompletedLoads()
    {
        for (var i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            if (slot.ActiveTask is null || !slot.ActiveTask.IsCompleted)
                continue;

            var task = slot.ActiveTask;
            var taskGen = slot.ActiveTaskGeneration;
            var cts = slot.ActiveCts;
            slot.ActiveTask = null;
            slot.ActiveCts = null;
            _inFlightCount--;

            cts?.Dispose();

            var isStale = taskGen != slot.Generation || slot.State != WorldRegionState.Loading;
            if (task.IsCompletedSuccessfully)
            {
                var payload = task.Result;
                if (isStale)
                {
                    _staleCompletionCount++;
                    _disposePayload(payload);
                }
                else
                {
                    slot.StagedPayload = payload;
                    slot.State = WorldRegionState.ReadyToPublish;
                    _pendingPublishCount++;
                }
            }
            else if (task.IsCanceled)
            {
                if (!isStale)
                {
                    ReleaseReservation(slot);
                    slot.State = WorldRegionState.Unloaded;
                }
            }
            else
            {
                // Observe exception to prevent unobserved task exceptions
                _ = task.Exception;
                if (!isStale)
                {
                    ReleaseReservation(slot);
                    _loadFailureCount++;
                    slot.FailureCount++;
                    slot.State = WorldRegionState.Failed;
                    slot.NextRetryUpdate = _updateCounter + _options.RetryCooldownUpdates;
                }
            }
        }
    }

    private void EvaluateDesiredSet(Vector3 interestPosition)
    {
        var count = _slots.Length;
        for (var i = 0; i < count; i++)
        {
            var slot = _slots[i];
            var dist = slot.Descriptor.DistanceToPoint3D(interestPosition);
            var priority = _options.PriorityEvaluator is not null
                ? _options.PriorityEvaluator(slot.Descriptor, interestPosition)
                : dist;
            slot.LastPriority = priority;

            var currentlyActive = slot.State is WorldRegionState.Resident or WorldRegionState.ReadyToPublish or WorldRegionState.Loading or WorldRegionState.Queued;
            var threshold = currentlyActive ? _options.ExitRadiusMeters : _options.EnterRadiusMeters;
            slot.Desired = dist <= threshold;
            _candidateOrder[i] = i;
        }

        // Insertion sort on pre-allocated _candidateOrder (zero allocations, deterministic tie-break by RegionId)
        for (var i = 1; i < count; i++)
        {
            var keyIdx = _candidateOrder[i];
            var keySlot = _slots[keyIdx];
            var j = i - 1;
            while (j >= 0)
            {
                var curIdx = _candidateOrder[j];
                var curSlot = _slots[curIdx];
                var cmp = curSlot.LastPriority.CompareTo(keySlot.LastPriority);
                if (cmp == 0)
                    cmp = string.CompareOrdinal(curSlot.Descriptor.RegionId, keySlot.Descriptor.RegionId);
                if (cmp <= 0)
                    break;
                _candidateOrder[j + 1] = curIdx;
                j--;
            }
            _candidateOrder[j + 1] = keyIdx;
        }

        // Cap desired regions strictly to MaxResidentRegions (highest priority first)
        var selected = 0;
        for (var i = 0; i < count; i++)
        {
            var slot = _slots[_candidateOrder[i]];
            if (!slot.Desired)
                continue;
            if (selected < _options.MaxResidentRegions)
                selected++;
            else
                slot.Desired = false;
        }
    }

    private void EvictUndesiredAndExcess()
    {
        for (var i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            if (slot.Desired)
                continue;

            switch (slot.State)
            {
                case WorldRegionState.Resident:
                    _unpublishOnOwnerThread(slot.Descriptor, slot.ResidentPayload!);
                    _disposePayload(slot.ResidentPayload!);
                    slot.ResidentPayload = null;
                    _residentCount--;
                    _evictionCount++;
                    ReleaseReservation(slot);
                    slot.Generation = _nextGeneration++;
                    slot.State = WorldRegionState.Unloaded;
                    break;

                case WorldRegionState.ReadyToPublish:
                    _disposePayload(slot.StagedPayload!);
                    slot.StagedPayload = null;
                    _pendingPublishCount--;
                    _cancellationCount++;
                    ReleaseReservation(slot);
                    slot.Generation = _nextGeneration++;
                    slot.State = WorldRegionState.Unloaded;
                    break;

                case WorldRegionState.Loading:
                    CancelActiveLoad(slot);
                    ReleaseReservation(slot);
                    slot.Generation = _nextGeneration++;
                    slot.State = WorldRegionState.Unloaded;
                    break;

                case WorldRegionState.Queued:
                    ReleaseReservation(slot);
                    slot.State = WorldRegionState.Unloaded;
                    break;
            }
        }
    }

    private void PublishReadyRegions()
    {
        var publishedThisUpdate = 0;
        for (var i = 0; i < _candidateOrder.Length && publishedThisUpdate < _options.MaxPublishPerUpdate; i++)
        {
            var slot = _slots[_candidateOrder[i]];
            if (!slot.Desired || slot.State != WorldRegionState.ReadyToPublish || slot.StagedPayload is null)
                continue;

            var payload = slot.StagedPayload;
            slot.StagedPayload = null;
            _pendingPublishCount--;

            _publishOnOwnerThread(slot.Descriptor, payload);
            slot.ResidentPayload = payload;
            slot.State = WorldRegionState.Resident;
            slot.FailureCount = 0;
            _residentCount++;
            _activationCount++;
            publishedThisUpdate++;
        }
    }

    private void StartQueuedLoads()
    {
        for (var i = 0; i < _candidateOrder.Length; i++)
        {
            var slot = _slots[_candidateOrder[i]];
            if (!slot.Desired)
                continue;

            if (slot.State == WorldRegionState.Failed)
            {
                if (slot.FailureCount > _options.MaxRetries || _updateCounter < slot.NextRetryUpdate)
                    continue;
                _retryCount++;
                slot.State = WorldRegionState.Unloaded;
            }

            if (slot.State is not (WorldRegionState.Unloaded or WorldRegionState.Queued))
                continue;

            // Check indivisible region against total memory budget
            if (slot.Descriptor.EstimatedBytes > _options.MemoryBudgetBytes)
            {
                slot.State = WorldRegionState.ExceedsMemoryBudget;
                continue;
            }

            if (_inFlightCount >= _options.MaxConcurrentLoads)
            {
                slot.State = WorldRegionState.Queued;
                continue;
            }

            if (!slot.ReservedBytes && _accountedBytes + slot.Descriptor.EstimatedBytes > _options.MemoryBudgetBytes)
            {
                slot.State = WorldRegionState.Queued;
                continue;
            }

            ReserveBytes(slot);
            var gen = _nextGeneration++;
            var cts = new CancellationTokenSource();
            slot.Generation = gen;
            slot.ActiveTaskGeneration = gen;
            slot.ActiveCts = cts;
            slot.State = WorldRegionState.Loading;
            _inFlightCount++;
            slot.ActiveTask = _loadAsync(slot.Descriptor, gen, cts.Token);
        }
    }

    private void CancelActiveLoad(RegionSlot slot)
    {
        if (slot.ActiveCts is not null)
        {
            slot.ActiveCts.Cancel();
            if (slot.ActiveTask is not null)
                _retiredTasks.Add(RetireTaskAsync(slot.ActiveTask, slot.ActiveCts, _disposePayload));
            else
                slot.ActiveCts.Dispose();
            slot.ActiveCts = null;
            slot.ActiveTask = null;
            _inFlightCount--;
            _cancellationCount++;
        }
    }

    private static async Task RetireTaskAsync(
        Task<TPayload> task,
        CancellationTokenSource cts,
        Action<TPayload> disposePayload)
    {
        using (cts)
        {
            try
            {
                var payload = await task.ConfigureAwait(false);
                if (payload is not null)
                    disposePayload(payload);
            }
            catch
            {
                // Retired task failure or cancellation is intentionally observed and ignored.
            }
        }
    }

    private void ReserveBytes(RegionSlot slot)
    {
        if (slot.ReservedBytes) return;
        slot.ReservedBytes = true;
        _accountedBytes += slot.Descriptor.EstimatedBytes;
    }

    private void ReleaseReservation(RegionSlot slot)
    {
        if (!slot.ReservedBytes) return;
        slot.ReservedBytes = false;
        _accountedBytes -= slot.Descriptor.EstimatedBytes;
    }

    private void AssertOwnerThread()
    {
        if (_options.EnforceStrictThreadAffinity && Environment.CurrentManagedThreadId != _ownerThreadId)
            throw new InvalidOperationException("WorldRegionStreamer must only be updated or queried on its owning thread.");
    }
}
