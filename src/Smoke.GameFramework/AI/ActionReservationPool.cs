using Smoke.Core;

namespace Smoke.AI;

/// <summary>Generational handle identifying an active action reservation in an <see cref="ActionReservationPool"/>.</summary>
public readonly record struct ActionReservationHandle(
    int TargetSlot,
    int ReservationSlot,
    uint TargetGeneration,
    uint ReservationGeneration)
{
    public bool IsValid => TargetSlot >= 0 && ReservationSlot >= 0 && TargetGeneration != 0u && ReservationGeneration != 0u;
    public static ActionReservationHandle Invalid => new(-1, -1, 0u, 0u);
}

/// <summary>
/// Opt-in, fixed-capacity, allocation-free (after construction) coordinator for limited-concurrency
/// agent actions against targets. Enforces per-target capacity, unique-agent-per-target reservations,
/// deterministic <see cref="SimulationTime"/> expiration, generational handle validation, and bounded memory
/// without encoding attack selection, priority classes, or game-specific combat rules.
/// </summary>
public sealed class ActionReservationPool
{
    private struct ReservationSlot
    {
        public bool Occupied;
        public long AgentId;
        public long ExpiresAtMicroseconds;
        public uint Generation;
    }

    private struct TargetRecord
    {
        public bool Occupied;
        public long TargetId;
        public int Capacity;
        public uint Generation;
        public ReservationSlot[] Slots;
    }

    private readonly TargetRecord[] _targets;
    private readonly int _maxReservationsPerTarget;

    public ActionReservationPool(int maxTargets = 16, int maxReservationsPerTarget = 8)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTargets);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxReservationsPerTarget);

        _maxReservationsPerTarget = maxReservationsPerTarget;
        _targets = new TargetRecord[maxTargets];
        for (var i = 0; i < maxTargets; i++)
        {
            _targets[i] = new TargetRecord
            {
                Slots = new ReservationSlot[maxReservationsPerTarget]
            };
        }
    }

    public int MaxTargets => _targets.Length;
    public int MaxReservationsPerTarget => _maxReservationsPerTarget;

    /// <summary>Registers a target with an explicit concurrent action capacity (0 is allowed and admits no reservations).</summary>
    public bool RegisterTarget(long targetId, int capacity)
    {
        if (targetId == 0)
            throw new ArgumentException("TargetId must be non-zero.", nameof(targetId));
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(capacity, _maxReservationsPerTarget);

        var freeIndex = -1;
        for (var i = 0; i < _targets.Length; i++)
        {
            if (_targets[i].Occupied)
            {
                if (_targets[i].TargetId == targetId)
                    return false;
            }
            else if (freeIndex < 0)
            {
                freeIndex = i;
            }
        }

        if (freeIndex < 0)
            return false;

        ref var record = ref _targets[freeIndex];
        record.Occupied = true;
        record.TargetId = targetId;
        record.Capacity = capacity;
        record.Generation = NextGeneration(record.Generation);
        for (var s = 0; s < _maxReservationsPerTarget; s++)
        {
            record.Slots[s].Occupied = false;
            record.Slots[s].AgentId = 0;
            record.Slots[s].ExpiresAtMicroseconds = 0;
            record.Slots[s].Generation = NextGeneration(record.Slots[s].Generation);
        }

        return true;
    }

    /// <summary>Unregisters a target and invalidates all active reservations against it.</summary>
    public bool UnregisterTarget(long targetId)
    {
        var idx = FindTargetIndex(targetId);
        if (idx < 0)
            return false;

        ref var record = ref _targets[idx];
        record.Occupied = false;
        record.TargetId = 0;
        record.Capacity = 0;
        record.Generation = NextGeneration(record.Generation);
        for (var s = 0; s < _maxReservationsPerTarget; s++)
        {
            record.Slots[s].Occupied = false;
            record.Slots[s].AgentId = 0;
            record.Slots[s].ExpiresAtMicroseconds = 0;
            record.Slots[s].Generation = NextGeneration(record.Slots[s].Generation);
        }
        return true;
    }

    /// <summary>Updates the concurrent capacity of a registered target without cancelling existing reservations.</summary>
    public bool SetTargetCapacity(long targetId, int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(capacity, _maxReservationsPerTarget);

        var idx = FindTargetIndex(targetId);
        if (idx < 0)
            return false;

        _targets[idx].Capacity = capacity;
        return true;
    }

    /// <summary>
    /// Attempts to acquire an expiring reservation on <paramref name="targetId"/> for <paramref name="agentId"/>.
    /// Rejects duplicate reservations by the same agent on the same target and automatically reclaims expired slots.
    /// </summary>
    public bool TryAcquire(
        long targetId,
        long agentId,
        SimulationTime now,
        long durationMicroseconds,
        out ActionReservationHandle handle)
    {
        handle = ActionReservationHandle.Invalid;
        if (agentId == 0 || durationMicroseconds <= 0 || now.Microseconds > long.MaxValue - durationMicroseconds)
            return false;

        var idx = FindTargetIndex(targetId);
        if (idx < 0)
            return false;

        ref var record = ref _targets[idx];
        PruneTargetExpired(ref record, now.Microseconds);

        if (record.Capacity <= 0)
            return false;

        var activeCount = 0;
        var freeSlot = -1;
        for (var s = 0; s < _maxReservationsPerTarget; s++)
        {
            ref readonly var slot = ref record.Slots[s];
            if (slot.Occupied)
            {
                if (slot.AgentId == agentId)
                    return false; // Same agent cannot occupy multiple reservations on the same target.
                activeCount++;
            }
            else if (freeSlot < 0)
            {
                freeSlot = s;
            }
        }

        if (activeCount >= record.Capacity || freeSlot < 0)
            return false;

        ref var chosen = ref record.Slots[freeSlot];
        var gen = NextGeneration(chosen.Generation);
        chosen.Occupied = true;
        chosen.AgentId = agentId;
        chosen.ExpiresAtMicroseconds = checked(now.Microseconds + durationMicroseconds);
        chosen.Generation = gen;

        handle = new ActionReservationHandle(idx, freeSlot, record.Generation, gen);
        return true;
    }

    /// <summary>Renews an active, non-expired reservation for an additional <paramref name="durationMicroseconds"/> from <paramref name="now"/>.</summary>
    public bool TryRenew(ActionReservationHandle handle, SimulationTime now, long durationMicroseconds)
    {
        if (durationMicroseconds <= 0 || now.Microseconds > long.MaxValue - durationMicroseconds || !TryResolveSlot(handle, out var tIdx, out var sIdx))
            return false;

        ref var slot = ref _targets[tIdx].Slots[sIdx];
        if (now.Microseconds >= slot.ExpiresAtMicroseconds)
        {
            ReleaseSlot(ref slot);
            return false;
        }

        slot.ExpiresAtMicroseconds = checked(now.Microseconds + durationMicroseconds);
        return true;
    }

    /// <summary>Releases a live reservation and invalidates its handle. Repeated or stale releases return <c>false</c>.</summary>
    public bool TryRelease(ActionReservationHandle handle)
    {
        if (!TryResolveSlot(handle, out var tIdx, out var sIdx))
            return false;

        ReleaseSlot(ref _targets[tIdx].Slots[sIdx]);
        return true;
    }

    /// <summary>Returns <c>true</c> if <paramref name="handle"/> refers to a live, non-expired reservation at <paramref name="now"/>.</summary>
    public bool IsActive(ActionReservationHandle handle, SimulationTime now)
    {
        if (!TryResolveSlot(handle, out var tIdx, out var sIdx))
            return false;

        return now.Microseconds < _targets[tIdx].Slots[sIdx].ExpiresAtMicroseconds;
    }

    /// <summary>Releases all reservations currently held by <paramref name="agentId"/> across all registered targets.</summary>
    public int RemoveAgent(long agentId)
    {
        if (agentId == 0)
            return 0;

        var removed = 0;
        for (var i = 0; i < _targets.Length; i++)
        {
            if (!_targets[i].Occupied)
                continue;

            var slots = _targets[i].Slots;
            for (var s = 0; s < _maxReservationsPerTarget; s++)
            {
                if (slots[s].Occupied && slots[s].AgentId == agentId)
                {
                    ReleaseSlot(ref slots[s]);
                    removed++;
                }
            }
        }

        return removed;
    }

    /// <summary>Deterministically prunes all reservations expired at or before <paramref name="now"/>.</summary>
    public int PruneExpired(SimulationTime now)
    {
        var removed = 0;
        for (var i = 0; i < _targets.Length; i++)
        {
            if (_targets[i].Occupied)
                removed += PruneTargetExpired(ref _targets[i], now.Microseconds);
        }
        return removed;
    }

    /// <summary>Returns the number of non-expired active reservations on <paramref name="targetId"/> at <paramref name="now"/>.</summary>
    public int GetActiveCount(long targetId, SimulationTime now)
    {
        var idx = FindTargetIndex(targetId);
        if (idx < 0)
            return 0;

        var count = 0;
        var slots = _targets[idx].Slots;
        for (var s = 0; s < _maxReservationsPerTarget; s++)
        {
            if (slots[s].Occupied && now.Microseconds < slots[s].ExpiresAtMicroseconds)
                count++;
        }
        return count;
    }

    /// <summary>Clears all targets and invalidates all outstanding handles.</summary>
    public void Clear()
    {
        for (var i = 0; i < _targets.Length; i++)
        {
            if (_targets[i].Occupied)
                UnregisterTarget(_targets[i].TargetId);
        }
    }

    private int FindTargetIndex(long targetId)
    {
        for (var i = 0; i < _targets.Length; i++)
        {
            if (_targets[i].Occupied && _targets[i].TargetId == targetId)
                return i;
        }
        return -1;
    }

    private bool TryResolveSlot(ActionReservationHandle handle, out int targetIdx, out int slotIdx)
    {
        targetIdx = handle.TargetSlot;
        slotIdx = handle.ReservationSlot;
        if (!handle.IsValid || (uint)targetIdx >= (uint)_targets.Length || (uint)slotIdx >= (uint)_maxReservationsPerTarget)
            return false;

        ref readonly var record = ref _targets[targetIdx];
        if (!record.Occupied || record.Generation != handle.TargetGeneration)
            return false;

        ref readonly var slot = ref record.Slots[slotIdx];
        return slot.Occupied && slot.Generation == handle.ReservationGeneration;
    }

    private int PruneTargetExpired(ref TargetRecord record, long nowMicroseconds)
    {
        var removed = 0;
        for (var s = 0; s < _maxReservationsPerTarget; s++)
        {
            if (record.Slots[s].Occupied && nowMicroseconds >= record.Slots[s].ExpiresAtMicroseconds)
            {
                ReleaseSlot(ref record.Slots[s]);
                removed++;
            }
        }
        return removed;
    }

    private static void ReleaseSlot(ref ReservationSlot slot)
    {
        slot.Occupied = false;
        slot.AgentId = 0;
        slot.ExpiresAtMicroseconds = 0;
        slot.Generation = NextGeneration(slot.Generation);
    }

    private static uint NextGeneration(uint current) => current == uint.MaxValue ? 1u : current + 1u;
}
