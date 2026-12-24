namespace Smoke.Navigation;

/// <summary>
/// Non-blocking, zero-allocation background scheduler for <see cref="NavMeshWorld.UpdateDynamicObstacles"/>
/// using a cached <see cref="IThreadPoolWorkItem"/> and <see cref="Interlocked"/> in-flight serialization.
/// Callers should wait for idle (<see cref="WaitForIdle"/>) before issuing queries or mutating obstacles on the world.
/// </summary>
public sealed class NavMeshAsyncUpdater : IThreadPoolWorkItem, IDisposable
{
    private readonly NavMeshWorld _world;
    private readonly ManualResetEventSlim _idleEvent = new(initialState: true);
    private int _inFlight;
    private int _maxUpdatesPerBatch = 8;
    private int _completedBatches;
    private int _lastBatchCompletedAll;
    private int _disposed;

    public NavMeshAsyncUpdater(NavMeshWorld world)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (!world.SupportsDynamicObstacles)
            throw new InvalidOperationException("NavMeshAsyncUpdater requires a tiled NavMeshWorld with dynamic obstacles enabled.");
        _world = world;
    }

    /// <summary>True while a background tile-cache rebake batch is currently running.</summary>
    public bool IsUpdating => Volatile.Read(ref _inFlight) != 0;

    /// <summary>Total number of background update batches completed.</summary>
    public int CompletedUpdateBatches => Volatile.Read(ref _completedBatches);

    /// <summary>True when the most recently completed batch returned <c>true</c> (no dirty tiles left).</summary>
    public bool LastBatchCompletedAll => Volatile.Read(ref _lastBatchCompletedAll) != 0;

    /// <summary>
    /// Queues an asynchronous obstacle update batch on the thread pool with zero heap allocations.
    /// Returns <c>false</c> if an update batch is already in flight or the updater is disposed.
    /// </summary>
    public bool TryScheduleUpdate(int maxUpdatesPerBatch = 8)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxUpdatesPerBatch);
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0)
            return false;

        _maxUpdatesPerBatch = maxUpdatesPerBatch;
        _idleEvent.Reset();
        ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        return true;
    }

    /// <summary>Blocks until any in-flight obstacle update batch finishes.</summary>
    public void WaitForIdle()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        _idleEvent.Wait();
    }

    void IThreadPoolWorkItem.Execute()
    {
        try
        {
            var upToDate = _world.UpdateDynamicObstacles(_maxUpdatesPerBatch);
            Volatile.Write(ref _lastBatchCompletedAll, upToDate ? 1 : 0);
            Interlocked.Increment(ref _completedBatches);
        }
        finally
        {
            Volatile.Write(ref _inFlight, 0);
            _idleEvent.Set();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _idleEvent.Wait();
        _idleEvent.Dispose();
    }
}
