using Smoke.Graphics.Abstractions;

namespace Smoke.Hosting;

/// <summary>Event published exactly once on a committed stage transition.</summary>
public readonly record struct StageTransitionCompletedEvent(
    string? FromStageId,
    string ToStageId,
    string EntryId,
    uint Sequence);

/// <summary>Policy when a new transition is requested while another transition is already in progress.</summary>
public enum ConcurrentTransitionPolicy : byte
{
    Reject = 0,
    CancelAndReplace = 1
}

/// <summary>Result of requesting a stage transition.</summary>
public enum StageTransitionRequestStatus : byte
{
    Accepted = 0,
    AlreadyPending = 1,
    RejectedInvalidTransition = 2,
    RejectedConcurrent = 3,
    AlreadyInTarget = 4
}

/// <summary>
/// Coordinates stage transition requests, off-tick scene preparation, validation,
/// frame-boundary atomic commit, and source cleanup over <see cref="StageCatalog"/>
/// and <see cref="SceneResidencyController"/>.
/// </summary>
public sealed class StageTransitionCoordinator
{
    private sealed class PendingOperation(
        string stageId,
        string entryId,
        CancellationTokenSource cts)
    {
        public string StageId { get; } = stageId;
        public string EntryId { get; } = entryId;
        public CancellationTokenSource Cts { get; } = cts;
        public ResidentSceneHandle ReservedHandle;
        public ResidentSceneHandle PreparedHandle;
        public Task? Task;
        public bool Cancelled;
    }

    private readonly Lock _sync = new();
    private readonly StageCatalog _catalog;
    private readonly SceneResidencyController _residency;
    private readonly GameEventBus? _eventBus;
    private readonly Func<string, bool>? _hasFlag;

    private ResidentSceneHandle _activeHandle;
    private string? _currentStageId;
    private string? _currentEntryId;
    private uint _completedSequence;
    private PendingOperation? _pending;
    private bool _committing;
    private Exception? _lastFailure;

    public StageTransitionCoordinator(
        StageCatalog catalog,
        SceneResidencyController residency,
        GameEventBus? eventBus = null,
        Func<string, bool>? hasFlag = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(residency);
        _catalog = catalog;
        _residency = residency;
        _eventBus = eventBus;
        _hasFlag = hasFlag;
    }

    public StageCatalog Catalog => _catalog;
    public SceneResidencyController Residency => _residency;
    public string? CurrentStageId { get { lock (_sync) return _currentStageId; } }
    public string? CurrentEntryId { get { lock (_sync) return _currentEntryId; } }
    public ResidentSceneHandle ActiveSceneHandle { get { lock (_sync) return _activeHandle; } }
    public bool IsTransitionInProgress { get { lock (_sync) return _committing || _pending is not null; } }
    public uint CompletedTransitionCount { get { lock (_sync) return _completedSequence; } }
    /// <summary>Includes source cleanup errors even when the destination was committed successfully.</summary>
    public Exception? LastFailure { get { lock (_sync) return _lastFailure; } }

    public bool IsPendingReadyToCommit
    {
        get
        {
            ResidentSceneHandle handle;
            lock (_sync)
            {
                if (_pending is null || !_pending.PreparedHandle.IsValid)
                    return false;
                handle = _pending.PreparedHandle;
            }
            return _residency.GetState(handle) == ResidentSceneState.Prepared;
        }
    }

    /// <summary>
    /// Enters an initial stage (or restores directly to a validated stage/entry) synchronously at a frame boundary.
    /// </summary>
    public EntryPointDefinition EnterDirect(
        string stageId,
        string entryId,
        PreparedScene preparedScene,
        IViewportRenderer? renderer = null,
        bool emitEvent = true)
    {
        if (!_catalog.TryGetEntry(stageId, entryId, out var entry))
            throw new ArgumentException($"Stage '{stageId}' / entry '{entryId}' does not exist in catalog.");

        PendingOperation? cancelled;
        lock (_sync)
        {
            if (_committing)
                throw new InvalidOperationException("A stage commit is already in progress.");
            _committing = true;
            cancelled = _pending;
            _pending = null;
            if (cancelled is not null)
                cancelled.Cancelled = true;
        }

        try
        {
            if (cancelled is not null)
                CancelOperationOutsideLock(cancelled, renderer);
            return EnterDirectCore(stageId, entryId, preparedScene, renderer, emitEvent, entry);
        }
        finally
        {
            lock (_sync)
                _committing = false;
        }
    }

    private EntryPointDefinition EnterDirectCore(string stageId, string entryId, PreparedScene preparedScene,
        IViewportRenderer? renderer, bool emitEvent, EntryPointDefinition entry)
    {
        var activeHandle = ActiveSceneHandle;
        var nextHandle = _residency.Prepare(stageId, preparedScene);
        Exception? cleanupError;
        try
        {
            cleanupError = Activate(activeHandle, nextHandle, renderer, ResidencyBudgetOverflowPolicy.Reject);
        }
        catch
        {
            _residency.Unload(nextHandle, renderer);
            throw;
        }

        string? previousStage;
        uint seq = 0;
        lock (_sync)
        {
            previousStage = _currentStageId;
            _activeHandle = nextHandle;
            _currentStageId = stageId;
            _currentEntryId = entryId;
            _lastFailure = cleanupError;
            if (emitEvent)
                seq = ++_completedSequence;
        }

        if (emitEvent)
            _eventBus?.Publish(new StageTransitionCompletedEvent(previousStage, stageId, entryId, seq));

        return entry;
    }

    /// <summary>
    /// Requests a validated transition to <paramref name="targetStageId"/> at <paramref name="targetEntryId"/>
    /// and starts off-tick preparation. Does not mutate the active stage until <see cref="TryCommitPending"/>.
    /// Only the exact residency reservation acquired by this operation can be released on failure or cancellation.
    /// </summary>
    public StageTransitionRequestStatus RequestTransition(
        string targetStageId,
        string targetEntryId,
        Func<CancellationToken, ValueTask<PreparedScene>> prepareScene,
        ConcurrentTransitionPolicy concurrencyPolicy = ConcurrentTransitionPolicy.Reject,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepareScene);
        if (!_catalog.TryGetEntry(targetStageId, targetEntryId, out _))
            return StageTransitionRequestStatus.RejectedInvalidTransition;

        string? currentStage;
        lock (_sync)
            currentStage = _currentStageId;

        if (currentStage is not null &&
            !_catalog.CanTransition(currentStage, targetStageId, targetEntryId, _hasFlag))
            return StageTransitionRequestStatus.RejectedInvalidTransition;

        PendingOperation? toCancel = null;
        lock (_sync)
        {
            if (_committing)
                return StageTransitionRequestStatus.RejectedConcurrent;
            if (_pending is not null)
            {
                if (string.Equals(_pending.StageId, targetStageId, StringComparison.Ordinal) &&
                    string.Equals(_pending.EntryId, targetEntryId, StringComparison.Ordinal))
                    return StageTransitionRequestStatus.AlreadyPending;

                if (concurrencyPolicy == ConcurrentTransitionPolicy.Reject)
                    return StageTransitionRequestStatus.RejectedConcurrent;

                toCancel = _pending;
                toCancel.Cancelled = true;
                _pending = null;
            }
        }

        if (toCancel is not null)
            CancelOperationOutsideLock(toCancel, renderer: null);

        PendingOperation op;
        string residencyKey;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        lock (_sync)
        {
            if (_committing)
            {
                cts.Dispose();
                return StageTransitionRequestStatus.RejectedConcurrent;
            }
            if (_pending is not null)
            {
                cts.Dispose();
                if (string.Equals(_pending.StageId, targetStageId, StringComparison.Ordinal) &&
                    string.Equals(_pending.EntryId, targetEntryId, StringComparison.Ordinal))
                    return StageTransitionRequestStatus.AlreadyPending;
                return StageTransitionRequestStatus.RejectedConcurrent;
            }

            // Use a unique residency key if re-entering the same stage while active.
            residencyKey = string.Equals(_currentStageId, targetStageId, StringComparison.Ordinal)
                ? $"{targetStageId}#transition-{_completedSequence + 1}"
                : targetStageId;

            op = new PendingOperation(targetStageId, targetEntryId, cts);
            _pending = op;
            _lastFailure = null;
        }

        // Reserve the slot synchronously (if possible) BEFORE returning so CancelPending immediately owns the exact handle.
        Task<ResidentSceneHandle>? prepareTask = null;
        Exception? syncReserveFailure = null;
        try
        {
            var (reservedHandle, completion) = _residency.BeginPrepareAsync(
                residencyKey,
                prepareScene,
                isPersistent: false,
                cts.Token);

            bool keepReservation;
            lock (_sync)
            {
                keepReservation = ReferenceEquals(_pending, op) && !op.Cancelled;
                if (keepReservation)
                    op.ReservedHandle = reservedHandle;
            }

            if (!keepReservation)
            {
                _residency.Unload(reservedHandle, renderer: null);
                cts.Dispose();
                return StageTransitionRequestStatus.Accepted;
            }

            prepareTask = completion;
        }
        catch (OperationCanceledException)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_pending, op))
                    _pending = null;
            }
            cts.Dispose();
            return StageTransitionRequestStatus.Accepted;
        }
        catch (Exception ex)
        {
            // BeginPrepareAsync did NOT acquire a reservation (e.g., duplicate ID or full capacity).
            // Never unload any existing occupant!
            syncReserveFailure = ex;
        }

        if (syncReserveFailure is not null)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_pending, op))
                {
                    _lastFailure = syncReserveFailure;
                    _pending = null;
                }
            }
            cts.Dispose();
            return StageTransitionRequestStatus.Accepted;
        }

        var runnerTask = RunPrepareAsync(op, prepareTask!);
        lock (_sync)
        {
            if (ReferenceEquals(_pending, op))
                op.Task = runnerTask;
        }
        return StageTransitionRequestStatus.Accepted;
    }

    private async Task RunPrepareAsync(PendingOperation op, Task<ResidentSceneHandle> prepareTask)
    {
        try
        {
            var handle = await prepareTask.ConfigureAwait(false);
            bool accepted;
            lock (_sync)
            {
                accepted = ReferenceEquals(_pending, op) && !op.Cancelled && !op.Cts.IsCancellationRequested;
                if (accepted)
                    op.PreparedHandle = handle;
            }

            if (!accepted)
                _residency.Unload(handle, renderer: null);
        }
        catch (OperationCanceledException)
        {
            ResidentSceneHandle owned;
            lock (_sync)
            {
                owned = op.ReservedHandle;
                if (ReferenceEquals(_pending, op))
                    _pending = null;
            }

            if (owned.IsValid)
                _residency.Unload(owned, renderer: null);
        }
        catch (Exception ex)
        {
            ResidentSceneHandle owned;
            lock (_sync)
            {
                owned = op.ReservedHandle;
                if (ReferenceEquals(_pending, op))
                {
                    _lastFailure = ex;
                    _pending = null;
                }
            }

            // Only unload the exact generational handle acquired by THIS operation.
            if (owned.IsValid)
                _residency.Unload(owned, renderer: null);
        }
        finally
        {
            op.Cts.Dispose();
        }
    }

    /// <summary>Awaits completion of the current pending CPU preparation (if any) without committing it.</summary>
    public async ValueTask WaitPendingPreparationAsync(CancellationToken cancellationToken = default)
    {
        Task? task;
        lock (_sync)
            task = _pending?.Task;

        if (task is not null)
            await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Commits a prepared pending transition at the renderer frame boundary.
    /// Returns <see langword="true"/> and publishes exactly one <see cref="StageTransitionCompletedEvent"/> on success.
    /// The default budget policy keeps the source on activation failure. EvictSourceFirst may leave no active stage.
    /// After retirement, source cleanup errors are reported through LastFailure without undoing the commit.
    /// </summary>
    public bool TryCommitPending(
        IViewportRenderer? renderer,
        out EntryPointDefinition entryPoint,
        ResidencyBudgetOverflowPolicy overflowPolicy = ResidencyBudgetOverflowPolicy.Reject)
    {
        entryPoint = default;

        PendingOperation? op;
        string targetStageId;
        string targetEntryId;
        ResidentSceneHandle targetHandle;
        ResidentSceneHandle activeHandle;

        lock (_sync)
        {
            if (_pending is null || !_pending.PreparedHandle.IsValid)
                return false;

            op = _pending;
            targetStageId = op.StageId;
            targetEntryId = op.EntryId;
            targetHandle = op.PreparedHandle;
            activeHandle = _activeHandle;
        }

        if (_residency.GetState(targetHandle) != ResidentSceneState.Prepared)
            return false;

        if (!_catalog.TryGetEntry(targetStageId, targetEntryId, out entryPoint))
        {
            CancelPending(renderer);
            return false;
        }

        lock (_sync)
        {
            if (_committing || !ReferenceEquals(_pending, op))
                return false;
            _committing = true;
            _pending = null;
        }

        try
        {
            return CommitCore(targetStageId, targetEntryId, activeHandle, targetHandle, renderer, overflowPolicy);
        }
        finally
        {
            lock (_sync)
                _committing = false;
        }
    }

    // Once the source slot is retired, cleanup failures cannot roll the transition back.
    private Exception? Activate(ResidentSceneHandle source, ResidentSceneHandle target,
        IViewportRenderer? renderer, ResidencyBudgetOverflowPolicy overflowPolicy)
    {
        if (renderer is null)
            return source.IsValid ? _residency.RetireSource(source, null) : null;
        if (source.IsValid)
            return _residency.ReplaceCore(source, target, renderer, overflowPolicy);
        _residency.Commit(target, renderer);
        return null;
    }

    private bool CommitCore(string targetStageId, string targetEntryId, ResidentSceneHandle activeHandle,
        ResidentSceneHandle targetHandle, IViewportRenderer? renderer, ResidencyBudgetOverflowPolicy overflowPolicy)
    {
        Exception? cleanupError;
        try
        {
            cleanupError = Activate(activeHandle, targetHandle, renderer, overflowPolicy);
        }
        catch (Exception ex)
        {
            bool evicted = activeHandle.IsValid && !_residency.IsHandleValid(activeHandle);
            lock (_sync)
            {
                _lastFailure = ex;
                if (evicted)
                {
                    _activeHandle = default;
                    _currentStageId = null;
                    _currentEntryId = null;
                }
            }
            _residency.Unload(targetHandle, renderer);
            return false;
        }

        string? previousStage;
        uint seq;
        lock (_sync)
        {
            previousStage = _currentStageId;
            _activeHandle = targetHandle;
            _currentStageId = targetStageId;
            _currentEntryId = targetEntryId;
            _lastFailure = cleanupError;
            seq = ++_completedSequence;
        }

        _eventBus?.Publish(new StageTransitionCompletedEvent(previousStage, targetStageId, targetEntryId, seq));
        return true;
    }

    /// <summary>Cancels any in-progress transition without affecting the active stage or emitting completion events.</summary>
    public void CancelPending(IViewportRenderer? renderer = null)
    {
        PendingOperation? op;
        lock (_sync)
        {
            if (_pending is null)
                return;

            op = _pending;
            op.Cancelled = true;
            _pending = null;
        }

        CancelOperationOutsideLock(op, renderer);
    }

    private void CancelOperationOutsideLock(PendingOperation op, IViewportRenderer? renderer)
    {
        try { op.Cts.Cancel(); }
        catch (ObjectDisposedException) { }

        ResidentSceneHandle handle;
        lock (_sync)
            handle = op.PreparedHandle.IsValid ? op.PreparedHandle : op.ReservedHandle;

        if (handle.IsValid)
            _residency.Unload(handle, renderer);
    }
}
