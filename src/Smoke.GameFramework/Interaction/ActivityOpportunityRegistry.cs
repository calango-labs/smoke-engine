using Smoke.Core;
using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Interaction;

/// <summary>Position and unit orientation of an activity slot in 3D space.</summary>
public readonly record struct ActivityPose
{
    public Vector3 Position { get; }
    public Quaternion Orientation { get; }

    public ActivityPose(Vector3 position, Quaternion orientation)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        ArgumentOutOfRangeException.ThrowIfNotFinite(orientation);
        var lengthSquared = orientation.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared < 1e-12f)
            throw new ArgumentOutOfRangeException(nameof(orientation), "Orientation must have a finite, non-negligible squared length.");

        Position = position;
        Orientation = Quaternion.Normalize(orientation);
    }

    public static ActivityPose At(Vector3 position) => new(position, Quaternion.Identity);
}

/// <summary>Generational handle identifying a registered opportunity in an <see cref="ActivityOpportunityRegistry"/>.</summary>
public readonly record struct ActivityOpportunityId
{
    internal readonly int Index;
    internal readonly uint Generation;

    internal ActivityOpportunityId(int index, uint generation)
    {
        Index = index;
        Generation = generation;
    }

    public bool IsValid => Generation != 0u;
    public static ActivityOpportunityId Invalid => default;
}

/// <summary>Generational handle identifying a single slot reservation in an <see cref="ActivityOpportunityRegistry"/>.</summary>
public readonly record struct ActivityReservationId
{
    internal readonly int OpportunityIndex;
    internal readonly int SlotIndex;
    internal readonly uint OpportunityGeneration;
    internal readonly uint ReservationGeneration;

    internal ActivityReservationId(int opportunityIndex, int slotIndex, uint opportunityGeneration, uint reservationGeneration)
    {
        OpportunityIndex = opportunityIndex;
        SlotIndex = slotIndex;
        OpportunityGeneration = opportunityGeneration;
        ReservationGeneration = reservationGeneration;
    }

    public bool IsValid => ReservationGeneration != 0u;
    public static ActivityReservationId Invalid => default;
}

/// <summary>Lifecycle state of a slot reservation.</summary>
public enum ActivityReservationState : byte
{
    /// <summary>The handle is invalid, stale, released, or its target opportunity was removed.</summary>
    None = 0,

    /// <summary>The slot is reserved by an agent that has not yet started the activity.</summary>
    Reserved = 1,

    /// <summary>The agent has started the activity at the reserved slot.</summary>
    Active = 2
}

/// <summary>
/// Snapshot of an available activity slot returned by <see cref="ActivityOpportunityRegistry"/> queries.
/// Implements <see cref="IInteractableTarget"/> so callers can evaluate candidates with <see cref="InteractionResolverBase"/>
/// or custom utility rules.
/// </summary>
public readonly record struct ActivitySlotCandidate(
    ActivityOpportunityId OpportunityId,
    int SlotIndex,
    ActivityPose Pose,
    int OwnerTag,
    float InteractionRadius,
    int InteractionPriority,
    int AvailableCapacity,
    int TotalCapacity) : IInteractableTarget
{
    public Vector3 InteractionPosition => Pose.Position;
    public bool CanInteract => AvailableCapacity > 0;
}

/// <summary>Current details of an active or pending reservation.</summary>
public readonly record struct ActivityReservationInfo(
    ActivityReservationId ReservationId,
    ActivityOpportunityId OpportunityId,
    int SlotIndex,
    int OwnerTag,
    long AgentId,
    ActivityPose Pose,
    ActivityReservationState State);

/// <summary>
/// Opt-in, single-threaded registry of limited-capacity 3D activity opportunities and generational slot reservations.
/// Keeps eligibility, utility scoring, duration, navigation, animation, and game-specific rules in the caller.
/// </summary>
public sealed class ActivityOpportunityRegistry
{
    private const int DefaultCapacity = 16;

    private struct SlotRecord
    {
        public ActivityPose Pose;
        public uint ReservationGeneration;
        public long AgentId;
        public ActivityReservationState State;
    }

    private struct OpportunityRecord
    {
        public uint Generation;
        public bool Occupied;
        public bool Enabled;
        public int OwnerTag;
        public float InteractionRadius;
        public int Priority;
        public int SlotCount;
        public int OccupiedSlotCount;
        public long ExpiresAtMicroseconds;
        public bool SingleUse;
        public SlotRecord[]? Slots;
    }

    private OpportunityRecord[] _opportunities;
    private int[] _freeIndices;
    private int _highWaterMark;
    private int _freeCount;

    public int OpportunityCount { get; private set; }
    public int TotalSlotCount { get; private set; }
    public int ReservedSlotCount { get; private set; }
    public int ActiveSlotCount { get; private set; }
    public int OccupiedSlotCount => ReservedSlotCount + ActiveSlotCount;

    public ActivityOpportunityRegistry(int initialCapacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialCapacity);
        var capacity = Math.Max(initialCapacity, 0);
        _opportunities = capacity == 0 ? [] : new OpportunityRecord[capacity];
        _freeIndices = capacity == 0 ? [] : new int[capacity];
    }

    /// <summary>Registers an opportunity with one oriented pose per slot.</summary>
    public ActivityOpportunityId RegisterOpportunity(
        ReadOnlySpan<ActivityPose> slotPoses,
        int ownerTag = 0,
        float interactionRadius = 1f,
        int priority = 0,
        bool enabled = true)
    {
        if (slotPoses.IsEmpty)
            throw new ArgumentException("An opportunity must define at least one slot.", nameof(slotPoses));
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(interactionRadius);
        for (var i = 0; i < slotPoses.Length; i++)
            ValidatePose(in slotPoses[i]);

        var index = AllocateOpportunityIndex();
        ref var record = ref _opportunities[index];
        var generation = NextGeneration(record.Generation);
        var slots = AcquireSlotArray(ref record, slotPoses.Length);

        for (var i = 0; i < slotPoses.Length; i++)
        {
            var nextSlotGen = NextGeneration(slots[i].ReservationGeneration);
            slots[i] = new SlotRecord
            {
                Pose = slotPoses[i],
                ReservationGeneration = nextSlotGen,
                AgentId = 0,
                State = ActivityReservationState.None
            };
        }

        record.Generation = generation;
        record.Occupied = true;
        record.Enabled = enabled;
        record.OwnerTag = ownerTag;
        record.InteractionRadius = interactionRadius;
        record.Priority = priority;
        record.SlotCount = slotPoses.Length;
        record.OccupiedSlotCount = 0;
        record.ExpiresAtMicroseconds = long.MaxValue;
        record.SingleUse = false;
        record.Slots = slots;

        OpportunityCount++;
        TotalSlotCount += slotPoses.Length;
        return new ActivityOpportunityId(index, generation);
    }

    /// <summary>Registers an opportunity with <paramref name="capacity"/> slots sharing <paramref name="pose"/>.</summary>
    public ActivityOpportunityId RegisterOpportunity(
        ActivityPose pose,
        int capacity = 1,
        int ownerTag = 0,
        float interactionRadius = 1f,
        int priority = 0,
        bool enabled = true)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(interactionRadius);
        ValidatePose(in pose);

        var index = AllocateOpportunityIndex();
        ref var record = ref _opportunities[index];
        var generation = NextGeneration(record.Generation);
        var slots = AcquireSlotArray(ref record, capacity);

        for (var i = 0; i < capacity; i++)
        {
            var nextSlotGen = NextGeneration(slots[i].ReservationGeneration);
            slots[i] = new SlotRecord
            {
                Pose = pose,
                ReservationGeneration = nextSlotGen,
                AgentId = 0,
                State = ActivityReservationState.None
            };
        }

        record.Generation = generation;
        record.Occupied = true;
        record.Enabled = enabled;
        record.OwnerTag = ownerTag;
        record.InteractionRadius = interactionRadius;
        record.Priority = priority;
        record.SlotCount = capacity;
        record.OccupiedSlotCount = 0;
        record.ExpiresAtMicroseconds = long.MaxValue;
        record.SingleUse = false;
        record.Slots = slots;

        OpportunityCount++;
        TotalSlotCount += capacity;
        return new ActivityOpportunityId(index, generation);
    }

    /// <summary>Removes an opportunity, releasing and invalidating all of its reservations.</summary>
    public bool RemoveOpportunity(ActivityOpportunityId opportunityId) =>
        RemoveOpportunityInternal(opportunityId, Span<ActivityReservationInfo>.Empty, out _);

    /// <summary>
    /// Removes an opportunity, releasing and invalidating all of its reservations, and writes up to
    /// <paramref name="releasedReservations"/>.Length released entries into <paramref name="releasedReservations"/>.
    /// All reservations on the opportunity are released even if the buffer is smaller than the occupied count.
    /// </summary>
    /// <returns>The number of reservations written to <paramref name="releasedReservations"/>, or -1 if the opportunity was not found.</returns>
    public int RemoveOpportunity(ActivityOpportunityId opportunityId, Span<ActivityReservationInfo> releasedReservations)
    {
        return RemoveOpportunityInternal(opportunityId, releasedReservations, out var written) ? written : -1;
    }

    /// <summary>Returns <c>true</c> if <paramref name="opportunityId"/> refers to a currently registered opportunity.</summary>
    public bool IsValid(ActivityOpportunityId opportunityId) => TryGetOpportunityIndex(opportunityId, out _);

    /// <summary>Enables or disables new reservations on an existing opportunity without cancelling current reservations.</summary>
    public bool TrySetEnabled(ActivityOpportunityId opportunityId, bool enabled)
    {
        if (!TryGetOpportunityIndex(opportunityId, out var index))
            return false;

        _opportunities[index].Enabled = enabled;
        return true;
    }

    /// <summary>
    /// Sets an explicit expiration timestamp for a temporary contextual opportunity window.
    /// Because the registry owns no implicit clock, callers using timed windows must call
    /// <see cref="PruneExpired"/> with the current <see cref="SimulationTime"/> before querying or acquiring.
    /// </summary>
    public bool TrySetExpiration(ActivityOpportunityId opportunityId, SimulationTime expiresAt)
    {
        if (!TryGetOpportunityIndex(opportunityId, out var index))
            return false;

        _opportunities[index].ExpiresAtMicroseconds = expiresAt.Microseconds;
        return true;
    }

    /// <summary>Marks an opportunity as single-use so completing a reservation automatically consumes and removes it.</summary>
    public bool TrySetSingleUse(ActivityOpportunityId opportunityId, bool singleUse)
    {
        if (!TryGetOpportunityIndex(opportunityId, out var index))
            return false;

        _opportunities[index].SingleUse = singleUse;
        return true;
    }

    /// <summary>Returns <c>true</c> if <paramref name="opportunityId"/> is invalid or has reached its expiration timestamp.</summary>
    public bool IsExpired(ActivityOpportunityId opportunityId, SimulationTime currentTime)
    {
        if (!TryGetOpportunityIndex(opportunityId, out var index))
            return true;

        return currentTime.Microseconds >= _opportunities[index].ExpiresAtMicroseconds;
    }

    /// <summary>
    /// Deterministically removes all opportunities whose expiration timestamp is at or before <paramref name="currentTime"/>,
    /// releasing any active or pending reservations and invalidating their handles.
    /// </summary>
    public int PruneExpired(SimulationTime currentTime)
    {
        if (OpportunityCount == 0)
            return 0;

        var removed = 0;
        var nowUs = currentTime.Microseconds;
        for (var i = 0; i < _highWaterMark; i++)
        {
            ref var record = ref _opportunities[i];
            if (!record.Occupied || nowUs < record.ExpiresAtMicroseconds)
                continue;

            var id = new ActivityOpportunityId(i, record.Generation);
            if (RemoveOpportunityInternal(id, Span<ActivityReservationInfo>.Empty, out _))
                removed++;
        }

        return removed;
    }

    /// <summary>Updates the position and orientation of a slot on a registered opportunity.</summary>
    public bool TryUpdateSlotPose(ActivityOpportunityId opportunityId, int slotIndex, ActivityPose pose)
    {
        ValidatePose(in pose);
        if (!TryGetOpportunityIndex(opportunityId, out var index))
            return false;

        ref var record = ref _opportunities[index];
        if ((uint)slotIndex >= (uint)record.SlotCount)
            return false;

        record.Slots![slotIndex].Pose = pose;
        return true;
    }

    /// <summary>Reads the current position and orientation of a slot on a registered opportunity.</summary>
    public bool TryGetSlotPose(ActivityOpportunityId opportunityId, int slotIndex, out ActivityPose pose)
    {
        if (TryGetOpportunityIndex(opportunityId, out var index))
        {
            ref var record = ref _opportunities[index];
            if ((uint)slotIndex < (uint)record.SlotCount)
            {
                pose = record.Slots![slotIndex].Pose;
                return true;
            }
        }

        pose = default;
        return false;
    }

    /// <summary>Reads the available and total slot capacity of a registered opportunity.</summary>
    public bool TryGetOpportunityCapacity(ActivityOpportunityId opportunityId, out int availableSlots, out int totalSlots)
    {
        if (TryGetOpportunityIndex(opportunityId, out var index))
        {
            ref var record = ref _opportunities[index];
            totalSlots = record.SlotCount;
            availableSlots = record.Enabled ? record.SlotCount - record.OccupiedSlotCount : 0;
            return true;
        }

        availableSlots = 0;
        totalSlots = 0;
        return false;
    }

    /// <summary>
    /// Writes currently available slots across all enabled opportunities into <paramref name="destination"/>
    /// in deterministic registration and slot order without allocating.
    /// </summary>
    public int QueryAvailableSlots(Span<ActivitySlotCandidate> destination)
    {
        if (destination.IsEmpty || OpportunityCount == 0)
            return 0;

        var written = 0;
        for (var i = 0; i < _highWaterMark && written < destination.Length; i++)
        {
            ref var record = ref _opportunities[i];
            if (!record.Occupied || !record.Enabled || record.OccupiedSlotCount >= record.SlotCount)
                continue;

            var opportunityId = new ActivityOpportunityId(i, record.Generation);
            var available = record.SlotCount - record.OccupiedSlotCount;
            var slots = record.Slots!;

            for (var s = 0; s < record.SlotCount && written < destination.Length; s++)
            {
                if (slots[s].State != ActivityReservationState.None)
                    continue;

                destination[written++] = new ActivitySlotCandidate(
                    opportunityId,
                    s,
                    slots[s].Pose,
                    record.OwnerTag,
                    record.InteractionRadius,
                    record.Priority,
                    available,
                    record.SlotCount);
            }
        }

        return written;
    }

    /// <summary>
    /// Writes currently available slots for a single enabled opportunity into <paramref name="destination"/>
    /// in deterministic slot order without allocating.
    /// </summary>
    public int QueryAvailableSlots(ActivityOpportunityId opportunityId, Span<ActivitySlotCandidate> destination)
    {
        if (destination.IsEmpty || !TryGetOpportunityIndex(opportunityId, out var index))
            return 0;

        ref var record = ref _opportunities[index];
        if (!record.Enabled || record.OccupiedSlotCount >= record.SlotCount)
            return 0;

        var written = 0;
        var available = record.SlotCount - record.OccupiedSlotCount;
        var slots = record.Slots!;

        for (var s = 0; s < record.SlotCount && written < destination.Length; s++)
        {
            if (slots[s].State != ActivityReservationState.None)
                continue;

            destination[written++] = new ActivitySlotCandidate(
                opportunityId,
                s,
                slots[s].Pose,
                record.OwnerTag,
                record.InteractionRadius,
                record.Priority,
                available,
                record.SlotCount);
        }

        return written;
    }

    /// <summary>
    /// Attempts to reserve an available slot on <paramref name="opportunityId"/> for <paramref name="agentId"/>.
    /// When <paramref name="preferredSlotIndex"/> is specified, only that exact slot is considered.
    /// </summary>
    public bool TryAcquire(
        ActivityOpportunityId opportunityId,
        long agentId,
        out ActivityReservationId reservationId,
        out ActivityPose pose,
        int? preferredSlotIndex = null)
    {
        if (!TryGetOpportunityIndex(opportunityId, out var index))
        {
            reservationId = default;
            pose = default;
            return false;
        }

        ref var record = ref _opportunities[index];
        if (!record.Enabled || record.OccupiedSlotCount >= record.SlotCount)
        {
            reservationId = default;
            pose = default;
            return false;
        }

        var slots = record.Slots!;
        var chosenSlot = -1;

        if (preferredSlotIndex is int preferred)
        {
            if ((uint)preferred < (uint)record.SlotCount && slots[preferred].State == ActivityReservationState.None)
                chosenSlot = preferred;
        }
        else
        {
            for (var s = 0; s < record.SlotCount; s++)
            {
                if (slots[s].State == ActivityReservationState.None)
                {
                    chosenSlot = s;
                    break;
                }
            }
        }

        if (chosenSlot < 0)
        {
            reservationId = default;
            pose = default;
            return false;
        }

        ref var slot = ref slots[chosenSlot];
        var nextGen = NextGeneration(slot.ReservationGeneration);
        slot.ReservationGeneration = nextGen;
        slot.AgentId = agentId;
        slot.State = ActivityReservationState.Reserved;

        record.OccupiedSlotCount++;
        ReservedSlotCount++;

        reservationId = new ActivityReservationId(index, chosenSlot, record.Generation, nextGen);
        pose = slot.Pose;
        return true;
    }

    /// <summary>Transitions a valid reservation from <see cref="ActivityReservationState.Reserved"/> to <see cref="ActivityReservationState.Active"/>.</summary>
    public bool TryStart(ActivityReservationId reservationId)
    {
        if (!TryGetReservationSlot(reservationId, out var oppIndex, out var slotIndex))
            return false;

        ref var slot = ref _opportunities[oppIndex].Slots![slotIndex];
        if (slot.State != ActivityReservationState.Reserved)
            return false;

        slot.State = ActivityReservationState.Active;
        ReservedSlotCount--;
        ActiveSlotCount++;
        return true;
    }

    /// <summary>Completes an <see cref="ActivityReservationState.Active"/> reservation and releases its slot.</summary>
    public bool TryComplete(ActivityReservationId reservationId)
    {
        if (!TryGetReservationSlot(reservationId, out var oppIndex, out var slotIndex))
            return false;

        ref var record = ref _opportunities[oppIndex];
        ref var slot = ref record.Slots![slotIndex];
        if (slot.State != ActivityReservationState.Active)
            return false;

        var singleUse = record.SingleUse;
        var oppId = new ActivityOpportunityId(oppIndex, record.Generation);
        ReleaseSlot(ref record, ref slot);
        if (singleUse)
            RemoveOpportunityInternal(oppId, Span<ActivityReservationInfo>.Empty, out _);
        return true;
    }

    /// <summary>Cancels a valid reservation (pending or active) and immediately releases its slot.</summary>
    public bool TryCancel(ActivityReservationId reservationId) => TryRelease(reservationId);

    /// <summary>Interrupts a valid reservation (pending or active) and guarantees its slot is released.</summary>
    public bool TryInterrupt(ActivityReservationId reservationId) => TryRelease(reservationId);

    /// <summary>Releases a <see cref="ActivityReservationState.Reserved"/> slot after a navigation or approach route failure.</summary>
    public bool TryFailRoute(ActivityReservationId reservationId)
    {
        if (!TryGetReservationSlot(reservationId, out var oppIndex, out var slotIndex))
            return false;

        ref var record = ref _opportunities[oppIndex];
        ref var slot = ref record.Slots![slotIndex];
        if (slot.State != ActivityReservationState.Reserved)
            return false;

        ReleaseSlot(ref record, ref slot);
        return true;
    }

    /// <summary>Releases a valid reservation in any occupied state and invalidates its handle.</summary>
    public bool TryRelease(ActivityReservationId reservationId)
    {
        if (!TryGetReservationSlot(reservationId, out var oppIndex, out var slotIndex))
            return false;

        ref var record = ref _opportunities[oppIndex];
        ref var slot = ref record.Slots![slotIndex];
        ReleaseSlot(ref record, ref slot);
        return true;
    }

    /// <summary>Releases all reservations (reserved or active) currently held by <paramref name="agentId"/> across all opportunities.</summary>
    public int ReleaseAllForAgent(long agentId)
    {
        if (OccupiedSlotCount == 0)
            return 0;

        var released = 0;
        for (var i = 0; i < _highWaterMark; i++)
        {
            ref var record = ref _opportunities[i];
            if (!record.Occupied || record.OccupiedSlotCount == 0)
                continue;

            var slots = record.Slots!;
            for (var s = 0; s < record.SlotCount; s++)
            {
                ref var slot = ref slots[s];
                if (slot.State != ActivityReservationState.None && slot.AgentId == agentId)
                {
                    ReleaseSlot(ref record, ref slot);
                    released++;
                }
            }
        }

        return released;
    }

    /// <summary>Returns the current lifecycle state of <paramref name="reservationId"/>, or <see cref="ActivityReservationState.None"/> if stale or invalid.</summary>
    public ActivityReservationState GetState(ActivityReservationId reservationId)
    {
        if (!TryGetReservationSlot(reservationId, out var oppIndex, out var slotIndex))
            return ActivityReservationState.None;

        return _opportunities[oppIndex].Slots![slotIndex].State;
    }

    /// <summary>Reads current metadata for a valid reservation.</summary>
    public bool TryGetReservation(ActivityReservationId reservationId, out ActivityReservationInfo info)
    {
        if (TryGetReservationSlot(reservationId, out var oppIndex, out var slotIndex))
        {
            ref var record = ref _opportunities[oppIndex];
            ref var slot = ref record.Slots![slotIndex];
            info = new ActivityReservationInfo(
                reservationId,
                new ActivityOpportunityId(oppIndex, record.Generation),
                slotIndex,
                record.OwnerTag,
                slot.AgentId,
                slot.Pose,
                slot.State);
            return true;
        }

        info = default;
        return false;
    }

    /// <summary>Removes all opportunities and invalidates all active and pending reservations.</summary>
    public void Clear()
    {
        for (var i = 0; i < _highWaterMark; i++)
        {
            ref var record = ref _opportunities[i];
            if (!record.Occupied)
                continue;

            var slots = record.Slots;
            if (slots is not null)
            {
                for (var s = 0; s < record.SlotCount; s++)
                {
                    slots[s].State = ActivityReservationState.None;
                    slots[s].AgentId = 0;
                    slots[s].ReservationGeneration = NextGeneration(slots[s].ReservationGeneration);
                }
            }

            record.Occupied = false;
            record.Enabled = false;
            record.SlotCount = 0;
            record.OccupiedSlotCount = 0;
            record.Generation = NextGeneration(record.Generation);
        }

        _freeCount = 0;
        for (var i = _highWaterMark - 1; i >= 0; i--)
            PushFreeIndex(i);

        OpportunityCount = 0;
        TotalSlotCount = 0;
        ReservedSlotCount = 0;
        ActiveSlotCount = 0;
    }

    private bool RemoveOpportunityInternal(
        ActivityOpportunityId opportunityId,
        Span<ActivityReservationInfo> releasedReservations,
        out int written)
    {
        written = 0;
        if (!TryGetOpportunityIndex(opportunityId, out var index))
            return false;

        ref var record = ref _opportunities[index];
        var slots = record.Slots!;

        for (var s = 0; s < record.SlotCount; s++)
        {
            ref var slot = ref slots[s];
            if (slot.State != ActivityReservationState.None)
            {
                if (written < releasedReservations.Length)
                {
                    releasedReservations[written++] = new ActivityReservationInfo(
                        new ActivityReservationId(index, s, record.Generation, slot.ReservationGeneration),
                        opportunityId,
                        s,
                        record.OwnerTag,
                        slot.AgentId,
                        slot.Pose,
                        slot.State);
                }

                ReleaseSlot(ref record, ref slot);
            }
            else
            {
                slot.ReservationGeneration = NextGeneration(slot.ReservationGeneration);
            }
        }

        TotalSlotCount -= record.SlotCount;
        OpportunityCount--;

        record.Occupied = false;
        record.Enabled = false;
        record.SlotCount = 0;
        record.OccupiedSlotCount = 0;
        record.Generation = NextGeneration(record.Generation);

        PushFreeIndex(index);
        return true;
    }

    private void ReleaseSlot(ref OpportunityRecord record, ref SlotRecord slot)
    {
        if (slot.State == ActivityReservationState.Reserved)
            ReservedSlotCount--;
        else if (slot.State == ActivityReservationState.Active)
            ActiveSlotCount--;

        slot.State = ActivityReservationState.None;
        slot.AgentId = 0;
        slot.ReservationGeneration = NextGeneration(slot.ReservationGeneration);
        record.OccupiedSlotCount--;
    }

    private bool TryGetOpportunityIndex(ActivityOpportunityId opportunityId, out int index)
    {
        index = opportunityId.Index;
        if (opportunityId.Generation == 0u || (uint)index >= (uint)_highWaterMark)
            return false;

        ref var record = ref _opportunities[index];
        return record.Occupied && record.Generation == opportunityId.Generation;
    }

    private bool TryGetReservationSlot(ActivityReservationId reservationId, out int opportunityIndex, out int slotIndex)
    {
        opportunityIndex = reservationId.OpportunityIndex;
        slotIndex = reservationId.SlotIndex;

        if (reservationId.ReservationGeneration == 0u ||
            reservationId.OpportunityGeneration == 0u ||
            (uint)opportunityIndex >= (uint)_highWaterMark)
        {
            return false;
        }

        ref var record = ref _opportunities[opportunityIndex];
        if (!record.Occupied ||
            record.Generation != reservationId.OpportunityGeneration ||
            (uint)slotIndex >= (uint)record.SlotCount)
        {
            return false;
        }

        ref var slot = ref record.Slots![slotIndex];
        return slot.State != ActivityReservationState.None &&
               slot.ReservationGeneration == reservationId.ReservationGeneration;
    }

    private int AllocateOpportunityIndex()
    {
        if (_freeCount > 0)
            return _freeIndices[--_freeCount];

        if (_highWaterMark == _opportunities.Length)
        {
            var newCapacity = _opportunities.Length == 0 ? DefaultCapacity : _opportunities.Length * 2;
            Array.Resize(ref _opportunities, newCapacity);
        }

        return _highWaterMark++;
    }

    private void PushFreeIndex(int index)
    {
        if (_freeCount == _freeIndices.Length)
        {
            var newCapacity = _freeIndices.Length == 0 ? DefaultCapacity : _freeIndices.Length * 2;
            Array.Resize(ref _freeIndices, newCapacity);
        }

        _freeIndices[_freeCount++] = index;
    }

    private static SlotRecord[] AcquireSlotArray(ref OpportunityRecord record, int requiredLength)
    {
        if (record.Slots is { } existing && existing.Length >= requiredLength)
            return existing;

        var next = new SlotRecord[requiredLength];
        if (record.Slots is { } previous)
        {
            var copyCount = Math.Min(previous.Length, requiredLength);
            for (var i = 0; i < copyCount; i++)
                next[i].ReservationGeneration = previous[i].ReservationGeneration;
        }

        return next;
    }

    private static uint NextGeneration(uint current) => current == uint.MaxValue ? 1u : current + 1u;

    private static void ValidatePose(in ActivityPose pose)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(pose.Position);
        ArgumentOutOfRangeException.ThrowIfNotFinite(pose.Orientation);
        if (pose.Orientation.LengthSquared() < 1e-12f)
            throw new ArgumentOutOfRangeException(nameof(pose), "ActivityPose orientation quaternion must be non-zero.");
    }
}
