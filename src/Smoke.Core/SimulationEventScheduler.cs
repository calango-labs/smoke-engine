using System.Globalization;
using System.Runtime.CompilerServices;

namespace Smoke.Core;

/// <summary>Stable identifier of a scheduled simulation event, preserved across snapshot and restore.</summary>
public readonly struct SimulationEventId : IEquatable<SimulationEventId>, IComparable<SimulationEventId>
{
    public static SimulationEventId None => default;

    public SimulationEventId(ulong value)
    {
        Value = value;
    }

    public ulong Value { get; }
    public bool IsValid => Value != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(SimulationEventId left, SimulationEventId right) => left.Value == right.Value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(SimulationEventId left, SimulationEventId right) => left.Value != right.Value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator <(SimulationEventId left, SimulationEventId right) => left.Value < right.Value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator <=(SimulationEventId left, SimulationEventId right) => left.Value <= right.Value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator >(SimulationEventId left, SimulationEventId right) => left.Value > right.Value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator >=(SimulationEventId left, SimulationEventId right) => left.Value >= right.Value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int CompareTo(SimulationEventId other) => Value.CompareTo(other.Value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(SimulationEventId other) => Value == other.Value;

    public override bool Equals(object? obj) => obj is SimulationEventId other && Equals(other);

    public override int GetHashCode() => Value.GetHashCode();

    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Controls how a recurring event handles multiple occurrences that became due before processing.</summary>
public enum SimulationEventBacklogPolicy : byte
{
    /// <summary>Dispatch every overdue occurrence in chronological order (subject to per-step limits).</summary>
    FireAll = 0,

    /// <summary>Collapse all overdue occurrences into a single dispatch carrying the total occurrence count, preserving phase.</summary>
    Coalesce = 1,

    /// <summary>Drop earlier missed occurrences and dispatch only the latest overdue occurrence, preserving phase.</summary>
    SkipToLatest = 2,

    /// <summary>Dispatch once and schedule the next occurrence at <c>now + interval</c> instead of preserving the original phase.</summary>
    RescheduleFromNow = 3,
}

/// <summary>Delegate-free description of a pending event suitable for inspection and persistence.</summary>
public readonly record struct ScheduledSimulationEvent<TPayload>(
    SimulationEventId Id,
    SimulationTime DueAt,
    SimulationTime Interval,
    SimulationEventBacklogPolicy BacklogPolicy,
    TPayload Payload)
{
    public bool IsRecurring => Interval.Microseconds > 0;
}

/// <summary>Due event dispatched by <see cref="SimulationEventScheduler{TPayload}"/>.</summary>
public readonly record struct SimulationEvent<TPayload>(
    SimulationEventId Id,
    SimulationTime ScheduledAt,
    SimulationTime DispatchedAt,
    SimulationTime Interval,
    long OccurrenceCount,
    long SkippedCount,
    TPayload Payload)
{
    public bool IsRecurring => Interval.Microseconds > 0;
    public SimulationTime Delay => DispatchedAt - ScheduledAt;
}

/// <summary>Summary returned by <see cref="SimulationEventScheduler{TPayload}.ProcessDue(SimulationTime, Action{SimulationEvent{TPayload}}, int)"/>.</summary>
public readonly record struct SimulationEventProcessResult(
    int ProcessedCount,
    bool LimitReached,
    bool HasMoreDue);

/// <summary>Delegate-free snapshot of a <see cref="SimulationEventScheduler{TPayload}"/> in canonical <c>(DueAt, Id)</c> order.</summary>
public readonly struct SimulationEventSchedulerSnapshot<TPayload>
{
    private readonly ScheduledSimulationEvent<TPayload>[] _pendingEvents;

    public SimulationEventSchedulerSnapshot(ulong nextEventId, ScheduledSimulationEvent<TPayload>[] pendingEvents)
    {
        ArgumentOutOfRangeException.ThrowIfZero(nextEventId);
        ArgumentNullException.ThrowIfNull(pendingEvents);
        NextEventId = nextEventId;
        _pendingEvents = pendingEvents;
    }

    public ulong NextEventId { get; }
    public ReadOnlySpan<ScheduledSimulationEvent<TPayload>> PendingEvents => _pendingEvents;
    public int PendingCount => _pendingEvents.Length;
}

/// <summary>
/// Deterministic, allocation-free (once warmed) event scheduler operating on <see cref="SimulationTime"/>.
/// Ties at the same deadline are broken stably by ascending <see cref="SimulationEventId"/>.
/// Stores caller-defined data payloads without delegates so pending deadlines and IDs can be restored directly.
/// </summary>
public sealed class SimulationEventScheduler<TPayload>
{
    private const int DefaultInitialCapacity = 16;

    private Entry[] _entries;
    private int[] _heap;
    private int[] _freeSlots;
    private readonly Dictionary<ulong, int> _idToSlot;
    private int _entryCount;
    private int _heapCount;
    private int _freeCount;
    private ulong _nextEventId = 1;

    public SimulationEventScheduler(int initialCapacity = DefaultInitialCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialCapacity);
        var capacity = initialCapacity == 0 ? 0 : Math.Max(4, initialCapacity);
        _entries = capacity == 0 ? [] : new Entry[capacity];
        _heap = capacity == 0 ? [] : new int[capacity];
        _freeSlots = capacity == 0 ? [] : new int[capacity];
        _idToSlot = new Dictionary<ulong, int>(capacity);
    }

    public int PendingCount => _heapCount;
    public ulong NextEventId => _nextEventId;

    /// <summary>Schedules a one-shot event at an explicit timeline deadline.</summary>
    public SimulationEventId ScheduleOnce(SimulationTime dueAt, TPayload payload)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(dueAt.Microseconds, nameof(dueAt));
        return ScheduleCore(dueAt, SimulationTime.Zero, SimulationEventBacklogPolicy.FireAll, payload);
    }

    /// <summary>Schedules a one-shot event at <paramref name="currentTime"/> + <paramref name="delay"/>.</summary>
    public SimulationEventId ScheduleAfter(SimulationTime currentTime, SimulationTime delay, TPayload payload)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(currentTime.Microseconds, nameof(currentTime));
        ArgumentOutOfRangeException.ThrowIfNegative(delay.Microseconds, nameof(delay));
        return ScheduleCore(currentTime + delay, SimulationTime.Zero, SimulationEventBacklogPolicy.FireAll, payload);
    }

    /// <summary>Schedules a recurring event starting at <paramref name="firstDueAt"/> with a strictly positive <paramref name="interval"/>.</summary>
    public SimulationEventId ScheduleRecurring(
        SimulationTime firstDueAt,
        SimulationTime interval,
        TPayload payload,
        SimulationEventBacklogPolicy backlogPolicy = SimulationEventBacklogPolicy.FireAll)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(firstDueAt.Microseconds, nameof(firstDueAt));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(interval.Microseconds, nameof(interval));
        ValidateBacklogPolicy(backlogPolicy);
        return ScheduleCore(firstDueAt, interval, backlogPolicy, payload);
    }

    /// <summary>Schedules a recurring event starting at <paramref name="currentTime"/> + <paramref name="initialDelay"/>.</summary>
    public SimulationEventId ScheduleRecurringAfter(
        SimulationTime currentTime,
        SimulationTime initialDelay,
        SimulationTime interval,
        TPayload payload,
        SimulationEventBacklogPolicy backlogPolicy = SimulationEventBacklogPolicy.FireAll)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(currentTime.Microseconds, nameof(currentTime));
        ArgumentOutOfRangeException.ThrowIfNegative(initialDelay.Microseconds, nameof(initialDelay));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(interval.Microseconds, nameof(interval));
        ValidateBacklogPolicy(backlogPolicy);
        return ScheduleCore(currentTime + initialDelay, interval, backlogPolicy, payload);
    }

    /// <summary>Cancels a pending event by ID in O(log n). Safe to call during event processing.</summary>
    public bool Cancel(SimulationEventId id)
    {
        if (!id.IsValid || !_idToSlot.Remove(id.Value, out var slot))
            return false;

        ref var entry = ref _entries[slot];
        RemoveHeapAt(entry.HeapIndex);
        ReleaseSlot(slot);
        return true;
    }

    /// <summary>Removes all pending events while retaining allocated buffers and monotonic ID sequence.</summary>
    public void Clear()
    {
        if (_heapCount == 0 && _entryCount == 0)
            return;

        if (RuntimeHelpers.IsReferenceOrContainsReferences<TPayload>())
            Array.Clear(_entries, 0, _entryCount);

        _idToSlot.Clear();
        _heapCount = 0;
        _entryCount = 0;
        _freeCount = 0;
    }

    public bool Contains(SimulationEventId id) => id.IsValid && _idToSlot.ContainsKey(id.Value);

    public bool TryGetPending(SimulationEventId id, out ScheduledSimulationEvent<TPayload> pendingEvent)
    {
        if (id.IsValid && _idToSlot.TryGetValue(id.Value, out var slot))
        {
            ref readonly var entry = ref _entries[slot];
            pendingEvent = ToScheduledEvent(in entry);
            return true;
        }

        pendingEvent = default;
        return false;
    }

    public bool TryPeekNextDueTime(out SimulationTime dueAt)
    {
        if (_heapCount == 0)
        {
            dueAt = default;
            return false;
        }

        dueAt = SimulationTime.FromMicroseconds(_entries[_heap[0]].DueAtMicroseconds);
        return true;
    }

    public bool HasDueEvents(SimulationTime now)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(now.Microseconds, nameof(now));
        return _heapCount > 0 && _entries[_heap[0]].DueAtMicroseconds <= now.Microseconds;
    }

    /// <summary>
    /// Dequeues the earliest due event at or before <paramref name="now"/> in canonical <c>(DueAt, Id)</c> order.
    /// Recurring events are rescheduled before returning so callers can cancel them immediately while handling the event.
    /// </summary>
    public bool TryDequeueDue(SimulationTime now, out SimulationEvent<TPayload> dueEvent)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(now.Microseconds, nameof(now));
        if (_heapCount == 0)
        {
            dueEvent = default;
            return false;
        }

        var rootSlot = _heap[0];
        ref var entry = ref _entries[rootSlot];
        if (entry.DueAtMicroseconds > now.Microseconds)
        {
            dueEvent = default;
            return false;
        }

        var id = new SimulationEventId(entry.Id);
        var scheduledAt = SimulationTime.FromMicroseconds(entry.DueAtMicroseconds);
        var interval = SimulationTime.FromMicroseconds(entry.IntervalMicroseconds);
        var payload = entry.Payload;

        if (entry.IntervalMicroseconds == 0)
        {
            _idToSlot.Remove(entry.Id);
            RemoveHeapAt(0);
            ReleaseSlot(rootSlot);

            dueEvent = new SimulationEvent<TPayload>(
                Id: id,
                ScheduledAt: scheduledAt,
                DispatchedAt: now,
                Interval: SimulationTime.Zero,
                OccurrenceCount: 1,
                SkippedCount: 0,
                Payload: payload);
            return true;
        }

        var elapsed = now.Microseconds - entry.DueAtMicroseconds;
        var extraOccurrences = elapsed / entry.IntervalMicroseconds;
        long occurrenceCount;
        long skippedCount;
        long reportedScheduledAt;
        long nextDueAt;

        switch (entry.BacklogPolicy)
        {
            case SimulationEventBacklogPolicy.FireAll:
                occurrenceCount = 1;
                skippedCount = 0;
                reportedScheduledAt = entry.DueAtMicroseconds;
                nextDueAt = checked(entry.DueAtMicroseconds + entry.IntervalMicroseconds);
                break;

            case SimulationEventBacklogPolicy.Coalesce:
                occurrenceCount = checked(extraOccurrences + 1);
                skippedCount = 0;
                reportedScheduledAt = entry.DueAtMicroseconds;
                nextDueAt = checked(entry.DueAtMicroseconds + occurrenceCount * entry.IntervalMicroseconds);
                break;

            case SimulationEventBacklogPolicy.SkipToLatest:
                occurrenceCount = 1;
                skippedCount = extraOccurrences;
                reportedScheduledAt = checked(entry.DueAtMicroseconds + extraOccurrences * entry.IntervalMicroseconds);
                nextDueAt = checked(reportedScheduledAt + entry.IntervalMicroseconds);
                break;

            case SimulationEventBacklogPolicy.RescheduleFromNow:
                occurrenceCount = 1;
                skippedCount = extraOccurrences;
                reportedScheduledAt = entry.DueAtMicroseconds;
                nextDueAt = checked(now.Microseconds + entry.IntervalMicroseconds);
                break;

            default:
                throw new InvalidOperationException($"Unsupported backlog policy '{entry.BacklogPolicy}'.");
        }

        entry.DueAtMicroseconds = nextDueAt;
        SiftDown(0);

        dueEvent = new SimulationEvent<TPayload>(
            Id: id,
            ScheduledAt: SimulationTime.FromMicroseconds(reportedScheduledAt),
            DispatchedAt: now,
            Interval: interval,
            OccurrenceCount: occurrenceCount,
            SkippedCount: skippedCount,
            Payload: payload);
        return true;
    }

    /// <summary>Processes up to <paramref name="maxEvents"/> due events at or before <paramref name="now"/>.</summary>
    public SimulationEventProcessResult ProcessDue(
        SimulationTime now,
        Action<SimulationEvent<TPayload>> handler,
        int maxEvents = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentOutOfRangeException.ThrowIfNegative(now.Microseconds, nameof(now));
        ArgumentOutOfRangeException.ThrowIfNegative(maxEvents);

        var processed = 0;
        while (processed < maxEvents && TryDequeueDue(now, out var dueEvent))
        {
            processed++;
            handler(dueEvent);
        }

        var hasMoreDue = HasDueEvents(now);
        return new SimulationEventProcessResult(
            ProcessedCount: processed,
            LimitReached: hasMoreDue && processed == maxEvents,
            HasMoreDue: hasMoreDue);
    }

    /// <summary>
    /// Processes up to <paramref name="maxEvents"/> due events without closure allocations when used with a static handler.
    /// </summary>
    public SimulationEventProcessResult ProcessDue<TState>(
        SimulationTime now,
        TState state,
        Action<TState, SimulationEvent<TPayload>> handler,
        int maxEvents = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentOutOfRangeException.ThrowIfNegative(now.Microseconds, nameof(now));
        ArgumentOutOfRangeException.ThrowIfNegative(maxEvents);

        var processed = 0;
        while (processed < maxEvents && TryDequeueDue(now, out var dueEvent))
        {
            processed++;
            handler(state, dueEvent);
        }

        var hasMoreDue = HasDueEvents(now);
        return new SimulationEventProcessResult(
            ProcessedCount: processed,
            LimitReached: hasMoreDue && processed == maxEvents,
            HasMoreDue: hasMoreDue);
    }

    /// <summary>Captures a delegate-free snapshot of pending events sorted in canonical <c>(DueAt, Id)</c> order.</summary>
    public SimulationEventSchedulerSnapshot<TPayload> CaptureSnapshot()
    {
        if (_heapCount == 0)
            return new SimulationEventSchedulerSnapshot<TPayload>(_nextEventId, []);

        var items = new ScheduledSimulationEvent<TPayload>[_heapCount];
        for (var i = 0; i < _heapCount; i++)
            items[i] = ToScheduledEvent(in _entries[_heap[i]]);

        Array.Sort(items, static (a, b) => CompareCanonical(a, b));
        return new SimulationEventSchedulerSnapshot<TPayload>(_nextEventId, items);
    }

    /// <summary>
    /// Copies pending events in canonical <c>(DueAt, Id)</c> order into a caller-owned list without allocating new list storage once sized.
    /// </summary>
    public void CopyPendingEvents(List<ScheduledSimulationEvent<TPayload>> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        destination.Clear();
        if (_heapCount == 0)
            return;

        if (destination.Capacity < _heapCount)
            destination.Capacity = _heapCount;

        for (var i = 0; i < _heapCount; i++)
            destination.Add(ToScheduledEvent(in _entries[_heap[i]]));

        destination.Sort(static (a, b) => CompareCanonical(a, b));
    }

    /// <summary>Atomically restores scheduler state from a previously captured snapshot.</summary>
    public void Restore(in SimulationEventSchedulerSnapshot<TPayload> snapshot) =>
        Restore(snapshot.NextEventId, snapshot.PendingEvents);

    /// <summary>
    /// Atomically validates and restores scheduler state from delegate-free pending event records,
    /// preserving exact deadlines, identifiers, and next-ID monotonicity.
    /// </summary>
    public void Restore(ulong nextEventId, ReadOnlySpan<ScheduledSimulationEvent<TPayload>> pendingEvents)
    {
        ArgumentOutOfRangeException.ThrowIfZero(nextEventId);

        ulong maxId = 0;
        HashSet<ulong>? seenIds = pendingEvents.Length > 1 ? new HashSet<ulong>(pendingEvents.Length) : null;
        for (var i = 0; i < pendingEvents.Length; i++)
        {
            ref readonly var item = ref pendingEvents[i];
            if (!item.Id.IsValid)
                throw new ArgumentException($"Pending event at index {i} has an invalid ID.", nameof(pendingEvents));
            if (item.DueAt.Microseconds < 0)
                throw new ArgumentOutOfRangeException(nameof(pendingEvents), $"Pending event {item.Id} has a negative deadline.");
            if (item.Interval.Microseconds < 0)
                throw new ArgumentOutOfRangeException(nameof(pendingEvents), $"Pending event {item.Id} has a negative interval.");
            ValidateBacklogPolicy(item.BacklogPolicy);

            if (seenIds is not null && !seenIds.Add(item.Id.Value))
                throw new ArgumentException($"Duplicate pending event ID '{item.Id}' in restore data.", nameof(pendingEvents));

            if (item.Id.Value > maxId)
                maxId = item.Id.Value;
        }

        if (nextEventId <= maxId)
        {
            throw new ArgumentOutOfRangeException(
                nameof(nextEventId),
                nextEventId,
                $"Next event ID must be greater than the largest restored event ID ({maxId}).");
        }

        Clear();
        EnsureCapacityFor(pendingEvents.Length);

        for (var i = 0; i < pendingEvents.Length; i++)
        {
            ref readonly var item = ref pendingEvents[i];
            InsertRestored(in item);
        }

        _nextEventId = nextEventId;
    }

    private SimulationEventId ScheduleCore(
        SimulationTime dueAt,
        SimulationTime interval,
        SimulationEventBacklogPolicy backlogPolicy,
        TPayload payload)
    {
        var id = _nextEventId;
        _nextEventId = checked(_nextEventId + 1);

        var slot = AcquireSlot();
        var heapIndex = _heapCount++;
        EnsureHeapCapacity(_heapCount);

        _entries[slot] = new Entry
        {
            Id = id,
            DueAtMicroseconds = dueAt.Microseconds,
            IntervalMicroseconds = interval.Microseconds,
            BacklogPolicy = backlogPolicy,
            Payload = payload,
            HeapIndex = heapIndex,
        };
        _heap[heapIndex] = slot;
        _idToSlot.Add(id, slot);
        SiftUp(heapIndex);

        return new SimulationEventId(id);
    }

    private void InsertRestored(in ScheduledSimulationEvent<TPayload> item)
    {
        var slot = AcquireSlot();
        var heapIndex = _heapCount++;
        EnsureHeapCapacity(_heapCount);

        _entries[slot] = new Entry
        {
            Id = item.Id.Value,
            DueAtMicroseconds = item.DueAt.Microseconds,
            IntervalMicroseconds = item.Interval.Microseconds,
            BacklogPolicy = item.BacklogPolicy,
            Payload = item.Payload,
            HeapIndex = heapIndex,
        };
        _heap[heapIndex] = slot;
        _idToSlot.Add(item.Id.Value, slot);
        SiftUp(heapIndex);
    }

    private int AcquireSlot()
    {
        if (_freeCount > 0)
            return _freeSlots[--_freeCount];

        if (_entryCount == _entries.Length)
        {
            var newLength = _entries.Length == 0 ? 4 : _entries.Length * 2;
            Array.Resize(ref _entries, newLength);
            Array.Resize(ref _freeSlots, newLength);
        }

        return _entryCount++;
    }

    private void ReleaseSlot(int slot)
    {
        ref var entry = ref _entries[slot];
        entry.HeapIndex = -1;
        if (RuntimeHelpers.IsReferenceOrContainsReferences<TPayload>())
            entry.Payload = default!;

        _freeSlots[_freeCount++] = slot;
    }

    private void EnsureCapacityFor(int count)
    {
        if (count <= _entries.Length)
            return;

        var newLength = Math.Max(4, _entries.Length);
        while (newLength < count)
            newLength *= 2;

        Array.Resize(ref _entries, newLength);
        Array.Resize(ref _freeSlots, newLength);
        if (_heap.Length < newLength)
            Array.Resize(ref _heap, newLength);
        _idToSlot.EnsureCapacity(count);
    }

    private void EnsureHeapCapacity(int required)
    {
        if (required <= _heap.Length)
            return;

        var newLength = _heap.Length == 0 ? 4 : _heap.Length * 2;
        while (newLength < required)
            newLength *= 2;
        Array.Resize(ref _heap, newLength);
    }

    private void RemoveHeapAt(int heapIndex)
    {
        var lastIndex = --_heapCount;
        if (heapIndex == lastIndex)
            return;

        var movedSlot = _heap[lastIndex];
        _heap[heapIndex] = movedSlot;
        _entries[movedSlot].HeapIndex = heapIndex;

        if (heapIndex > 0 && IsHigherPriority(movedSlot, _heap[(heapIndex - 1) >> 1]))
            SiftUp(heapIndex);
        else
            SiftDown(heapIndex);
    }

    private void SiftUp(int index)
    {
        var slot = _heap[index];
        while (index > 0)
        {
            var parentIndex = (index - 1) >> 1;
            var parentSlot = _heap[parentIndex];
            if (!IsHigherPriority(slot, parentSlot))
                break;

            _heap[index] = parentSlot;
            _entries[parentSlot].HeapIndex = index;
            index = parentIndex;
        }

        _heap[index] = slot;
        _entries[slot].HeapIndex = index;
    }

    private void SiftDown(int index)
    {
        var slot = _heap[index];
        var half = _heapCount >> 1;
        while (index < half)
        {
            var childIndex = (index << 1) + 1;
            var childSlot = _heap[childIndex];
            var rightIndex = childIndex + 1;
            if (rightIndex < _heapCount)
            {
                var rightSlot = _heap[rightIndex];
                if (IsHigherPriority(rightSlot, childSlot))
                {
                    childIndex = rightIndex;
                    childSlot = rightSlot;
                }
            }

            if (!IsHigherPriority(childSlot, slot))
                break;

            _heap[index] = childSlot;
            _entries[childSlot].HeapIndex = index;
            index = childIndex;
        }

        _heap[index] = slot;
        _entries[slot].HeapIndex = index;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsHigherPriority(int slotA, int slotB)
    {
        ref readonly var a = ref _entries[slotA];
        ref readonly var b = ref _entries[slotB];
        return a.DueAtMicroseconds < b.DueAtMicroseconds
            || (a.DueAtMicroseconds == b.DueAtMicroseconds && a.Id < b.Id);
    }

    private static int CompareCanonical(
        in ScheduledSimulationEvent<TPayload> a,
        in ScheduledSimulationEvent<TPayload> b)
    {
        var dueComparison = a.DueAt.Microseconds.CompareTo(b.DueAt.Microseconds);
        return dueComparison != 0 ? dueComparison : a.Id.Value.CompareTo(b.Id.Value);
    }

    private static ScheduledSimulationEvent<TPayload> ToScheduledEvent(in Entry entry) =>
        new(
            new SimulationEventId(entry.Id),
            SimulationTime.FromMicroseconds(entry.DueAtMicroseconds),
            SimulationTime.FromMicroseconds(entry.IntervalMicroseconds),
            entry.BacklogPolicy,
            entry.Payload);

    private static void ValidateBacklogPolicy(SimulationEventBacklogPolicy backlogPolicy)
    {
        if ((uint)backlogPolicy > (uint)SimulationEventBacklogPolicy.RescheduleFromNow)
            throw new ArgumentOutOfRangeException(nameof(backlogPolicy), backlogPolicy, "Unsupported backlog policy.");
    }

    private struct Entry
    {
        public ulong Id;
        public long DueAtMicroseconds;
        public long IntervalMicroseconds;
        public SimulationEventBacklogPolicy BacklogPolicy;
        public TPayload Payload;
        public int HeapIndex;
    }
}
