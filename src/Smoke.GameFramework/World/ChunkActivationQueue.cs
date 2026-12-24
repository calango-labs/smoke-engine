namespace Smoke.World;

/// <summary>Tracks pending grid activations and yields the nearest one, breaking ties in row order.</summary>
public sealed class ChunkActivationQueue
{
    private readonly (int Next, int End)[] _pending;
    private readonly int _width;

    public ChunkActivationQueue(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        _width = width;
        _pending = new (int, int)[checked(width * height)];
    }

    public int Count { get; private set; }

    public void Enqueue(int index) => Enqueue(index, 1);

    /// <summary>Queue a fixed number of items. Repeated requests preserve progress until removal or completion.</summary>
    public void Enqueue(int index, int itemCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(itemCount);
        if (_pending[index].End != 0)
            return;
        _pending[index] = (0, itemCount);
        Count++;
    }

    public void Remove(int index)
    {
        if (_pending[index].End == 0)
            return;
        _pending[index] = default;
        Count--;
    }

    public bool TryTakeNearest(GridChunkCoord focus, out int index) =>
        TryTakeNearest(focus, int.MaxValue, out index, out _, out _);

    /// <summary>Take a bounded slice. An unfinished chunk competes again at the next focus.</summary>
    public bool TryTakeNearest(GridChunkCoord focus, int budget, out int index, out int start, out int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budget);
        start = count = 0;
        index = -1;
        if (Count == 0)
            return false;

        var nearest = int.MaxValue;
        for (var i = 0; i < _pending.Length; i++)
        {
            if (_pending[i].End == 0)
                continue;
            var x = i % _width - focus.X;
            var z = i / _width - focus.Z;
            var distance = x * x + z * z;
            if (distance < nearest)
            {
                nearest = distance;
                index = i;
            }
        }

        ref var items = ref _pending[index];
        start = items.Next;
        count = Math.Min(budget, items.End - start);
        items.Next += count;
        if (items.Next == items.End)
            Remove(index);
        return true;
    }

    public void Clear()
    {
        Array.Clear(_pending);
        Count = 0;
    }
}
