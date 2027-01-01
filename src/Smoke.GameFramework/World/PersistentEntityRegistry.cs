using Smoke.Core;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Smoke.World;

/// <summary>
/// Durable logical identity for an entity that survives scene detachment, region unload/reload,
/// region transfer, and slot reuse. Independent of visual, physics, streaming, and save formats.
/// </summary>
public readonly record struct PersistentEntityId(ulong Value) : IComparable<PersistentEntityId>
{
    /// <summary>
    /// High bit reserved for deterministic keys derived via <see cref="FromStableKey"/> so they
    /// never collide with sequential runtime IDs in <c>[1, 2^63 - 1]</c>.
    /// </summary>
    internal const ulong AuthoredKeyBit = 1UL << 63;

    public static PersistentEntityId Invalid => default;

    public bool IsValid => Value != 0UL;

    /// <summary>
    /// Computes a deterministic, platform-independent 64-bit <see cref="PersistentEntityId"/> from
    /// an authored stable key (for example, a cooked semantic ID). Always returns a valid non-zero ID
    /// in the authored key space.
    /// </summary>
    public static PersistentEntityId FromStableKey(ReadOnlySpan<char> stableKey)
    {
        if (stableKey.IsEmpty || stableKey.IsWhiteSpace())
            throw new ArgumentException("Stable key must not be empty or whitespace.", nameof(stableKey));

        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;

        var hash = offsetBasis;
        for (var i = 0; i < stableKey.Length; i++)
        {
            var codeUnit = (ushort)stableKey[i];
            hash ^= (byte)codeUnit;
            hash *= prime;
            hash ^= (byte)(codeUnit >> 8);
            hash *= prime;
        }

        return new PersistentEntityId(hash | AuthoredKeyBit);
    }

    public int CompareTo(PersistentEntityId other) => Value.CompareTo(other.Value);

    public override string ToString() => IsValid
        ? string.Create(CultureInfo.InvariantCulture, $"Entity#{Value:X16}")
        : "Entity#Invalid";
}

/// <summary>Resolution outcome for a <see cref="PersistentEntityId"/> lookup.</summary>
public enum EntityResolutionStatus : byte
{
    /// <summary>The supplied ID is <see cref="PersistentEntityId.Invalid"/>.</summary>
    Invalid = 0,

    /// <summary>The ID is valid and has not been permanently removed, but is not currently loaded.</summary>
    NotLoaded = 1,

    /// <summary>The ID maps to a live logical record with a valid temporary <see cref="SlotHandle"/>.</summary>
    Alive = 2,

    /// <summary>The ID was permanently removed (tombstoned) and must not be treated as unloaded.</summary>
    PermanentlyRemoved = 3
}

/// <summary>Outcome of attempting to register a <see cref="PersistentEntityId"/>.</summary>
public enum EntityRegistrationStatus : byte
{
    Registered = 0,
    InvalidId = 1,
    PermanentlyRemoved = 2,
    DuplicateInSameRegion = 3,
    DuplicateInOtherRegion = 4,
    CapacityExceeded = 5
}

/// <summary>Outcome of attempting to transfer a logical entity to another region.</summary>
public enum EntityTransferStatus : byte
{
    Transferred = 0,
    InvalidId = 1,
    NotLoaded = 2,
    PermanentlyRemoved = 3,
    AlreadyInRegion = 4
}

/// <summary>
/// Live logical record associating a durable <see cref="PersistentEntityId"/> with its temporary
/// generational <see cref="SlotHandle"/> and owning region metadata, without any scene dependency.
/// </summary>
public readonly record struct LogicalEntityRecord<TRegionKey>(
    PersistentEntityId Id,
    SlotHandle Handle,
    TRegionKey OriginRegion,
    TRegionKey CurrentRegion,
    uint TransferCount)
    where TRegionKey : notnull;

/// <summary>
/// Explicit opt-in registry separating durable <see cref="PersistentEntityId"/> identities from
/// temporary <see cref="SlotHandle"/> handles backed by <see cref="GenerationalSlotPool"/>.
/// Distinguishes unloaded references from permanent removals, enforces duplicate-ID rejection,
/// preserves handles across region transfers, and invalidates stale handles on slot reuse.
/// Owned by a single simulation thread (not thread-safe for concurrent mutations).
/// </summary>
public sealed class PersistentEntityRegistry<TRegionKey>
    where TRegionKey : notnull
{
    private const int MaxRecycledRegionLists = 64;

    private readonly GenerationalSlotPool _pool;
    private readonly LogicalEntityRecord<TRegionKey>[] _records;
    private readonly int[] _regionSlotPositions;
    private readonly Dictionary<PersistentEntityId, SlotHandle> _idToHandle;
    private readonly HashSet<PersistentEntityId> _tombstones;
    private readonly IEqualityComparer<TRegionKey> _regionComparer;
    private readonly Dictionary<TRegionKey, List<int>> _regions;
    private readonly Stack<List<int>> _recycledRegionLists = new();
    private ulong _nextSequentialId;

    public PersistentEntityRegistry(
        int capacity,
        IEqualityComparer<TRegionKey>? regionComparer = null,
        ulong initialNextId = 1UL)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        if (initialNextId == 0UL || initialNextId >= PersistentEntityId.AuthoredKeyBit)
            throw new ArgumentOutOfRangeException(
                nameof(initialNextId),
                "Initial sequential ID must be in [1, 2^63 - 1].");

        _pool = new GenerationalSlotPool(capacity);
        _records = new LogicalEntityRecord<TRegionKey>[capacity];
        _regionSlotPositions = new int[capacity];
        Array.Fill(_regionSlotPositions, -1);

        _idToHandle = new Dictionary<PersistentEntityId, SlotHandle>(capacity);
        _tombstones = [];
        _regionComparer = regionComparer ?? EqualityComparer<TRegionKey>.Default;
        _regions = new Dictionary<TRegionKey, List<int>>(_regionComparer);
        _nextSequentialId = initialNextId;
    }

    public int Capacity => _pool.Capacity;
    public int ActiveCount => _pool.ActiveCount;
    public int AvailableCount => _pool.AvailableCount;
    public int PermanentlyRemovedCount => _tombstones.Count;
    public int RegionCount => _regions.Count;
    public ulong NextSequentialId => _nextSequentialId;
    internal IEqualityComparer<TRegionKey> RegionComparer => _regionComparer;

    /// <summary>Dense span of currently allocated slot indices for zero-allocation iteration.</summary>
    public ReadOnlySpan<int> ActiveSlots => _pool.ActiveSlots;

    /// <summary>
    /// Allocates a fresh sequential <see cref="PersistentEntityId"/> that is neither currently active
    /// nor permanently removed, staying strictly below the authored stable-key range.
    /// </summary>
    public PersistentEntityId AllocateId()
    {
        while (_nextSequentialId < PersistentEntityId.AuthoredKeyBit)
        {
            var candidate = new PersistentEntityId(_nextSequentialId++);
            if (!_idToHandle.ContainsKey(candidate) && !_tombstones.Contains(candidate))
                return candidate;
        }

        throw new InvalidOperationException("Sequential PersistentEntityId space exhausted.");
    }

    /// <summary>
    /// Advances the sequential ID cursor so future <see cref="AllocateId"/> calls never reuse
    /// IDs below <paramref name="minimumNextValue"/>.
    /// </summary>
    public void AdvanceNextId(ulong minimumNextValue)
    {
        if (minimumNextValue == 0UL || minimumNextValue >= PersistentEntityId.AuthoredKeyBit)
            throw new ArgumentOutOfRangeException(
                nameof(minimumNextValue),
                "Sequential ID cursor must be in [1, 2^63 - 1].");

        if (minimumNextValue > _nextSequentialId)
            _nextSequentialId = minimumNextValue;
    }

    /// <summary>
    /// Registers a durable <paramref name="id"/> in <paramref name="region"/> and allocates a temporary
    /// <see cref="SlotHandle"/>. Rejects invalid IDs, permanently removed IDs, duplicate IDs, and
    /// exhausted capacity without mutating existing records.
    /// </summary>
    public EntityRegistrationStatus TryRegister(
        PersistentEntityId id,
        TRegionKey region,
        out SlotHandle handle) =>
        TryRegister(id, region, region, transferCount: 0u, out handle);

    /// <summary>
    /// Registers a durable <paramref name="id"/> with explicit <paramref name="originRegion"/>,
    /// <paramref name="currentRegion"/>, and <paramref name="transferCount"/> (for example, when
    /// restoring a previously transferred entity).
    /// </summary>
    public EntityRegistrationStatus TryRegister(
        PersistentEntityId id,
        TRegionKey originRegion,
        TRegionKey currentRegion,
        uint transferCount,
        out SlotHandle handle)
    {
        ThrowIfNullRegion(originRegion);
        ThrowIfNullRegion(currentRegion);

        if (!id.IsValid)
        {
            handle = SlotHandle.Invalid;
            return EntityRegistrationStatus.InvalidId;
        }

        if (_tombstones.Contains(id))
        {
            handle = SlotHandle.Invalid;
            return EntityRegistrationStatus.PermanentlyRemoved;
        }

        if (_idToHandle.TryGetValue(id, out var existingHandle))
        {
            var existingRegion = _records[existingHandle.Index].CurrentRegion;
            handle = SlotHandle.Invalid;
            return _regionComparer.Equals(existingRegion, currentRegion)
                ? EntityRegistrationStatus.DuplicateInSameRegion
                : EntityRegistrationStatus.DuplicateInOtherRegion;
        }

        if (!_pool.TryAllocate(out handle))
            return EntityRegistrationStatus.CapacityExceeded;

        _records[handle.Index] = new LogicalEntityRecord<TRegionKey>(
            id,
            handle,
            originRegion,
            currentRegion,
            transferCount);
        _idToHandle.Add(id, handle);
        AddSlotToRegion(currentRegion, handle.Index);
        return EntityRegistrationStatus.Registered;
    }

    /// <summary>
    /// Resolves <paramref name="id"/> without requiring any scene object, distinguishing
    /// <see cref="EntityResolutionStatus.NotLoaded"/> from <see cref="EntityResolutionStatus.PermanentlyRemoved"/>.
    /// </summary>
    public EntityResolutionStatus Resolve(PersistentEntityId id, out LogicalEntityRecord<TRegionKey> record)
    {
        if (!id.IsValid)
        {
            record = default;
            return EntityResolutionStatus.Invalid;
        }

        if (_idToHandle.TryGetValue(id, out var handle))
        {
            record = _records[handle.Index];
            return EntityResolutionStatus.Alive;
        }

        if (_tombstones.Contains(id))
        {
            record = default;
            return EntityResolutionStatus.PermanentlyRemoved;
        }

        record = default;
        return EntityResolutionStatus.NotLoaded;
    }

    public EntityResolutionStatus Resolve(PersistentEntityId id) => Resolve(id, out _);

    public bool IsAlive(SlotHandle handle) => _pool.IsAlive(handle);

    public bool IsAlive(PersistentEntityId id) => id.IsValid && _idToHandle.ContainsKey(id);

    public bool IsPermanentlyRemoved(PersistentEntityId id) => id.IsValid && _tombstones.Contains(id);

    public bool TryGetHandle(PersistentEntityId id, out SlotHandle handle)
    {
        if (id.IsValid && _idToHandle.TryGetValue(id, out handle))
            return true;

        handle = SlotHandle.Invalid;
        return false;
    }

    public bool TryGetRecord(SlotHandle handle, out LogicalEntityRecord<TRegionKey> record)
    {
        if (_pool.IsAlive(handle))
        {
            record = _records[handle.Index];
            return true;
        }

        record = default;
        return false;
    }

    public bool TryGetId(SlotHandle handle, out PersistentEntityId id)
    {
        if (_pool.IsAlive(handle))
        {
            id = _records[handle.Index].Id;
            return true;
        }

        id = PersistentEntityId.Invalid;
        return false;
    }

    public bool TryGetRecordBySlotIndex(int slotIndex, out LogicalEntityRecord<TRegionKey> record)
    {
        if ((uint)slotIndex < (uint)_records.Length)
        {
            var candidate = _records[slotIndex];
            if (_pool.IsAlive(candidate.Handle))
            {
                record = candidate;
                return true;
            }
        }

        record = default;
        return false;
    }

    /// <summary>
    /// Transfers a live logical entity to <paramref name="destinationRegion"/> while preserving both
    /// its <see cref="PersistentEntityId"/> and its temporary <see cref="SlotHandle"/>.
    /// </summary>
    public EntityTransferStatus TryTransfer(PersistentEntityId id, TRegionKey destinationRegion)
    {
        ThrowIfNullRegion(destinationRegion);

        if (!id.IsValid)
            return EntityTransferStatus.InvalidId;

        if (_tombstones.Contains(id))
            return EntityTransferStatus.PermanentlyRemoved;

        if (!_idToHandle.TryGetValue(id, out var handle))
            return EntityTransferStatus.NotLoaded;

        return TransferLiveSlot(handle.Index, destinationRegion);
    }

    /// <summary>
    /// Transfers a live logical entity identified by <paramref name="handle"/> to
    /// <paramref name="destinationRegion"/> while preserving both its ID and handle.
    /// </summary>
    public EntityTransferStatus TryTransfer(SlotHandle handle, TRegionKey destinationRegion)
    {
        ThrowIfNullRegion(destinationRegion);

        if (!_pool.IsAlive(handle))
            return EntityTransferStatus.NotLoaded;

        return TransferLiveSlot(handle.Index, destinationRegion);
    }

    /// <summary>
    /// Unloads a live entity from the active pool without permanently removing it.
    /// Its <see cref="SlotHandle"/> is invalidated and the slot may be reused with a higher generation;
    /// subsequent lookups of <paramref name="id"/> return <see cref="EntityResolutionStatus.NotLoaded"/>
    /// and the ID may be registered again later.
    /// </summary>
    public bool Unload(PersistentEntityId id)
    {
        if (!id.IsValid || !_idToHandle.TryGetValue(id, out var handle))
            return false;

        ReleaseLiveSlot(handle);
        return true;
    }

    /// <summary>Unloads a live entity by its temporary <see cref="SlotHandle"/> without tombstoning its ID.</summary>
    public bool Unload(SlotHandle handle)
    {
        if (!_pool.IsAlive(handle))
            return false;

        ReleaseLiveSlot(handle);
        return true;
    }

    /// <summary>
    /// Unloads all live entities currently owned by <paramref name="region"/> without tombstoning them.
    /// Returns the number of entities unloaded.
    /// </summary>
    public int UnloadRegion(TRegionKey region)
    {
        ThrowIfNullRegion(region);

        if (!_regions.TryGetValue(region, out var slots) || slots.Count == 0)
            return 0;

        var unloaded = 0;
        for (var i = slots.Count - 1; i >= 0; i--)
        {
            var slotIndex = slots[i];
            var handle = _records[slotIndex].Handle;
            ReleaseLiveSlot(handle);
            unloaded++;
        }

        return unloaded;
    }

    /// <summary>
    /// Permanently removes <paramref name="id"/>, releasing its active slot if loaded and recording a
    /// tombstone so subsequent lookups return <see cref="EntityResolutionStatus.PermanentlyRemoved"/>
    /// and future registration attempts are rejected. Works for both loaded and unloaded valid IDs.
    /// Returns <see langword="true"/> if the ID transitioned to permanently removed; <see langword="false"/>
    /// if the ID is invalid or was already permanently removed.
    /// </summary>
    public bool RemovePermanently(PersistentEntityId id)
    {
        if (!id.IsValid)
            return false;

        if (_idToHandle.TryGetValue(id, out var handle))
        {
            ReleaseLiveSlot(handle);
            _tombstones.Add(id);
            return true;
        }

        return _tombstones.Add(id);
    }

    /// <summary>Permanently removes a live entity by its temporary <see cref="SlotHandle"/>.</summary>
    public bool RemovePermanently(SlotHandle handle)
    {
        if (!_pool.IsAlive(handle))
            return false;

        var id = _records[handle.Index].Id;
        ReleaseLiveSlot(handle);
        _tombstones.Add(id);
        return true;
    }

    public int GetRegionEntityCount(TRegionKey region)
    {
        ThrowIfNullRegion(region);
        return _regions.TryGetValue(region, out var slots) ? slots.Count : 0;
    }

    /// <summary>Copies the live <see cref="PersistentEntityId"/> values owned by <paramref name="region"/> into <paramref name="destination"/>.</summary>
    public int CopyRegionEntities(TRegionKey region, Span<PersistentEntityId> destination)
    {
        ThrowIfNullRegion(region);

        if (!_regions.TryGetValue(region, out var slots) || slots.Count == 0)
            return 0;

        if (destination.Length < slots.Count)
            throw new ArgumentException("Destination span is too small for the region's entities.", nameof(destination));

        for (var i = 0; i < slots.Count; i++)
            destination[i] = _records[slots[i]].Id;

        return slots.Count;
    }

    /// <summary>Copies all permanently removed (tombstoned) IDs into <paramref name="destination"/>.</summary>
    public int CopyPermanentlyRemovedIds(Span<PersistentEntityId> destination)
    {
        if (_tombstones.Count == 0)
            return 0;

        if (destination.Length < _tombstones.Count)
            throw new ArgumentException("Destination span is too small for the permanently removed IDs.", nameof(destination));

        var index = 0;
        foreach (var id in _tombstones)
            destination[index++] = id;

        return index;
    }

    /// <summary>
    /// Clears all active records, region indices, and tombstones while advancing slot generations so
    /// all previously issued <see cref="SlotHandle"/> values remain invalid.
    /// </summary>
    public void Clear()
    {
        _pool.Reset();
        Array.Clear(_records);
        Array.Fill(_regionSlotPositions, -1);
        _idToHandle.Clear();
        _tombstones.Clear();

        foreach (var list in _regions.Values)
            RecycleRegionList(list);
        _regions.Clear();
    }

    private EntityTransferStatus TransferLiveSlot(int slotIndex, TRegionKey destinationRegion)
    {
        ref var record = ref _records[slotIndex];
        if (_regionComparer.Equals(record.CurrentRegion, destinationRegion))
            return EntityTransferStatus.AlreadyInRegion;

        var nextTransferCount = checked(record.TransferCount + 1u);
        RemoveSlotFromRegion(record.CurrentRegion, slotIndex);
        AddSlotToRegion(destinationRegion, slotIndex);
        record = record with
        {
            CurrentRegion = destinationRegion,
            TransferCount = nextTransferCount
        };
        return EntityTransferStatus.Transferred;
    }

    private void ReleaseLiveSlot(SlotHandle handle)
    {
        var slotIndex = handle.Index;
        var record = _records[slotIndex];
        _idToHandle.Remove(record.Id);
        RemoveSlotFromRegion(record.CurrentRegion, slotIndex);
        _records[slotIndex] = default;
        _pool.Release(handle);
    }

    private void AddSlotToRegion(TRegionKey region, int slotIndex)
    {
        if (!_regions.TryGetValue(region, out var slots))
        {
            slots = _recycledRegionLists.Count > 0 ? _recycledRegionLists.Pop() : [];
            _regions.Add(region, slots);
        }

        _regionSlotPositions[slotIndex] = slots.Count;
        slots.Add(slotIndex);
    }

    private void RemoveSlotFromRegion(TRegionKey region, int slotIndex)
    {
        var slots = _regions[region];
        var position = _regionSlotPositions[slotIndex];
        var lastPosition = slots.Count - 1;

        if (position != lastPosition)
        {
            var movedSlot = slots[lastPosition];
            slots[position] = movedSlot;
            _regionSlotPositions[movedSlot] = position;
        }

        slots.RemoveAt(lastPosition);
        _regionSlotPositions[slotIndex] = -1;

        if (slots.Count == 0)
        {
            _regions.Remove(region);
            RecycleRegionList(slots);
        }
    }

    private void RecycleRegionList(List<int> list)
    {
        list.Clear();
        if (_recycledRegionLists.Count < MaxRecycledRegionLists)
            _recycledRegionLists.Push(list);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ThrowIfNullRegion(TRegionKey region, [CallerArgumentExpression(nameof(region))] string? paramName = null)
    {
        if (region is null)
            throw new ArgumentNullException(paramName);
    }
}
