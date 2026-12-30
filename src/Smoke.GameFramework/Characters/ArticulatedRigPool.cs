using Smoke.Physics;

namespace Smoke.Characters;

/// <summary>
/// Opt-in, fixed-capacity pool of anatomy-agnostic <see cref="ArticulatedBodyRig"/> instances.
/// Parked slots own zero bodies and zero constraints in <see cref="PhysicsWorld"/>, so inactive slots do not
/// participate in broad-phase, solver, or spatial queries. Zero heap allocations during steady-state acquire/release.
/// </summary>
public sealed class ArticulatedRigPool : IDisposable
{
    private sealed class Slot(ArticulatedBodyRig rig)
    {
        public readonly ArticulatedBodyRig Rig = rig;
        public bool InUse;
        public int OwnerId;
        public ulong Sequence;
    }

    private readonly Slot[] _slots;
    private ulong _sequenceCounter;
    private bool _disposed;

    public ArticulatedRigPool(
        PhysicsWorld world,
        ArticulatedRigDefinition definition,
        int capacity,
        uint baseCollisionGroupId = 1000)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfZero(baseCollisionGroupId);

        Definition = definition;
        Capacity = capacity;
        ArticulatedBodyRig.Reserve(world, definition, capacity);

        _slots = new Slot[capacity];
        for (var i = 0; i < capacity; i++)
            _slots[i] = new Slot(new ArticulatedBodyRig(world, definition, baseCollisionGroupId + (uint)i));
    }

    public ArticulatedRigDefinition Definition { get; }
    public int Capacity { get; }

    public int ActiveCount
    {
        get
        {
            var count = 0;
            for (var i = 0; i < _slots.Length; i++)
                if (_slots[i].InUse)
                    count++;
            return count;
        }
    }

    /// <summary>
    /// Acquires and activates a rig for <paramref name="ownerId"/> directly at <paramref name="initialStates"/>.
    /// If the pool is full and <paramref name="allowEvictOldest"/> is false, returns <c>false</c> without mutating any slot.
    /// </summary>
    public bool TryAcquire(
        int ownerId,
        ReadOnlySpan<PhysicsBodyState> initialStates,
        ulong dynamicBodyMask,
        bool enableActiveDrive,
        bool allowEvictOldest,
        out ArticulatedBodyRig? rig)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var slot = FindSlotForOwner(ownerId) ?? FindFreeSlot();
        if (slot is null)
        {
            if (!allowEvictOldest)
            {
                rig = null;
                return false;
            }
            slot = FindOldestSlot();
        }

        // Activate validates the full pose before retiring an existing owner.
        try
        {
            slot.Rig.Activate(initialStates, dynamicBodyMask, enableActiveDrive);
        }
        catch
        {
            if (!slot.Rig.IsActive)
            {
                slot.InUse = false;
                slot.OwnerId = 0;
            }
            throw;
        }
        slot.InUse = true;
        slot.OwnerId = ownerId;
        slot.Sequence = ++_sequenceCounter;
        rig = slot.Rig;
        return true;
    }

    /// <summary>Attempts to retrieve the active rig currently owned by <paramref name="ownerId"/>.</summary>
    public bool TryGetRig(int ownerId, out ArticulatedBodyRig? rig)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var slot = FindSlotForOwner(ownerId);
        if (slot is not null)
        {
            rig = slot.Rig;
            return true;
        }
        rig = null;
        return false;
    }

    /// <summary>Deactivates and returns the rig owned by <paramref name="ownerId"/> to the pool.</summary>
    public bool Release(int ownerId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var slot = FindSlotForOwner(ownerId);
        if (slot is null)
            return false;

        slot.Rig.Deactivate();
        slot.InUse = false;
        slot.OwnerId = 0;
        slot.Sequence = 0;
        return true;
    }

    /// <summary>Deactivates all active rigs and returns every slot to the parked state.</summary>
    public void ReleaseAll()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        for (var i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            if (slot.InUse)
            {
                slot.Rig.Deactivate();
                slot.InUse = false;
                slot.OwnerId = 0;
                slot.Sequence = 0;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        for (var i = 0; i < _slots.Length; i++)
        {
            _slots[i].Rig.Dispose();
            _slots[i].InUse = false;
            _slots[i].OwnerId = 0;
        }
    }

    private Slot? FindSlotForOwner(int ownerId)
    {
        for (var i = 0; i < _slots.Length; i++)
            if (_slots[i].InUse && _slots[i].OwnerId == ownerId)
                return _slots[i];
        return null;
    }

    private Slot? FindFreeSlot()
    {
        for (var i = 0; i < _slots.Length; i++)
            if (!_slots[i].InUse)
                return _slots[i];
        return null;
    }

    private Slot FindOldestSlot()
    {
        var oldest = _slots[0];
        for (var i = 1; i < _slots.Length; i++)
            if (_slots[i].Sequence < oldest.Sequence)
                oldest = _slots[i];
        return oldest;
    }
}
