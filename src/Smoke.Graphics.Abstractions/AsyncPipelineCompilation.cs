namespace Smoke.Graphics.Abstractions;

/// <summary>Identifies a scene or skinned graphics pipeline slot eligible for asynchronous background compilation.</summary>
public enum AsyncPipelineSlot
{
    SceneOpaque = 0,
    SceneInstancedOpaque = 1,
    SceneBlend = 2,
    SceneInstancedBlend = 3,
    SceneDepthEqual = 4,
    SceneInstancedDepthEqual = 5,
    SceneDepthOnly = 6,
    SceneInstancedDepthOnly = 7,
    SceneDepthMask = 8,
    SceneInstancedDepthMask = 9,
    SkinnedOpaque = 10,
    SkinnedDepthEqual = 11,
    SkinnedDepthOnly = 12,
    SkinnedDepthMask = 13,
    SkinnedBlend = 14,
    SceneSimpleOpaque = 15,
    SceneInstancedSimpleOpaque = 16,
    SceneSimpleDepthEqual = 17,
    SceneInstancedSimpleDepthEqual = 18,
    SkinnedSimpleOpaque = 19,
    SkinnedSimpleDepthEqual = 20
}

/// <summary>Compilation lifecycle state of an <see cref="AsyncPipelineSlot"/>.</summary>
public enum AsyncPipelineState : byte
{
    Unassigned = 0,
    Compiling = 1,
    Ready = 2,
    Failed = 3
}

/// <summary>Runtime diagnostics for cache-probed asynchronous graphics pipeline compilation.</summary>
public readonly record struct AsyncPipelineCompilationStats(
    bool Supported,
    int CacheHits,
    int AsyncDispatched,
    int AsyncCompleted,
    int FailedCount,
    int PendingCount,
    long PreliminaryFallbackDraws);

/// <summary>
/// Allocation-free state tracker for cache-probed asynchronous pipeline compilation, guarding against stale
/// generation completions across swapchain or pipeline recreation.
/// </summary>
public sealed class AsyncPipelineCompilationTracker
{
    public const int SlotCount = (int)AsyncPipelineSlot.SkinnedSimpleDepthEqual + 1;

    private readonly AsyncPipelineState[] _states = new AsyncPipelineState[SlotCount];
    private int _currentGeneration;
    private int _cacheHits;
    private int _asyncDispatched;
    private int _asyncCompleted;
    private int _failedCount;
    private int _pendingCount;
    private long _preliminaryFallbackDraws;

    public int CurrentGeneration => Volatile.Read(ref _currentGeneration);
    public bool HasPendingWork => _pendingCount > 0;

    /// <summary>Advances the generation counter and clears all slot states and counters for a new pipeline build.</summary>
    public int BeginGeneration()
    {
        var generation = Interlocked.Increment(ref _currentGeneration);
        Array.Clear(_states);
        _cacheHits = 0;
        _asyncDispatched = 0;
        _asyncCompleted = 0;
        _failedCount = 0;
        _pendingCount = 0;
        _preliminaryFallbackDraws = 0;
        return generation;
    }

    /// <summary>Advances the generation counter to reject any still-queued completions without resetting slot counters.</summary>
    public int InvalidateGeneration() => Interlocked.Increment(ref _currentGeneration);

    public void MarkCacheHit(AsyncPipelineSlot slot)
    {
        var index = ValidateSlot(slot);
        var previous = _states[index];
        if (previous == AsyncPipelineState.Compiling)
            _pendingCount--;
        if (previous != AsyncPipelineState.Ready)
            _cacheHits++;
        _states[index] = AsyncPipelineState.Ready;
    }

    public void MarkQueued(AsyncPipelineSlot slot)
    {
        var index = ValidateSlot(slot);
        if (_states[index] != AsyncPipelineState.Compiling)
        {
            _pendingCount++;
            _asyncDispatched++;
            _states[index] = AsyncPipelineState.Compiling;
        }
    }

    public bool TryComplete(int generation, AsyncPipelineSlot slot)
    {
        if (generation != _currentGeneration)
            return false;
        var index = ValidateSlot(slot);
        if (_states[index] != AsyncPipelineState.Compiling)
            return false;
        _states[index] = AsyncPipelineState.Ready;
        _pendingCount--;
        _asyncCompleted++;
        return true;
    }

    public bool TryFail(int generation, AsyncPipelineSlot slot)
    {
        if (generation != _currentGeneration)
            return false;
        var index = ValidateSlot(slot);
        if (_states[index] != AsyncPipelineState.Compiling)
            return false;
        _states[index] = AsyncPipelineState.Failed;
        _pendingCount--;
        _failedCount++;
        return true;
    }

    public void RecordFallbackDraw() => _preliminaryFallbackDraws++;

    public AsyncPipelineState GetState(AsyncPipelineSlot slot) => _states[ValidateSlot(slot)];

    public bool IsReady(AsyncPipelineSlot slot) => _states[ValidateSlot(slot)] == AsyncPipelineState.Ready;

    public AsyncPipelineCompilationStats Snapshot(bool supported) => new(
        supported,
        _cacheHits,
        _asyncDispatched,
        _asyncCompleted,
        _failedCount,
        _pendingCount,
        _preliminaryFallbackDraws);

    private static int ValidateSlot(AsyncPipelineSlot slot)
    {
        var index = (int)slot;
        if ((uint)index >= SlotCount)
            throw new ArgumentOutOfRangeException(nameof(slot), slot, $"Slot index must be in [0, {SlotCount - 1}].");
        return index;
    }
}
