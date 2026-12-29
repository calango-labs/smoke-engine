using Smoke.Core;
using Smoke.Extensions;

namespace Smoke.World;

/// <summary>Simulation update cadence tier selected from consumer-supplied relevance.</summary>
public enum SimulationCadenceTier : byte
{
    /// <summary>Entity is suspended and ineligible for updates until relevance rises above the resume threshold.</summary>
    Suspended = 0,

    /// <summary>Lowest active cadence (largest fixed-step interval).</summary>
    Coarse = 1,

    /// <summary>Intermediate active cadence.</summary>
    Reduced = 2,

    /// <summary>Highest active cadence (smallest fixed-step interval, typically every fixed step).</summary>
    Full = 3
}

/// <summary>
/// Relevance thresholds, symmetric hysteresis deadband, and fixed-step intervals for
/// <see cref="SimulationCadenceScheduler"/>.
/// Higher relevance maps to higher update frequency; relevance below <see cref="CoarseThreshold"/>
/// (with hysteresis) suspends the entity.
/// </summary>
public readonly record struct SimulationCadencePolicy
{
    public static SimulationCadencePolicy Default { get; } = new(
        fullThreshold: 0.75f,
        reducedThreshold: 0.40f,
        coarseThreshold: 0.10f,
        hysteresis: 0.05f,
        fullInterval: 1,
        reducedInterval: 2,
        coarseInterval: 4);

    public SimulationCadencePolicy(
        float fullThreshold,
        float reducedThreshold,
        float coarseThreshold,
        float hysteresis = 0.05f,
        int fullInterval = 1,
        int reducedInterval = 2,
        int coarseInterval = 4)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(fullThreshold);
        ArgumentOutOfRangeException.ThrowIfNotFinite(reducedThreshold);
        ArgumentOutOfRangeException.ThrowIfNotFinite(coarseThreshold);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(hysteresis);

        if (reducedThreshold >= fullThreshold)
            throw new ArgumentOutOfRangeException(nameof(reducedThreshold), "ReducedThreshold must be less than FullThreshold.");
        if (coarseThreshold >= reducedThreshold)
            throw new ArgumentOutOfRangeException(nameof(coarseThreshold), "CoarseThreshold must be less than ReducedThreshold.");
        if (hysteresis >= (fullThreshold - reducedThreshold) * 0.5f)
            throw new ArgumentOutOfRangeException(nameof(hysteresis), "Hysteresis must be strictly less than half the distance between FullThreshold and ReducedThreshold.");
        if (hysteresis >= (reducedThreshold - coarseThreshold) * 0.5f)
            throw new ArgumentOutOfRangeException(nameof(hysteresis), "Hysteresis must be strictly less than half the distance between ReducedThreshold and CoarseThreshold.");

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fullInterval);
        if (reducedInterval < fullInterval)
            throw new ArgumentOutOfRangeException(nameof(reducedInterval), "ReducedInterval must be greater than or equal to FullInterval.");
        if (coarseInterval < reducedInterval)
            throw new ArgumentOutOfRangeException(nameof(coarseInterval), "CoarseInterval must be greater than or equal to ReducedInterval.");

        FullThreshold = fullThreshold;
        ReducedThreshold = reducedThreshold;
        CoarseThreshold = coarseThreshold;
        Hysteresis = hysteresis;
        FullInterval = fullInterval;
        ReducedInterval = reducedInterval;
        CoarseInterval = coarseInterval;
    }

    public float FullThreshold { get; }
    public float ReducedThreshold { get; }
    public float CoarseThreshold { get; }
    public float Hysteresis { get; }
    public int FullInterval { get; }
    public int ReducedInterval { get; }
    public int CoarseInterval { get; }

    /// <summary>Returns the fixed-step interval for <paramref name="tier"/>, or <c>0</c> when <see cref="SimulationCadenceTier.Suspended"/>.</summary>
    public int GetInterval(SimulationCadenceTier tier) => tier switch
    {
        SimulationCadenceTier.Full => FullInterval,
        SimulationCadenceTier.Reduced => ReducedInterval,
        SimulationCadenceTier.Coarse => CoarseInterval,
        _ => 0
    };

    /// <summary>Classifies an initial relevance value without hysteresis bias.</summary>
    public SimulationCadenceTier ClassifyInitial(float relevance)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(relevance);
        if (relevance >= FullThreshold)
            return SimulationCadenceTier.Full;
        if (relevance >= ReducedThreshold)
            return SimulationCadenceTier.Reduced;
        if (relevance >= CoarseThreshold)
            return SimulationCadenceTier.Coarse;
        return SimulationCadenceTier.Suspended;
    }

    /// <summary>
    /// Evaluates the next tier from <paramref name="previous"/> using symmetric hysteresis:
    /// promotions require <c>relevance &gt;= threshold + Hysteresis</c>;
    /// demotions require <c>relevance &lt; threshold - Hysteresis</c>.
    /// </summary>
    public SimulationCadenceTier EvaluateTransition(SimulationCadenceTier previous, float relevance)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(relevance);
        var h = Hysteresis;

        return previous switch
        {
            SimulationCadenceTier.Full =>
                relevance >= FullThreshold - h ? SimulationCadenceTier.Full :
                relevance >= ReducedThreshold - h ? SimulationCadenceTier.Reduced :
                relevance >= CoarseThreshold - h ? SimulationCadenceTier.Coarse :
                SimulationCadenceTier.Suspended,

            SimulationCadenceTier.Reduced =>
                relevance >= FullThreshold + h ? SimulationCadenceTier.Full :
                relevance >= ReducedThreshold - h ? SimulationCadenceTier.Reduced :
                relevance >= CoarseThreshold - h ? SimulationCadenceTier.Coarse :
                SimulationCadenceTier.Suspended,

            SimulationCadenceTier.Coarse =>
                relevance >= FullThreshold + h ? SimulationCadenceTier.Full :
                relevance >= ReducedThreshold + h ? SimulationCadenceTier.Reduced :
                relevance >= CoarseThreshold - h ? SimulationCadenceTier.Coarse :
                SimulationCadenceTier.Suspended,

            _ =>
                relevance >= FullThreshold + h ? SimulationCadenceTier.Full :
                relevance >= ReducedThreshold + h ? SimulationCadenceTier.Reduced :
                relevance >= CoarseThreshold + h ? SimulationCadenceTier.Coarse :
                SimulationCadenceTier.Suspended
        };
    }
}

/// <summary>Generational handle identifying a registered entity in a <see cref="SimulationCadenceScheduler"/>.</summary>
public readonly record struct SimulationLodHandle
{
    internal readonly SlotHandle Slot;

    internal SimulationLodHandle(SlotHandle slot)
    {
        Slot = slot;
    }

    public static SimulationLodHandle Invalid => new(SlotHandle.Invalid);
    public bool IsValid => Slot.IsValid;
    public int SlotIndex => Slot.Index;
    public uint Generation => Slot.Generation;
}

/// <summary>Read-only snapshot of a registered entity's cadence, deferral, and execution state.</summary>
public readonly record struct SimulationCadenceEntityState(
    SimulationLodHandle Handle,
    ulong UserData,
    float Relevance,
    SimulationCadenceTier Tier,
    int Interval,
    SimulationTime LastExecutedAt,
    ulong LastExecutedStep,
    bool HasExecuted,
    bool IsPendingResume,
    int DeferredSteps,
    long TotalExecutions,
    long TotalDeferrals);

/// <summary>One admitted simulation update produced by <see cref="SimulationCadenceScheduler.Step"/>.</summary>
public readonly record struct SimulationCadenceDispatch(
    SimulationLodHandle Handle,
    ulong UserData,
    SimulationCadenceTier Tier,
    int Interval,
    float Relevance,
    SimulationTime DispatchedAt,
    SimulationTime ElapsedSinceLastExecution,
    ulong StepNumber,
    int DeferredSteps,
    bool IsFirstExecution,
    bool IsResumedFromSuspension);

/// <summary>Summary metrics for a single fixed-step evaluation of <see cref="SimulationCadenceScheduler"/>.</summary>
public readonly record struct SimulationCadenceStepResult(
    ulong StepNumber,
    SimulationTime CurrentTime,
    int Budget,
    int ActiveCount,
    int EligibleCount,
    int ExecutedCount,
    int DeferredCount,
    int SuspendedCount,
    bool WasPaused);

/// <summary>
/// Opt-in, portable, zero-allocation-per-step simulation cadence scheduler driven by consumer-supplied relevance.
/// Consumes <see cref="SimulationTimeline.CurrentTime"/> and <see cref="SimulationTimeline.IsPaused"/> without
/// advancing or mutating the timeline. Owned by a single simulation thread.
/// </summary>
/// <remarks>
/// <para><b>First execution:</b> Entities registered with an active tier (<see cref="SimulationCadenceTier.Full"/>,
/// <see cref="SimulationCadenceTier.Reduced"/>, or <see cref="SimulationCadenceTier.Coarse"/>) become eligible on the
/// next fixed step. Their initial <c>ElapsedSinceLastExecution</c> equals <c>CurrentTime - RegisteredAt</c>, and
/// <see cref="SimulationCadenceDispatch.IsFirstExecution"/> is <c>true</c>. Entities registered below the coarse
/// threshold start <see cref="SimulationCadenceTier.Suspended"/> and do not execute until relevance rises above
/// <c>CoarseThreshold + Hysteresis</c>.</para>
/// <para><b>Suspension and resumption:</b> Suspended entities are neither eligible nor deferred and do not consume
/// step budget. Their <c>LastExecutedAt</c> timestamp is preserved across suspension. When relevance rises back above
/// <c>CoarseThreshold + Hysteresis</c>, the entity becomes immediately eligible on the next step (subject to budget),
/// reports <see cref="SimulationCadenceDispatch.IsResumedFromSuspension"/> as <c>true</c>, and delivers the exact
/// <see cref="SimulationTime"/> elapsed since its last real execution.</para>
/// <para><b>Fairness and tie-breaking:</b> Eligible entities in a fixed step are ordered deterministically by:
/// (1) consecutive deferred steps descending (guaranteeing bounded wait and no starvation under any finite load with
/// positive budget), (2) <see cref="SimulationCadenceTier"/> descending (<c>Full &gt; Reduced &gt; Coarse</c>),
/// (3) consumer relevance descending, and (4) monotonic registration sequence ascending. Unregistering an entity
/// clears all slot state and invalidates its generational handle so reused slots never inherit prior deferral or
/// elapsed time.</para>
/// </remarks>
public sealed class SimulationCadenceScheduler
{
    private struct Entry
    {
        public ulong UserData;
        public ulong RegistrationOrder;
        public float Relevance;
        public SimulationCadenceTier Tier;
        public SimulationTime LastExecutedAt;
        public ulong LastExecutedStep;
        public bool HasExecuted;
        public bool PendingFirstExecution;
        public bool PendingResume;
        public int DeferredSteps;
        public long TotalExecutions;
        public long TotalDeferrals;
    }

    private readonly struct EligibleSlotComparer(Entry[] entries) : IComparer<int>
    {
        public int Compare(int leftSlot, int rightSlot)
        {
            ref readonly var left = ref entries[leftSlot];
            ref readonly var right = ref entries[rightSlot];

            var cmp = right.DeferredSteps.CompareTo(left.DeferredSteps);
            if (cmp != 0)
                return cmp;

            cmp = ((byte)right.Tier).CompareTo((byte)left.Tier);
            if (cmp != 0)
                return cmp;

            cmp = right.Relevance.CompareTo(left.Relevance);
            if (cmp != 0)
                return cmp;

            return left.RegistrationOrder.CompareTo(right.RegistrationOrder);
        }
    }

    private readonly GenerationalSlotPool _pool;
    private readonly Entry[] _entries;
    private readonly SlotHandle[] _handles;
    private readonly int[] _eligibleSlots;
    private readonly SimulationCadenceDispatch[] _dispatches;

    private ulong _stepNumber;
    private ulong _nextRegistrationOrder = 1;
    private SimulationTime _lastObservedTime;
    private bool _hasObservedTime;
    private int _lastDispatchCount;
    private SimulationCadenceStepResult _lastStepResult;

    public SimulationCadenceScheduler(int capacity, SimulationCadencePolicy? policy = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);

        Policy = policy ?? SimulationCadencePolicy.Default;
        _pool = new GenerationalSlotPool(capacity);
        _entries = new Entry[capacity];
        _handles = new SlotHandle[capacity];
        _eligibleSlots = new int[capacity];
        _dispatches = new SimulationCadenceDispatch[capacity];
    }

    public int Capacity => _pool.Capacity;
    public int ActiveCount => _pool.ActiveCount;
    public int AvailableCount => _pool.AvailableCount;
    public SimulationCadencePolicy Policy { get; }
    public ulong CurrentStep => _stepNumber;
    public long TotalExecutedUpdates { get; private set; }
    public long TotalDeferredUpdates { get; private set; }
    public SimulationCadenceStepResult LastStepResult => _lastStepResult;

    /// <summary>Updates admitted during the most recent <see cref="Step"/> call, in deterministic dispatch order.</summary>
    public ReadOnlySpan<SimulationCadenceDispatch> LastDispatches => _dispatches.AsSpan(0, _lastDispatchCount);

    public bool IsAlive(SimulationLodHandle handle) => _pool.IsAlive(handle.Slot);

    /// <summary>
    /// Registers an entity with <paramref name="initialRelevance"/> at <paramref name="timeline"/>'s current time
    /// without advancing or mutating the timeline.
    /// </summary>
    public SimulationLodHandle Register(float initialRelevance, SimulationTimeline timeline, ulong userData = 0)
    {
        if (!TryRegister(initialRelevance, timeline, out var handle, userData))
            throw new InvalidOperationException($"SimulationCadenceScheduler capacity ({Capacity}) exceeded.");
        return handle;
    }

    /// <summary>
    /// Attempts to register an entity with <paramref name="initialRelevance"/> at <paramref name="timeline"/>'s
    /// current time without advancing or mutating the timeline.
    /// </summary>
    public bool TryRegister(
        float initialRelevance,
        SimulationTimeline timeline,
        out SimulationLodHandle handle,
        ulong userData = 0)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        ArgumentOutOfRangeException.ThrowIfNotFinite(initialRelevance);

        var currentTime = ObserveTime(timeline.CurrentTime);
        if (!_pool.TryAllocate(out var slotHandle))
        {
            handle = SimulationLodHandle.Invalid;
            return false;
        }

        var tier = Policy.ClassifyInitial(initialRelevance);
        var slot = slotHandle.Index;
        _handles[slot] = slotHandle;
        _entries[slot] = new Entry
        {
            UserData = userData,
            RegistrationOrder = _nextRegistrationOrder++,
            Relevance = initialRelevance,
            Tier = tier,
            LastExecutedAt = currentTime,
            LastExecutedStep = 0,
            HasExecuted = false,
            PendingFirstExecution = tier != SimulationCadenceTier.Suspended,
            PendingResume = false,
            DeferredSteps = 0,
            TotalExecutions = 0,
            TotalDeferrals = 0
        };

        handle = new SimulationLodHandle(slotHandle);
        return true;
    }

    /// <summary>
    /// Removes a registered entity, invalidating its handle and clearing all slot timing and deferral state
    /// so subsequent registrations reusing the slot never inherit prior delay.
    /// </summary>
    public bool Unregister(SimulationLodHandle handle)
    {
        if (!_pool.Release(handle.Slot))
            return false;

        var slot = handle.Slot.Index;
        _handles[slot] = SlotHandle.Invalid;
        _entries[slot] = default;
        return true;
    }

    /// <summary>
    /// Updates an entity's consumer-supplied relevance and applies policy hysteresis for tier transitions
    /// and suspension/resumption. Returns <c>false</c> if <paramref name="handle"/> is invalid or stale.
    /// </summary>
    public bool SetRelevance(SimulationLodHandle handle, float relevance)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(relevance);
        if (!_pool.IsAlive(handle.Slot))
            return false;

        ref var entry = ref _entries[handle.Slot.Index];
        var previousTier = entry.Tier;
        var nextTier = Policy.EvaluateTransition(previousTier, relevance);

        entry.Relevance = relevance;
        entry.Tier = nextTier;

        if (previousTier != SimulationCadenceTier.Suspended && nextTier == SimulationCadenceTier.Suspended)
        {
            entry.DeferredSteps = 0;
            entry.PendingFirstExecution = false;
            entry.PendingResume = false;
        }
        else if (previousTier == SimulationCadenceTier.Suspended && nextTier != SimulationCadenceTier.Suspended)
        {
            entry.PendingResume = true;
            entry.DeferredSteps = 0;
        }

        return true;
    }

    /// <summary>Reads the current state of a live registered entity.</summary>
    public bool TryGetState(SimulationLodHandle handle, out SimulationCadenceEntityState state)
    {
        if (!_pool.IsAlive(handle.Slot))
        {
            state = default;
            return false;
        }

        ref readonly var entry = ref _entries[handle.Slot.Index];
        state = new SimulationCadenceEntityState(
            Handle: handle,
            UserData: entry.UserData,
            Relevance: entry.Relevance,
            Tier: entry.Tier,
            Interval: Policy.GetInterval(entry.Tier),
            LastExecutedAt: entry.LastExecutedAt,
            LastExecutedStep: entry.LastExecutedStep,
            HasExecuted: entry.HasExecuted,
            IsPendingResume: entry.PendingResume,
            DeferredSteps: entry.DeferredSteps,
            TotalExecutions: entry.TotalExecutions,
            TotalDeferrals: entry.TotalDeferrals);
        return true;
    }

    /// <summary>
    /// Evaluates one fixed simulation step against <paramref name="timeline"/> without advancing it,
    /// admitting up to <paramref name="maxUpdates"/> eligible entities in fair deterministic order.
    /// When <see cref="SimulationTimeline.IsPaused"/> is <c>true</c>, no updates are executed or deferred
    /// and <see cref="CurrentStep"/> does not advance.
    /// </summary>
    public SimulationCadenceStepResult Step(SimulationTimeline timeline, int maxUpdates)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        ArgumentOutOfRangeException.ThrowIfNegative(maxUpdates);

        var currentTime = ObserveTime(timeline.CurrentTime);
        _lastDispatchCount = 0;

        var activeSlots = _pool.ActiveSlots;
        var activeCount = activeSlots.Length;

        if (timeline.IsPaused)
        {
            var pausedSuspended = 0;
            for (var i = 0; i < activeCount; i++)
            {
                if (_entries[activeSlots[i]].Tier == SimulationCadenceTier.Suspended)
                    pausedSuspended++;
            }

            _lastStepResult = new SimulationCadenceStepResult(
                StepNumber: _stepNumber,
                CurrentTime: currentTime,
                Budget: maxUpdates,
                ActiveCount: activeCount,
                EligibleCount: 0,
                ExecutedCount: 0,
                DeferredCount: 0,
                SuspendedCount: pausedSuspended,
                WasPaused: true);
            return _lastStepResult;
        }

        _stepNumber++;
        var stepNumber = _stepNumber;
        var eligibleCount = 0;
        var suspendedCount = 0;

        for (var i = 0; i < activeCount; i++)
        {
            var slot = activeSlots[i];
            ref readonly var entry = ref _entries[slot];
            if (entry.Tier == SimulationCadenceTier.Suspended)
            {
                suspendedCount++;
                continue;
            }

            if (entry.HasExecuted && entry.LastExecutedStep == stepNumber)
                continue;

            var interval = Policy.GetInterval(entry.Tier);
            var isEligible =
                entry.PendingFirstExecution ||
                entry.PendingResume ||
                !entry.HasExecuted ||
                (stepNumber - entry.LastExecutedStep) >= (ulong)interval;

            if (isEligible)
                _eligibleSlots[eligibleCount++] = slot;
        }

        if (eligibleCount == 0)
        {
            _lastStepResult = new SimulationCadenceStepResult(
                StepNumber: stepNumber,
                CurrentTime: currentTime,
                Budget: maxUpdates,
                ActiveCount: activeCount,
                EligibleCount: 0,
                ExecutedCount: 0,
                DeferredCount: 0,
                SuspendedCount: suspendedCount,
                WasPaused: false);
            return _lastStepResult;
        }

        if (maxUpdates == 0)
        {
            for (var i = 0; i < eligibleCount; i++)
            {
                ref var deferred = ref _entries[_eligibleSlots[i]];
                deferred.DeferredSteps++;
                deferred.TotalDeferrals++;
            }

            TotalDeferredUpdates += eligibleCount;
            _lastStepResult = new SimulationCadenceStepResult(
                StepNumber: stepNumber,
                CurrentTime: currentTime,
                Budget: 0,
                ActiveCount: activeCount,
                EligibleCount: eligibleCount,
                ExecutedCount: 0,
                DeferredCount: eligibleCount,
                SuspendedCount: suspendedCount,
                WasPaused: false);
            return _lastStepResult;
        }

        _eligibleSlots.AsSpan(0, eligibleCount).Sort(new EligibleSlotComparer(_entries));

        var executedCount = Math.Min(eligibleCount, maxUpdates);
        var deferredCount = eligibleCount - executedCount;

        for (var i = 0; i < executedCount; i++)
        {
            var slot = _eligibleSlots[i];
            ref var entry = ref _entries[slot];
            var elapsed = currentTime - entry.LastExecutedAt;
            var isFirst = !entry.HasExecuted;
            var isResumed = entry.PendingResume;
            var deferredBeforeExecution = entry.DeferredSteps;

            _dispatches[i] = new SimulationCadenceDispatch(
                Handle: new SimulationLodHandle(_handles[slot]),
                UserData: entry.UserData,
                Tier: entry.Tier,
                Interval: Policy.GetInterval(entry.Tier),
                Relevance: entry.Relevance,
                DispatchedAt: currentTime,
                ElapsedSinceLastExecution: elapsed,
                StepNumber: stepNumber,
                DeferredSteps: deferredBeforeExecution,
                IsFirstExecution: isFirst,
                IsResumedFromSuspension: isResumed);

            entry.LastExecutedAt = currentTime;
            entry.LastExecutedStep = stepNumber;
            entry.HasExecuted = true;
            entry.PendingFirstExecution = false;
            entry.PendingResume = false;
            entry.DeferredSteps = 0;
            entry.TotalExecutions++;
        }

        for (var i = executedCount; i < eligibleCount; i++)
        {
            ref var deferred = ref _entries[_eligibleSlots[i]];
            deferred.DeferredSteps++;
            deferred.TotalDeferrals++;
        }

        _lastDispatchCount = executedCount;
        TotalExecutedUpdates += executedCount;
        TotalDeferredUpdates += deferredCount;

        _lastStepResult = new SimulationCadenceStepResult(
            StepNumber: stepNumber,
            CurrentTime: currentTime,
            Budget: maxUpdates,
            ActiveCount: activeCount,
            EligibleCount: eligibleCount,
            ExecutedCount: executedCount,
            DeferredCount: deferredCount,
            SuspendedCount: suspendedCount,
            WasPaused: false);
        return _lastStepResult;
    }

    /// <summary>Resets all entities, counters, step state, and observed timeline watermarks.</summary>
    public void Reset()
    {
        _pool.Reset();
        Array.Clear(_entries);
        Array.Clear(_handles);
        Array.Clear(_dispatches);
        _stepNumber = 0;
        _nextRegistrationOrder = 1;
        _lastObservedTime = default;
        _hasObservedTime = false;
        _lastDispatchCount = 0;
        _lastStepResult = default;
        TotalExecutedUpdates = 0;
        TotalDeferredUpdates = 0;
    }

    private SimulationTime ObserveTime(SimulationTime currentTime)
    {
        if (_hasObservedTime && currentTime < _lastObservedTime)
            throw new InvalidOperationException(
                $"SimulationTimeline moved backwards from {_lastObservedTime} to {currentTime}. Call Reset() before replaying from an earlier time.");

        _lastObservedTime = currentTime;
        _hasObservedTime = true;
        return currentTime;
    }
}
