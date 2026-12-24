using BepuPhysics;
using BepuUtilities;
using System.Diagnostics;

namespace Smoke.Physics;

/// <summary>Managed allocations on the stepping thread during the last completed collision and solve phases.</summary>
public sealed class PhysicsAllocationTracker
{
    private long _beforeCollision;
    private long _beforeSolve;
    private long _phaseStart;

    /// <summary>Elapsed wall time in Stopwatch ticks, including worker synchronization.</summary>
    public long CollisionTicks { get; private set; }
    public long SolveTicks { get; private set; }
    public int ActiveBodies { get; private set; }
    public int WorkerCount { get; private set; }
    private readonly Simulation _simulation;

    internal PhysicsAllocationTracker(Simulation simulation)
    {
        _simulation = simulation;
        var timestepper = (DefaultTimestepper)simulation.Timestepper;
        timestepper.BeforeCollisionDetection += BeginCollision;
        timestepper.CollisionsDetected += BeginSolve;
        timestepper.ConstraintsSolved += EndSolve;
    }

    public long CollisionBytes { get; private set; }
    public long SolveBytes { get; private set; }
    public ulong CompletedSteps { get; private set; }

    private void BeginCollision(float dt, IThreadDispatcher? dispatcher)
    {
        ActiveBodies = _simulation.Bodies.ActiveSet.Count;
        WorkerCount = dispatcher?.ThreadCount ?? 1;
        _beforeCollision = GC.GetAllocatedBytesForCurrentThread();
        _phaseStart = Stopwatch.GetTimestamp();
    }

    private void BeginSolve(float dt, IThreadDispatcher? dispatcher)
    {
        var now = Stopwatch.GetTimestamp();
        CollisionTicks = now - _phaseStart;
        _phaseStart = now;
        _beforeSolve = GC.GetAllocatedBytesForCurrentThread();
        CollisionBytes = _beforeSolve - _beforeCollision;
    }

    private void EndSolve(float dt, IThreadDispatcher? dispatcher)
    {
        SolveTicks = Stopwatch.GetTimestamp() - _phaseStart;
        SolveBytes = GC.GetAllocatedBytesForCurrentThread() - _beforeSolve;
        CompletedSteps++;
    }
}

public sealed partial class PhysicsWorld
{
    private PhysicsAllocationTracker? _allocationTracker;

    /// <summary>Enable once during profiler setup. The subscriptions share the lifetime of this world's timestepper.</summary>
    public PhysicsAllocationTracker EnableAllocationTracking()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _allocationTracker ??= new PhysicsAllocationTracker(_simulation);
    }
}
