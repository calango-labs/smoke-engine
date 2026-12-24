namespace Smoke.World;

/// <summary>Generational handle identifying a live slot in a <see cref="GenerationalSlotPool"/>.</summary>
public readonly record struct SlotHandle(int Index, uint Generation)
{
    public static SlotHandle Invalid => new(-1, 0u);
    public bool IsValid => Index >= 0 && Generation != 0u;
}

/// <summary>
/// Fixed-capacity, zero-allocation generational slot pool with dense active-index iteration.
/// Decouples logical entity/agent handles from dense SoA storage indices without requiring a full ECS.
/// </summary>
public sealed class GenerationalSlotPool
{
    private readonly uint[] _generations;
    private readonly bool[] _alive;
    private readonly int[] _freeStack;
    private readonly int[] _denseSlots;
    private readonly int[] _sparseToDense;
    private int _freeTop;
    private int _activeCount;

    public GenerationalSlotPool(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        Capacity = capacity;
        _generations = new uint[capacity];
        _alive = new bool[capacity];
        _freeStack = new int[capacity];
        _denseSlots = new int[capacity];
        _sparseToDense = new int[capacity];
        Reset();
    }

    public int Capacity { get; }
    public int ActiveCount => _activeCount;
    public int AvailableCount => _freeTop;

    /// <summary>Dense span of currently allocated slot indices for cache-friendly iteration.</summary>
    public ReadOnlySpan<int> ActiveSlots => _denseSlots.AsSpan(0, _activeCount);

    public bool IsAlive(SlotHandle handle) =>
        (uint)handle.Index < (uint)Capacity &&
        _alive[handle.Index] &&
        _generations[handle.Index] == handle.Generation;

    public bool TryAllocate(out SlotHandle handle)
    {
        if (_freeTop == 0)
        {
            handle = SlotHandle.Invalid;
            return false;
        }

        var slot = _freeStack[--_freeTop];
        var generation = _generations[slot];
        if (generation == 0u)
            generation = 1u;
        _generations[slot] = generation;
        _alive[slot] = true;

        var denseIndex = _activeCount++;
        _denseSlots[denseIndex] = slot;
        _sparseToDense[slot] = denseIndex;

        handle = new SlotHandle(slot, generation);
        return true;
    }

    public bool Release(SlotHandle handle)
    {
        if (!IsAlive(handle))
            return false;

        var slot = handle.Index;
        _alive[slot] = false;
        var nextGen = _generations[slot] + 1u;
        _generations[slot] = nextGen == 0u ? 1u : nextGen;

        // Swap-remove from dense array in O(1).
        var denseIndex = _sparseToDense[slot];
        var lastDenseIndex = --_activeCount;
        if (denseIndex != lastDenseIndex)
        {
            var movedSlot = _denseSlots[lastDenseIndex];
            _denseSlots[denseIndex] = movedSlot;
            _sparseToDense[movedSlot] = denseIndex;
        }
        _sparseToDense[slot] = -1;
        _freeStack[_freeTop++] = slot;
        return true;
    }

    public void Reset()
    {
        Array.Clear(_alive);
        for (var i = 0; i < Capacity; i++)
        {
            if (_generations[i] == 0u)
                _generations[i] = 1u;
            else
                _generations[i] = _generations[i] == uint.MaxValue ? 1u : _generations[i] + 1u;
            _freeStack[i] = Capacity - 1 - i;
            _sparseToDense[i] = -1;
        }
        _freeTop = Capacity;
        _activeCount = 0;
    }
}
