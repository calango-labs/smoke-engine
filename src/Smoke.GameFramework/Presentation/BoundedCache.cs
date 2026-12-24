namespace Smoke.Presentation;

/// <summary>Fixed-capacity, least-recently-used storage for a small set of presentation resources.</summary>
/// <remarks>The owner supplies a removal callback for renderer-thread retirement. Keys and values are never boxed.</remarks>
public sealed class BoundedCache<TKey, TValue> where TKey : struct, IEquatable<TKey>
{
    private struct Entry
    {
        public TKey Key;
        public TValue Value;
    }

    private readonly Entry[] _entries;
    private readonly Action<TValue>? _onRemoved;
    private int _count;

    public BoundedCache(int capacity, Action<TValue>? onRemoved = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _entries = new Entry[capacity];
        _onRemoved = onRemoved;
    }

    public bool TryGet(TKey key, out TValue value)
    {
        var index = Find(key);
        if (index < 0)
        {
            value = default!;
            return false;
        }

        var entry = _entries[index];
        MoveToMostRecent(index, entry);
        value = entry.Value;
        return true;
    }

    public void Set(TKey key, TValue value)
    {
        var index = Find(key);
        if (index < 0 && _count < _entries.Length)
        {
            _entries[_count++] = new Entry { Key = key, Value = value };
            return;
        }

        index = Math.Max(0, index);
        var removed = _entries[index].Value;
        MoveToMostRecent(index, new Entry { Key = key, Value = value });
        _onRemoved?.Invoke(removed);
    }

    public void Clear()
    {
        while (_count > 0)
        {
            var value = _entries[--_count].Value;
            _entries[_count] = default;
            _onRemoved?.Invoke(value);
        }
    }

    private int Find(TKey key)
    {
        for (var i = _count - 1; i >= 0; i--)
        {
            if (_entries[i].Key.Equals(key))
                return i;
        }

        return -1;
    }

    private void MoveToMostRecent(int index, Entry entry)
    {
        _entries.AsSpan(index + 1, _count - index - 1).CopyTo(_entries.AsSpan(index));
        _entries[_count - 1] = entry;
    }
}
