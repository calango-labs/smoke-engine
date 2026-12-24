using Smoke.Core;

namespace Smoke.Animation;

/// <summary>
/// Callback evaluated in parallel across a <see cref="JobCoordinator"/> using a worker-local
/// <see cref="LocomotionWorkspace"/>. Implement on a reusable object for zero-allocation evaluation.
/// </summary>
public interface IParallelLocomotionTask
{
    void Evaluate(int index, LocomotionWorkspace workspace);
}

/// <summary>
/// Pre-allocates one <see cref="LocomotionWorkspace"/> per worker thread of a <see cref="JobCoordinator"/>
/// so skeletal pose sampling and blending across crowds run in parallel with zero per-frame allocations.
/// </summary>
public sealed class ParallelLocomotionEvaluator : IParallelJob
{
    private readonly LocomotionWorkspace[] _workspaces;
    private IParallelLocomotionTask? _activeTask;

    public ParallelLocomotionEvaluator(int workerCount, int jointCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workerCount);
        _workspaces = new LocomotionWorkspace[workerCount];
        for (var i = 0; i < workerCount; i++)
            _workspaces[i] = new LocomotionWorkspace(jointCount);
    }

    public int WorkerCount => _workspaces.Length;
    public int JointCount => _workspaces[0].JointCount;

    public void EvaluateBatch(JobCoordinator coordinator, int itemCount, int minBatchSize, IParallelLocomotionTask task)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(task);
        if (coordinator.WorkerCount > _workspaces.Length)
            throw new ArgumentException($"Coordinator worker count ({coordinator.WorkerCount}) exceeds pre-allocated workspaces ({_workspaces.Length}).", nameof(coordinator));

        _activeTask = task;
        try
        {
            coordinator.ParallelFor(itemCount, minBatchSize, this);
        }
        finally
        {
            _activeTask = null;
        }
    }

    void IParallelJob.Execute(int index, int workerIndex) =>
        _activeTask!.Evaluate(index, _workspaces[workerIndex]);
}
