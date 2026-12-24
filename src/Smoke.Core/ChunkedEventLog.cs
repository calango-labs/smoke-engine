using System.Collections;

namespace Smoke.Core;

/// <summary>
/// Read-only snapshot of an append-only event log backed by fixed-size immutable blocks.
/// Capturing snapshots from <see cref="Builder"/> shares completed blocks with O(blocks) allocations.
/// </summary>
public sealed class ChunkedEventLog<T> : IReadOnlyList<T>
{
    public const int BlockSize = 1024;
    public static ChunkedEventLog<T> Empty { get; } = new([], 0);

    private readonly T[][] _blocks;

    private ChunkedEventLog(T[][] blocks, int count)
    {
        _blocks = blocks;
        Length = count;
    }

    public int Length { get; }
    int IReadOnlyCollection<T>.Count => Length;

    public T this[int index] => (uint)index < (uint)Length
        ? _blocks[index / BlockSize][index % BlockSize]
        : throw new ArgumentOutOfRangeException(nameof(index));

    public IEnumerator<T> GetEnumerator()
    {
        foreach (var block in _blocks)
            foreach (var entry in block)
                yield return entry;
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public static ChunkedEventLog<T> CopyFrom(ReadOnlySpan<T> entries)
    {
        if (entries.IsEmpty)
            return Empty;

        var blocks = new T[1 + (entries.Length - 1) / BlockSize][];
        for (var index = 0; index < blocks.Length; index++)
        {
            var offset = index * BlockSize;
            blocks[index] = entries.Slice(offset, Math.Min(BlockSize, entries.Length - offset)).ToArray();
        }
        return new ChunkedEventLog<T>(blocks, entries.Length);
    }

    /// <summary>Mutable append-only builder whose completed blocks become immutable and shared across captures.</summary>
    public sealed class Builder(ChunkedEventLog<T> initial)
    {
        private readonly List<T[]> _blocks = CopyForAppend(initial);

        public Builder() : this(Empty)
        {
        }

        public int Count { get; private set; } = initial.Length;
        public int Capacity => _blocks.Count * BlockSize;

        public T this[int index] => (uint)index < (uint)Count
            ? _blocks[index / BlockSize][index % BlockSize]
            : throw new ArgumentOutOfRangeException(nameof(index));

        public void Add(T entry)
        {
            var offset = Count % BlockSize;
            if (offset == 0)
                _blocks.Add(new T[BlockSize]);

            _blocks[^1][offset] = entry;
            Count++;
        }

        public ChunkedEventLog<T> Capture()
        {
            if (Count == 0)
                return Empty;

            var blocks = _blocks.ToArray();
            var tailLength = Count % BlockSize;
            if (tailLength != 0)
                blocks[^1] = blocks[^1].AsSpan(0, tailLength).ToArray();

            return new ChunkedEventLog<T>(blocks, Count);
        }

        private static List<T[]> CopyForAppend(ChunkedEventLog<T> initial)
        {
            var blocks = new List<T[]>(initial._blocks);
            if (initial.Length % BlockSize != 0)
            {
                var tail = new T[BlockSize];
                blocks[^1].CopyTo(tail, 0);
                blocks[^1] = tail;
            }
            return blocks;
        }
    }
}
