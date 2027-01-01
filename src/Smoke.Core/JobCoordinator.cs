using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Smoke.Core;

/// <summary>
/// Stateless or per-worker-indexed work item executed across a <see cref="JobCoordinator"/>.
/// Implement on a reusable class to dispatch parallel loops with zero heap allocations.
/// </summary>
public interface IParallelJob
{
    void Execute(int index, int workerIndex);
}

/// <summary>
/// Lightweight, zero-allocation fixed-worker thread pool shared across Engine subsystems
/// (physics, animation pose evaluation, culling, and AI). Worker index 0 is always the calling thread.
/// </summary>
public sealed class JobCoordinator : IDisposable
{
    private readonly Thread[] _workers;
    private readonly Signal[] _workerWake;
    private readonly Signal _allDone = new();
    private readonly Action<int> _parallelJobDelegate;
    private readonly Action<int> _parallelRangeDelegate;

    private Action<int>? _activeWorkerBody;
    private IParallelJob? _currentJob;
    private Action<int, int, int>? _currentRangeBody;
    private int _jobItemCount;
    private int _jobBatchSize;
    private int _jobCursor;
    private int _remainingWorkers;
    private int _dispatchBusy;
    private int _disposed;
    private ExceptionDispatchInfo? _workerException;

    public static int RecommendedWorkerCount => Math.Max(1, Environment.ProcessorCount - 2);

    public JobCoordinator(int? workerCount = null)
    {
        var count = workerCount ?? RecommendedWorkerCount;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        WorkerCount = count;

        _parallelJobDelegate = RunParallelJobWorker;
        _parallelRangeDelegate = RunParallelRangeWorker;

        var backgroundCount = count - 1;
        if (backgroundCount == 0)
        {
            _workers = [];
            _workerWake = [];
            return;
        }

        _workers = new Thread[backgroundCount];
        _workerWake = new Signal[backgroundCount];
        for (var i = 0; i < backgroundCount; i++)
        {
            _workerWake[i] = new Signal();
            var workerIndex = i + 1;
            var thread = new Thread(() => WorkerLoop(workerIndex))
            {
                IsBackground = true,
                Name = $"Smoke.Worker.{workerIndex}"
            };
            _workers[i] = thread;
            thread.Start();
        }
    }

    public int WorkerCount { get; }

    /// <summary>
    /// Runs <paramref name="workerBody"/> across up to <paramref name="activeWorkerCount"/> workers
    /// (with worker 0 executing on the calling thread) and waits until all active workers complete.
    /// </summary>
    public void DispatchWorkers(int activeWorkerCount, Action<int> workerBody)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(workerBody);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(activeWorkerCount);

        var count = Math.Min(activeWorkerCount, WorkerCount);
        if (count <= 1 || Interlocked.CompareExchange(ref _dispatchBusy, 1, 0) != 0)
        {
            workerBody(0);
            return;
        }

        try
        {
            DispatchClaimed(count, workerBody);
        }
        finally
        {
            Volatile.Write(ref _dispatchBusy, 0);
        }
    }

    // The caller owns the dispatch slot until all worker callbacks and shared job data are retired.
    private void DispatchClaimed(int count, Action<int> workerBody)
    {
        _workerException = null;
        _activeWorkerBody = workerBody;
        Volatile.Write(ref _remainingWorkers, count - 1);
        for (var w = 1; w < count; w++)
            _workerWake[w - 1].Set();

        try
        {
            workerBody(0);
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref _workerException, ExceptionDispatchInfo.Capture(ex), null);
        }
        finally
        {
            // Consume exactly one signal per dispatch. The last worker may still be between
            // decrementing the counter to zero and setting the event.
            _allDone.Wait();
            _activeWorkerBody = null;
        }

        var exception = _workerException;
        _workerException = null;
        exception?.Throw();
    }

    /// <summary>
    /// Executes <paramref name="job"/> across <c>[0, itemCount)</c> in work-stealing batches of
    /// <paramref name="minBatchSize"/> with zero steady-state heap allocations.
    /// </summary>
    public void ParallelFor(int itemCount, int minBatchSize, IParallelJob job)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentOutOfRangeException.ThrowIfNegative(itemCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minBatchSize);
        ArgumentNullException.ThrowIfNull(job);

        if (itemCount == 0)
            return;

        if (itemCount <= minBatchSize || WorkerCount == 1 || Interlocked.CompareExchange(ref _dispatchBusy, 1, 0) != 0)
        {
            for (var i = 0; i < itemCount; i++)
                job.Execute(i, 0);
            return;
        }

        _currentJob = job;
        _jobItemCount = itemCount;
        _jobBatchSize = minBatchSize;
        Volatile.Write(ref _jobCursor, 0);
        var activeWorkers = Math.Min(WorkerCount, 1 + (itemCount - 1) / minBatchSize);
        try
        {
            DispatchClaimed(activeWorkers, _parallelJobDelegate);
        }
        finally
        {
            _currentJob = null;
            Volatile.Write(ref _dispatchBusy, 0);
        }
    }

    /// <summary>
    /// Executes a cached <paramref name="rangeBody"/> delegate <c>(startInclusive, endExclusive, workerIndex)</c>
    /// across <c>[0, itemCount)</c> in work-stealing batches of <paramref name="minBatchSize"/>.
    /// </summary>
    public void ParallelForRange(int itemCount, int minBatchSize, Action<int, int, int> rangeBody)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentOutOfRangeException.ThrowIfNegative(itemCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minBatchSize);
        ArgumentNullException.ThrowIfNull(rangeBody);

        if (itemCount == 0)
            return;

        if (itemCount <= minBatchSize || WorkerCount == 1 || Interlocked.CompareExchange(ref _dispatchBusy, 1, 0) != 0)
        {
            rangeBody(0, itemCount, 0);
            return;
        }

        _currentRangeBody = rangeBody;
        _jobItemCount = itemCount;
        _jobBatchSize = minBatchSize;
        Volatile.Write(ref _jobCursor, 0);
        var activeWorkers = Math.Min(WorkerCount, 1 + (itemCount - 1) / minBatchSize);
        try
        {
            DispatchClaimed(activeWorkers, _parallelRangeDelegate);
        }
        finally
        {
            _currentRangeBody = null;
            Volatile.Write(ref _dispatchBusy, 0);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void RunParallelJobWorker(int workerIndex)
    {
        var job = _currentJob!;
        var count = _jobItemCount;
        var batch = _jobBatchSize;
        while (true)
        {
            var end = Interlocked.Add(ref _jobCursor, batch);
            var start = end - batch;
            if (start >= count)
                break;
            if (end > count)
                end = count;
            for (var i = start; i < end; i++)
                job.Execute(i, workerIndex);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void RunParallelRangeWorker(int workerIndex)
    {
        var body = _currentRangeBody!;
        var count = _jobItemCount;
        var batch = _jobBatchSize;
        while (true)
        {
            var end = Interlocked.Add(ref _jobCursor, batch);
            var start = end - batch;
            if (start >= count)
                break;
            if (end > count)
                end = count;
            body(start, end, workerIndex);
        }
    }

    private void WorkerLoop(int workerIndex)
    {
        var wake = _workerWake[workerIndex - 1];
        while (true)
        {
            wake.Wait();
            if (Volatile.Read(ref _disposed) != 0)
                return;

            try
            {
                Volatile.Read(ref _activeWorkerBody)?.Invoke(workerIndex);
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref _workerException, ExceptionDispatchInfo.Capture(ex), null);
            }
            finally
            {
                if (Interlocked.Decrement(ref _remainingWorkers) == 0)
                    _allDone.Set();
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        for (var i = 0; i < _workerWake.Length; i++)
            _workerWake[i].Set();

        for (var i = 0; i < _workers.Length; i++)
            _workers[i].Join();

        for (var i = 0; i < _workerWake.Length; i++)
            _workerWake[i].Dispose();

        _allDone.Dispose();
    }

    /// <summary>
    /// An auto-reset event for one waiter that spins briefly before it sleeps. A physics step dispatches several short
    /// phases in a row, and waking a sleeping thread costs more than many of them.
    /// </summary>
    private sealed class Signal : IDisposable
    {
        private const int Idle = 0;
        private const int Raised = 1;
        private const int Sleeping = 2;

        // Long enough to cover the gap between two phases of a step, short enough to go idle right after the last one.
        private static readonly long s_spinTicks = Stopwatch.Frequency / 1_000_000 * 20;

        private readonly AutoResetEvent _event = new(false);
        private int _state;

        public void Set()
        {
            if (Interlocked.Exchange(ref _state, Raised) == Sleeping)
                _event.Set();
        }

        public void Wait()
        {
            var start = Stopwatch.GetTimestamp();
            do
            {
                if (Volatile.Read(ref _state) == Raised)
                {
                    Volatile.Write(ref _state, Idle);
                    return;
                }
                Thread.SpinWait(8);
            }
            while (Stopwatch.GetTimestamp() - start < s_spinTicks);

            if (Interlocked.CompareExchange(ref _state, Sleeping, Idle) == Idle)
                _event.WaitOne();
            Volatile.Write(ref _state, Idle);
        }

        public void Dispose() => _event.Dispose();
    }
}
