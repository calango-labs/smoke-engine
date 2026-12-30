using Smoke.Core;
using Smoke.Hosting;
using Smoke.Persistence;
using System.Numerics;

namespace Smoke.World;

/// <summary>Edge kind emitted by <see cref="WorldTriggerTracker"/>.</summary>
public enum TriggerEdgeKind : byte
{
    Enter = 0,
    Stay = 1,
    Exit = 2
}

/// <summary>Value-type event published to <see cref="GameEventBus"/> when a trigger volume changes state.</summary>
public readonly record struct TriggerVolumeEvent(int TriggerId, TriggerEdgeKind Edge, SimulationTime Time);

/// <summary>Immutable definition of an axis-aligned trigger volume evaluated via <see cref="WorldVolume"/>.</summary>
public readonly record struct TriggerVolumeDefinition(
    int TriggerId,
    Vector3 Center,
    Vector3 Size,
    float ReachBelow = 0f,
    bool OneShot = false,
    long CooldownMicroseconds = 0,
    int ConditionId = 0,
    int OwnerTag = 0);

/// <summary>
/// Allocation-free tracker for <see cref="WorldVolume"/> trigger volumes with Enter/Stay/Exit edge semantics,
/// one-shot consumption, cooldowns in <see cref="SimulationTime"/>, optional conditions, and checkpoint serialization.
/// </summary>
public sealed class WorldTriggerTracker : ISaveParticipant
{
    private struct TriggerState
    {
        public TriggerVolumeDefinition Definition;
        public bool WasInside;
        public bool Consumed;
        public SimulationTime CooldownUntil;
    }

    private readonly TriggerState[] _triggers;
    private readonly Dictionary<int, int> _indexById;
    private int _count;

    public WorldTriggerTracker(int capacity, string saveSectionId = "world.triggers")
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentException.ThrowIfNullOrWhiteSpace(saveSectionId);
        _triggers = new TriggerState[capacity];
        _indexById = new Dictionary<int, int>(capacity);
        SectionId = saveSectionId;
    }

    public string SectionId { get; }
    public uint SchemaVersion => 1;
    public int Count => _count;

    public void Register(in TriggerVolumeDefinition definition)
    {
        if (_count >= _triggers.Length)
            throw new InvalidOperationException("WorldTriggerTracker capacity reached.");
        if (_indexById.ContainsKey(definition.TriggerId))
            throw new ArgumentException($"Duplicate trigger ID {definition.TriggerId}.", nameof(definition));

        int slot = _count++;
        _triggers[slot] = new TriggerState { Definition = definition };
        _indexById.Add(definition.TriggerId, slot);
    }

    public bool IsConsumed(int triggerId) =>
        _indexById.TryGetValue(triggerId, out int slot) && _triggers[slot].Consumed;

    public bool IsInside(int triggerId) =>
        _indexById.TryGetValue(triggerId, out int slot) && _triggers[slot].WasInside;

    public void Rearm(int triggerId)
    {
        if (!_indexById.TryGetValue(triggerId, out int slot))
            throw new KeyNotFoundException($"Trigger {triggerId} not found.");
        _triggers[slot].Consumed = false;
        _triggers[slot].CooldownUntil = default;
    }

    public void ClearByOwnerTag(int ownerTag)
    {
        for (int i = 0; i < _count; i++)
        {
            if (_triggers[i].Definition.OwnerTag == ownerTag)
                _triggers[i].WasInside = false;
        }
    }

    /// <summary>
    /// Evaluates all registered volumes against <paramref name="probePosition"/> at <paramref name="now"/>.
    /// Zero allocations on the hot path.
    /// </summary>
    public int Evaluate(
        Vector3 probePosition,
        SimulationTime now,
        Func<int, bool>? evaluateCondition = null,
        GameEventBus? eventBus = null,
        Action<TriggerVolumeEvent>? onEdge = null)
    {
        int emitted = 0;
        for (int i = 0; i < _count; i++)
        {
            ref var st = ref _triggers[i];
            var def = st.Definition;
            bool inside = WorldVolume.Contains(def.Center, def.Size, probePosition, def.ReachBelow);
            bool wasInside = st.WasInside;

            if (inside && !wasInside)
            {
                st.WasInside = true;
                if (st.Consumed)
                    continue;
                if (def.CooldownMicroseconds > 0 && now.Microseconds < st.CooldownUntil.Microseconds)
                    continue;
                if (def.ConditionId != 0 && (evaluateCondition is null || !evaluateCondition(def.ConditionId)))
                    continue;

                if (def.OneShot)
                    st.Consumed = true;
                if (def.CooldownMicroseconds > 0)
                    st.CooldownUntil = new SimulationTime(now.Microseconds + def.CooldownMicroseconds);

                var evt = new TriggerVolumeEvent(def.TriggerId, TriggerEdgeKind.Enter, now);
                eventBus?.TryPublish(in evt);
                onEdge?.Invoke(evt);
                emitted++;
            }
            else if (inside && wasInside)
            {
                if (!st.Consumed)
                {
                    var evt = new TriggerVolumeEvent(def.TriggerId, TriggerEdgeKind.Stay, now);
                    eventBus?.TryPublish(in evt);
                    onEdge?.Invoke(evt);
                    emitted++;
                }
            }
            else if (!inside && wasInside)
            {
                st.WasInside = false;
                var evt = new TriggerVolumeEvent(def.TriggerId, TriggerEdgeKind.Exit, now);
                eventBus?.TryPublish(in evt);
                onEdge?.Invoke(evt);
                emitted++;
            }
        }
        return emitted;
    }

    public void WriteState(BinaryWriter writer)
    {
        writer.Write(_count);
        for (int i = 0; i < _count; i++)
        {
            ref var st = ref _triggers[i];
            writer.Write(st.Definition.TriggerId);
            writer.Write(st.WasInside);
            writer.Write(st.Consumed);
            writer.Write(st.CooldownUntil.Microseconds);
        }
    }

    public void ReadState(BinaryReader reader, uint schemaVersion)
    {
        if (schemaVersion != 1)
            throw new NotSupportedException($"Unsupported trigger schema version {schemaVersion}.");
        int count = reader.ReadInt32();
        for (int i = 0; i < count; i++)
        {
            int id = reader.ReadInt32();
            bool wasInside = reader.ReadBoolean();
            bool consumed = reader.ReadBoolean();
            long cooldown = reader.ReadInt64();
            if (_indexById.TryGetValue(id, out int slot))
            {
                _triggers[slot].WasInside = wasInside;
                _triggers[slot].Consumed = consumed;
                _triggers[slot].CooldownUntil = new SimulationTime(cooldown);
            }
        }
    }
}

/// <summary>Step kind inside a <see cref="SequenceDefinition"/>.</summary>
public enum SequenceStepKind : byte
{
    InvokeAction = 0,
    WaitDuration = 1,
    WaitSignal = 2,
    EmitSignal = 3,
    WaitCondition = 4
}

/// <summary>Single ordered step in a sequence.</summary>
public readonly record struct SequenceStep(
    SequenceStepKind Kind,
    int PayloadId = 0,
    long DurationMicroseconds = 0);

/// <summary>Immutable consumer-authored sequence definition.</summary>
public sealed class SequenceDefinition
{
    private readonly SequenceStep[] _steps;

    public SequenceDefinition(int sequenceId, ReadOnlySpan<SequenceStep> steps, bool oneShot = true, int ownerTag = 0)
    {
        if (steps.IsEmpty)
            throw new ArgumentException("Sequence must contain at least one step.", nameof(steps));
        SequenceId = sequenceId;
        OneShot = oneShot;
        OwnerTag = ownerTag;
        _steps = steps.ToArray();
    }

    public int SequenceId { get; }
    public bool OneShot { get; }
    public int OwnerTag { get; }
    public ReadOnlySpan<SequenceStep> Steps => _steps;
}

/// <summary>Status of a sequence instance inside <see cref="WorldSequenceRunner"/>.</summary>
public enum SequenceRunState : byte
{
    Idle = 0,
    Running = 1,
    Completed = 2,
    Cancelled = 3
}

/// <summary>
/// Deterministic, bounded-work sequence runner driven by <see cref="SimulationTime"/>.
/// Supports ordered actions, duration waits, signal waits, condition waits, reentrant signal queues,
/// pause/resume, cancellation on scene unload, and checkpoint serialization.
/// </summary>
public sealed class WorldSequenceRunner : ISaveParticipant
{
    private struct SequenceInstance
    {
        public SequenceDefinition Definition;
        public SequenceRunState State;
        public int StepIndex;
        public long WaitRemainingMicroseconds;
        public bool Consumed;
    }

    private readonly SequenceInstance[] _instances;
    private readonly Dictionary<int, int> _slotById;
    private readonly int[] _signalQueue;
    private int _signalHead;
    private int _signalCount;
    private int _instanceCount;
    private readonly int _maxStepsPerTick;

    public WorldSequenceRunner(
        int sequenceCapacity = 32,
        int signalQueueCapacity = 64,
        int maxStepsPerTick = 64,
        string saveSectionId = "world.sequences")
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sequenceCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(signalQueueCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxStepsPerTick);
        ArgumentException.ThrowIfNullOrWhiteSpace(saveSectionId);

        _instances = new SequenceInstance[sequenceCapacity];
        _slotById = new Dictionary<int, int>(sequenceCapacity);
        _signalQueue = new int[signalQueueCapacity];
        _maxStepsPerTick = maxStepsPerTick;
        SectionId = saveSectionId;
    }

    public string SectionId { get; }
    public uint SchemaVersion => 1;
    public bool IsPaused { get; set; }
    public int PendingSignalCount => _signalCount;
    public int LastTickExecutedSteps { get; private set; }
    public bool LastTickHitWorkBudget { get; private set; }

    public void Register(SequenceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (_instanceCount >= _instances.Length)
            throw new InvalidOperationException("WorldSequenceRunner capacity reached.");
        if (_slotById.ContainsKey(definition.SequenceId))
            throw new ArgumentException($"Duplicate sequence ID {definition.SequenceId}.", nameof(definition));

        int slot = _instanceCount++;
        _instances[slot] = new SequenceInstance { Definition = definition, State = SequenceRunState.Idle };
        _slotById.Add(definition.SequenceId, slot);
    }

    public SequenceRunState GetState(int sequenceId) =>
        _slotById.TryGetValue(sequenceId, out int slot) ? _instances[slot].State : SequenceRunState.Idle;

    public bool IsConsumed(int sequenceId) =>
        _slotById.TryGetValue(sequenceId, out int slot) && _instances[slot].Consumed;

    public bool TryStart(int sequenceId)
    {
        if (!_slotById.TryGetValue(sequenceId, out int slot))
            return false;
        ref var inst = ref _instances[slot];
        if (inst.State == SequenceRunState.Running)
            return false;
        if (inst.Definition.OneShot && inst.Consumed)
            return false;

        inst.State = SequenceRunState.Running;
        inst.StepIndex = 0;
        inst.WaitRemainingMicroseconds = -1;
        return true;
    }

    public bool Cancel(int sequenceId)
    {
        if (!_slotById.TryGetValue(sequenceId, out int slot))
            return false;
        ref var inst = ref _instances[slot];
        if (inst.State != SequenceRunState.Running)
            return false;
        inst.State = SequenceRunState.Cancelled;
        inst.WaitRemainingMicroseconds = 0;
        return true;
    }

    public int CancelByOwnerTag(int ownerTag)
    {
        int cancelled = 0;
        for (int i = 0; i < _instanceCount; i++)
        {
            if (_instances[i].Definition.OwnerTag == ownerTag && _instances[i].State == SequenceRunState.Running)
            {
                _instances[i].State = SequenceRunState.Cancelled;
                _instances[i].WaitRemainingMicroseconds = 0;
                cancelled++;
            }
        }
        return cancelled;
    }

    /// <summary>Enqueues a signal into the bounded FIFO queue. Returns false if the queue is full (never silently drops).</summary>
    public bool TryEmitSignal(int signalId)
    {
        if (_signalCount >= _signalQueue.Length)
            return false;
        int tail = (_signalHead + _signalCount) % _signalQueue.Length;
        _signalQueue[tail] = signalId;
        _signalCount++;
        return true;
    }

    /// <summary>
    /// Advances all running sequences by <paramref name="deltaMicroseconds"/> in deterministic registration order,
    /// enforcing the configured per-tick step budget to prevent infinite instant chains.
    /// Zero allocations on the hot path.
    /// </summary>
    public void Step(
        long deltaMicroseconds,
        Action<int>? invokeAction = null,
        Func<int, bool>? evaluateCondition = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(deltaMicroseconds);
        LastTickExecutedSteps = 0;
        LastTickHitWorkBudget = false;
        if (IsPaused)
            return;

        int executed = 0;

        // First advance active sequences by delta and immediate steps.
        for (int i = 0; i < _instanceCount; i++)
        {
            ref var inst = ref _instances[i];
            if (inst.State != SequenceRunState.Running)
                continue;

            AdvanceInstance(ref inst, deltaMicroseconds, invokeAction, evaluateCondition, ref executed);
            if (executed >= _maxStepsPerTick)
            {
                LastTickHitWorkBudget = true;
                LastTickExecutedSteps = executed;
                return;
            }
        }

        // Drain queued signals (including reentrant signals emitted by actions) up to budget.
        while (_signalCount > 0 && executed < _maxStepsPerTick)
        {
            int signal = _signalQueue[_signalHead];
            _signalHead = (_signalHead + 1) % _signalQueue.Length;
            _signalCount--;

            for (int i = 0; i < _instanceCount && executed < _maxStepsPerTick; i++)
            {
                ref var inst = ref _instances[i];
                if (inst.State != SequenceRunState.Running)
                    continue;

                var steps = inst.Definition.Steps;
                if (inst.StepIndex < steps.Length &&
                    steps[inst.StepIndex].Kind == SequenceStepKind.WaitSignal &&
                    steps[inst.StepIndex].PayloadId == signal)
                {
                    inst.StepIndex++;
                    inst.WaitRemainingMicroseconds = -1;
                    executed++;
                    AdvanceInstance(ref inst, 0, invokeAction, evaluateCondition, ref executed);
                }
            }
        }

        if (executed >= _maxStepsPerTick)
            LastTickHitWorkBudget = true;
        LastTickExecutedSteps = executed;
    }

    private void AdvanceInstance(
        ref SequenceInstance inst,
        long remainingDelta,
        Action<int>? invokeAction,
        Func<int, bool>? evaluateCondition,
        ref int executed)
    {
        var steps = inst.Definition.Steps;
        while (inst.State == SequenceRunState.Running && executed < _maxStepsPerTick)
        {
            if (inst.StepIndex >= steps.Length)
            {
                inst.State = SequenceRunState.Completed;
                if (inst.Definition.OneShot)
                    inst.Consumed = true;
                return;
            }

            var step = steps[inst.StepIndex];
            switch (step.Kind)
            {
                case SequenceStepKind.InvokeAction:
                    inst.StepIndex++;
                    executed++;
                    invokeAction?.Invoke(step.PayloadId);
                    break;

                case SequenceStepKind.EmitSignal:
                    inst.StepIndex++;
                    executed++;
                    if (!TryEmitSignal(step.PayloadId))
                        throw new InvalidOperationException($"Signal queue full while emitting signal {step.PayloadId}.");
                    break;

                case SequenceStepKind.WaitDuration:
                    if (inst.WaitRemainingMicroseconds < 0)
                        inst.WaitRemainingMicroseconds = step.DurationMicroseconds;
                    if (remainingDelta >= inst.WaitRemainingMicroseconds)
                    {
                        remainingDelta -= inst.WaitRemainingMicroseconds;
                        inst.WaitRemainingMicroseconds = -1;
                        inst.StepIndex++;
                        executed++;
                    }
                    else
                    {
                        inst.WaitRemainingMicroseconds -= remainingDelta;
                        return;
                    }
                    break;

                case SequenceStepKind.WaitCondition:
                    if (evaluateCondition is not null && evaluateCondition(step.PayloadId))
                    {
                        inst.StepIndex++;
                        executed++;
                    }
                    else
                    {
                        return;
                    }
                    break;

                case SequenceStepKind.WaitSignal:
                    return;
            }
        }

        if (inst.State == SequenceRunState.Running && inst.StepIndex >= steps.Length)
        {
            inst.State = SequenceRunState.Completed;
            if (inst.Definition.OneShot)
                inst.Consumed = true;
        }
    }

    public void WriteState(BinaryWriter writer)
    {
        writer.Write(IsPaused);
        writer.Write(_instanceCount);
        for (int i = 0; i < _instanceCount; i++)
        {
            ref var inst = ref _instances[i];
            writer.Write(inst.Definition.SequenceId);
            writer.Write((byte)inst.State);
            writer.Write(inst.StepIndex);
            writer.Write(inst.WaitRemainingMicroseconds);
            writer.Write(inst.Consumed);
        }
    }

    public void ReadState(BinaryReader reader, uint schemaVersion)
    {
        if (schemaVersion != 1)
            throw new NotSupportedException($"Unsupported sequence schema version {schemaVersion}.");
        IsPaused = reader.ReadBoolean();
        int count = reader.ReadInt32();
        for (int i = 0; i < count; i++)
        {
            int id = reader.ReadInt32();
            var state = (SequenceRunState)reader.ReadByte();
            int stepIndex = reader.ReadInt32();
            long waitRem = reader.ReadInt64();
            bool consumed = reader.ReadBoolean();
            if (_slotById.TryGetValue(id, out int slot))
            {
                _instances[slot].State = state;
                _instances[slot].StepIndex = stepIndex;
                _instances[slot].WaitRemainingMicroseconds = waitRem;
                _instances[slot].Consumed = consumed;
            }
        }
        _signalHead = 0;
        _signalCount = 0;
    }
}
