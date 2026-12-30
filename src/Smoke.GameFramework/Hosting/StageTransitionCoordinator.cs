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
    private readonly StageCatalog _catalog;
    private readonly SceneResidencyController _residency;
    private readonly GameEventBus? _eventBus;
    private readonly Func<string, bool>? _hasFlag;

    private ResidentSceneHandle _activeHandle;
    private string? _currentStageId;
    private string? _currentEntryId;
    private uint _completedSequence;

    private bool _hasPending;
    private string? _pendingStageId;
    private string? _pendingEntryId;
    private string? _pendingResidencyKey;
    private ResidentSceneHandle _pendingHandle;
    private CancellationTokenSource? _pendingCts;
    private Task? _pendingTask;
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
    public string? CurrentStageId => _currentStageId;
    public string? CurrentEntryId => _currentEntryId;
    public ResidentSceneHandle ActiveSceneHandle => _activeHandle;
    public bool IsTransitionInProgress => _hasPending;
    public bool IsPendingReadyToCommit => _hasPending && _pendingHandle.IsValid && _residency.GetState(_pendingHandle) == ResidentSceneState.Prepared;
    public uint CompletedTransitionCount => _completedSequence;
    public Exception? LastFailure => _lastFailure;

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

        CancelPending(renderer);

        var nextHandle = _residency.Prepare(stageId, preparedScene);
        if (renderer is not null)
        {
            if (_activeHandle.IsValid)
                _residency.Replace(_activeHandle, nextHandle, renderer);
            else
                _residency.Commit(nextHandle, renderer);
        }
        else if (_activeHandle.IsValid)
        {
            _residency.Unload(_activeHandle, renderer: null);
        }

        string? previousStage = _currentStageId;
        _activeHandle = nextHandle;
        _currentStageId = stageId;
        _currentEntryId = entryId;
        _lastFailure = null;
        if (emitEvent)
        {
            _completedSequence++;
            _eventBus?.Publish(new StageTransitionCompletedEvent(previousStage, stageId, entryId, _completedSequence));
        }

        return entry;
    }

    /// <summary>
    /// Requests a validated transition to <paramref name="targetStageId"/> at <paramref name="targetEntryId"/>
    /// and starts off-tick preparation. Does not mutate the active stage until <see cref="TryCommitPending"/>.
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

        if (_currentStageId is not null &&
            !_catalog.CanTransition(_currentStageId, targetStageId, targetEntryId, _hasFlag))
            return StageTransitionRequestStatus.RejectedInvalidTransition;

        if (_hasPending)
        {
            if (string.Equals(_pendingStageId, targetStageId, StringComparison.Ordinal) &&
                string.Equals(_pendingEntryId, targetEntryId, StringComparison.Ordinal))
                return StageTransitionRequestStatus.AlreadyPending;

            if (concurrencyPolicy == ConcurrentTransitionPolicy.Reject)
                return StageTransitionRequestStatus.RejectedConcurrent;

            CancelPending();
        }

        _hasPending = true;
        _pendingStageId = targetStageId;
        _pendingEntryId = targetEntryId;
        _pendingHandle = default;
        _lastFailure = null;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _pendingCts = cts;

        // Use a unique residency key if re-entering the same stage while active.
        string residencyKey = string.Equals(_currentStageId, targetStageId, StringComparison.Ordinal)
            ? $"{targetStageId}#transition-{_completedSequence + 1}"
            : targetStageId;
        _pendingResidencyKey = residencyKey;

        _pendingTask = RunPrepareAsync(residencyKey, prepareScene, cts);
        return StageTransitionRequestStatus.Accepted;
    }

    private async Task RunPrepareAsync(
        string residencyKey,
        Func<CancellationToken, ValueTask<PreparedScene>> prepareScene,
        CancellationTokenSource cts)
    {
        try
        {
            var handle = await _residency.PrepareAsync(residencyKey, prepareScene, isPersistent: false, cts.Token).ConfigureAwait(false);
            if (!ReferenceEquals(_pendingCts, cts) || cts.IsCancellationRequested)
            {
                _residency.Unload(handle, renderer: null);
                return;
            }
            _pendingHandle = handle;
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_pendingCts, cts))
                ClearPendingState();
        }
        catch (Exception ex)
        {
            if (_residency.TryFindById(residencyKey, out var faultedHandle))
                _residency.Unload(faultedHandle, renderer: null);
            if (ReferenceEquals(_pendingCts, cts))
            {
                _lastFailure = ex;
                ClearPendingState();
            }
        }
    }

    /// <summary>Awaits completion of the current pending CPU preparation (if any) without committing it.</summary>
    public async ValueTask WaitPendingPreparationAsync(CancellationToken cancellationToken = default)
    {
        if (_pendingTask is { } task)
            await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Commits a prepared pending transition at the renderer frame boundary.
    /// Returns <see langword="true"/> and publishes exactly one <see cref="StageTransitionCompletedEvent"/> on success.
    /// On failure, preserves the active stage and publishes no completion event.
    /// </summary>
    public bool TryCommitPending(
        IViewportRenderer? renderer,
        out EntryPointDefinition entryPoint,
        ResidencyBudgetOverflowPolicy overflowPolicy = ResidencyBudgetOverflowPolicy.Reject)
    {
        entryPoint = default;
        if (!_hasPending || !_pendingHandle.IsValid || _residency.GetState(_pendingHandle) != ResidentSceneState.Prepared)
            return false;

        string targetStageId = _pendingStageId!;
        string targetEntryId = _pendingEntryId!;
        var targetHandle = _pendingHandle;

        if (!_catalog.TryGetEntry(targetStageId, targetEntryId, out entryPoint))
        {
            CancelPending(renderer);
            return false;
        }

        try
        {
            if (renderer is not null)
            {
                if (_activeHandle.IsValid)
                    _residency.Replace(_activeHandle, targetHandle, renderer, overflowPolicy);
                else
                    _residency.Commit(targetHandle, renderer);
            }
            else if (_activeHandle.IsValid)
            {
                _residency.Unload(_activeHandle, renderer: null);
            }
        }
        catch (Exception ex)
        {
            _lastFailure = ex;
            _residency.Unload(targetHandle, renderer);
            ClearPendingState();
            return false;
        }

        string? previousStage = _currentStageId;
        _activeHandle = targetHandle;
        _currentStageId = targetStageId;
        _currentEntryId = targetEntryId;
        ClearPendingState();

        _completedSequence++;
        _eventBus?.Publish(new StageTransitionCompletedEvent(previousStage, targetStageId, targetEntryId, _completedSequence));
        return true;
    }

    /// <summary>Cancels any in-progress transition without affecting the active stage or emitting completion events.</summary>
    public void CancelPending(IViewportRenderer? renderer = null)
    {
        if (!_hasPending)
            return;

        var cts = _pendingCts;
        var handle = _pendingHandle;
        var residencyKey = _pendingResidencyKey;
        ClearPendingState();

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        if (handle.IsValid)
            _residency.Unload(handle, renderer);
        else if (residencyKey is not null && _residency.TryFindById(residencyKey, out var preparingHandle))
            _residency.Unload(preparingHandle, renderer);
    }

    private void ClearPendingState()
    {
        _hasPending = false;
        _pendingStageId = null;
        _pendingEntryId = null;
        _pendingResidencyKey = null;
        _pendingHandle = default;
        _pendingCts = null;
        _pendingTask = null;
    }
}
