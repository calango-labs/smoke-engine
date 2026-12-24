using Smoke.Extensions;
using System.Numerics;

namespace Smoke.AI;

/// <summary>
/// Fixed-capacity, zero-allocation, Native AOT-safe typed blackboard keyed by integer IDs (e.g. enum values cast to <see cref="int"/>).
/// </summary>
public sealed class TypedBlackboard
{
    private enum ValueKind : byte
    {
        Float = 1,
        Int = 2,
        Bool = 3,
        Vector3 = 4
    }

    private struct Entry
    {
        public int Key;
        public ValueKind Kind;
        public float X;
        public float Y;
        public float Z;
        public int IntValue;
    }

    private readonly Entry[] _entries;
    private int _count;

    /// <summary>Creates a blackboard with pre-allocated storage for <paramref name="capacity"/> entries.</summary>
    public TypedBlackboard(int capacity = 32)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(capacity, 0);
        _entries = new Entry[capacity];
    }

    /// <summary>Number of entries currently stored.</summary>
    public int Count => _count;

    /// <summary>Maximum number of entries this blackboard can hold without allocating.</summary>
    public int Capacity => _entries.Length;

    /// <summary>Removes all entries without allocating.</summary>
    public void Clear() => _count = 0;

    /// <summary>Returns <c>true</c> if any value is stored for <paramref name="key"/>.</summary>
    public bool Contains(int key) => FindIndex(key) >= 0;

    /// <summary>Removes the entry for <paramref name="key"/> if present.</summary>
    public bool Remove(int key)
    {
        var index = FindIndex(key);
        if (index < 0)
            return false;

        _count--;
        if (index < _count)
            _entries[index] = _entries[_count];
        return true;
    }

    public bool TrySetFloat(int key, float value)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(value);
        return TryUpsert(new Entry { Key = key, Kind = ValueKind.Float, X = value });
    }

    public void SetFloat(int key, float value)
    {
        if (!TrySetFloat(key, value))
            throw new InvalidOperationException($"Blackboard capacity ({Capacity}) exceeded.");
    }

    public bool TryGetFloat(int key, out float value)
    {
        var index = FindIndex(key);
        if (index >= 0 && _entries[index].Kind == ValueKind.Float)
        {
            value = _entries[index].X;
            return true;
        }
        value = 0f;
        return false;
    }

    public bool TrySetInt(int key, int value) =>
        TryUpsert(new Entry { Key = key, Kind = ValueKind.Int, IntValue = value });

    public void SetInt(int key, int value)
    {
        if (!TrySetInt(key, value))
            throw new InvalidOperationException($"Blackboard capacity ({Capacity}) exceeded.");
    }

    public bool TryGetInt(int key, out int value)
    {
        var index = FindIndex(key);
        if (index >= 0 && _entries[index].Kind == ValueKind.Int)
        {
            value = _entries[index].IntValue;
            return true;
        }
        value = 0;
        return false;
    }

    public bool TrySetBool(int key, bool value) =>
        TryUpsert(new Entry { Key = key, Kind = ValueKind.Bool, IntValue = value ? 1 : 0 });

    public void SetBool(int key, bool value)
    {
        if (!TrySetBool(key, value))
            throw new InvalidOperationException($"Blackboard capacity ({Capacity}) exceeded.");
    }

    public bool TryGetBool(int key, out bool value)
    {
        var index = FindIndex(key);
        if (index >= 0 && _entries[index].Kind == ValueKind.Bool)
        {
            value = _entries[index].IntValue != 0;
            return true;
        }
        value = false;
        return false;
    }

    public bool TrySetVector3(int key, Vector3 value)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(value);
        return TryUpsert(new Entry { Key = key, Kind = ValueKind.Vector3, X = value.X, Y = value.Y, Z = value.Z });
    }

    public void SetVector3(int key, Vector3 value)
    {
        if (!TrySetVector3(key, value))
            throw new InvalidOperationException($"Blackboard capacity ({Capacity}) exceeded.");
    }

    public bool TryGetVector3(int key, out Vector3 value)
    {
        var index = FindIndex(key);
        if (index >= 0 && _entries[index].Kind == ValueKind.Vector3)
        {
            ref readonly var e = ref _entries[index];
            value = new Vector3(e.X, e.Y, e.Z);
            return true;
        }
        value = Vector3.Zero;
        return false;
    }

    private int FindIndex(int key)
    {
        for (var i = 0; i < _count; i++)
        {
            if (_entries[i].Key == key)
                return i;
        }
        return -1;
    }

    private bool TryUpsert(in Entry entry)
    {
        var index = FindIndex(entry.Key);
        if (index >= 0)
        {
            _entries[index] = entry;
            return true;
        }

        if (_count >= _entries.Length)
            return false;

        _entries[_count++] = entry;
        return true;
    }
}
