using BepuUtilities;
using BepuUtilities.Memory;
using Smoke.Core;

namespace Smoke.Physics;

/// <summary>
/// Adapts a shared <see cref="JobCoordinator"/> to BepuPhysics's <see cref="IThreadDispatcher"/>,
/// maintaining per-worker <see cref="WorkerBufferPools"/> without creating duplicate worker threads.
/// </summary>
internal sealed unsafe class PhysicsJobThreadDispatcher : IThreadDispatcher
{
    private readonly JobCoordinator _coordinator;
    private readonly bool _ownsCoordinator;
    private readonly WorkerBufferPools _workerPools;
    private readonly Action<int> _fnTrampoline;
    private delegate*<int, IThreadDispatcher, void> _activeFn;
    private bool _disposed;

    public PhysicsJobThreadDispatcher(JobCoordinator coordinator, bool ownsCoordinator, int threadPoolBlockAllocationSize = 16384)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        _coordinator = coordinator;
        _ownsCoordinator = ownsCoordinator;
        _workerPools = new WorkerBufferPools(coordinator.WorkerCount, threadPoolBlockAllocationSize);
        _fnTrampoline = InvokeFunctionPointer;
    }

    public int ThreadCount => _coordinator.WorkerCount;
    public WorkerBufferPools WorkerPools => _workerPools;
    public void* UnmanagedContext { get; private set; }
    public object? ManagedContext { get; private set; }

    public void DispatchWorkers(
        delegate*<int, IThreadDispatcher, void> workerBody,
        int maximumWorkerCount,
        void* unmanagedContext = null,
        object? managedContext = null)
    {
        if (maximumWorkerCount <= 0)
            return;

        UnmanagedContext = unmanagedContext;
        ManagedContext = managedContext;
        _activeFn = workerBody;
        try
        {
            _coordinator.DispatchWorkers(Math.Min(maximumWorkerCount, _coordinator.WorkerCount), _fnTrampoline);
        }
        finally
        {
            _activeFn = null;
            UnmanagedContext = null;
            ManagedContext = null;
        }
    }

    public void DispatchWorkers(
        Action<int> workerBody,
        int maximumWorkerCount,
        void* unmanagedContext = null,
        object? managedContext = null)
    {
        if (maximumWorkerCount <= 0)
            return;

        UnmanagedContext = unmanagedContext;
        ManagedContext = managedContext;
        try
        {
            _coordinator.DispatchWorkers(Math.Min(maximumWorkerCount, _coordinator.WorkerCount), workerBody);
        }
        finally
        {
            UnmanagedContext = null;
            ManagedContext = null;
        }
    }

    private void InvokeFunctionPointer(int workerIndex) => _activeFn(workerIndex, this);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _workerPools.Dispose();
        if (_ownsCoordinator)
            _coordinator.Dispose();
    }
}
