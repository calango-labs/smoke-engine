using System.Runtime.CompilerServices;

namespace Smoke.Hosting;

/// <summary>
/// Typed, zero-allocation per-frame event bus for decoupled subsystem communication.
/// Value-type events are stored in pre-allocated contiguous buffers indexed by static slot IDs.
/// </summary>
public sealed class GameEventBus
{
    private static int s_nextChannelId = -1;

    private IEventChannel?[] _channels = new IEventChannel?[16];
    private readonly List<IEventChannel> _activeChannels = new(16);

    /// <summary>Pre-allocates storage for <typeparamref name="TEvent"/> so hot-path publishes allocate nothing.</summary>
    public void Reserve<TEvent>(int initialCapacity = 16)
        where TEvent : struct
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(initialCapacity);
        var channel = GetOrCreateChannel<TEvent>(initialCapacity);
        channel.EnsureCapacity(initialCapacity);
    }

    /// <summary>Never creates or grows a channel. False means the caller must handle backpressure.</summary>
    public bool TryPublish<TEvent>(in TEvent value) where TEvent : struct
    {
        var slot = ChannelSlot<TEvent>.Id;
        return (uint)slot < (uint)_channels.Length && _channels[slot] is EventChannel<TEvent> channel
            && channel.TryAdd(in value);
    }

    /// <summary>Appends an event to the current frame channel.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Publish<TEvent>(in TEvent value)
        where TEvent : struct
    {
        var channel = GetOrCreateChannel<TEvent>(initialCapacity: 16);
        channel.Add(in value);
    }

    /// <summary>Returns all events of <typeparamref name="TEvent"/> published in the current frame.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<TEvent> Read<TEvent>()
        where TEvent : struct
    {
        var slot = ChannelSlot<TEvent>.Id;
        if ((uint)slot >= (uint)_channels.Length || _channels[slot] is not EventChannel<TEvent> channel)
            return ReadOnlySpan<TEvent>.Empty;

        return channel.AsSpan();
    }

    /// <summary>Returns the number of <typeparamref name="TEvent"/> instances published in the current frame.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Count<TEvent>()
        where TEvent : struct =>
        Read<TEvent>().Length;

    /// <summary>Returns true if at least one <typeparamref name="TEvent"/> was published in the current frame.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasEvents<TEvent>()
        where TEvent : struct =>
        !Read<TEvent>().IsEmpty;

    /// <summary>Clears all events of a single event type without releasing its backing buffer.</summary>
    public void Clear<TEvent>()
        where TEvent : struct
    {
        var slot = ChannelSlot<TEvent>.Id;
        if ((uint)slot < (uint)_channels.Length && _channels[slot] is EventChannel<TEvent> channel)
            channel.Clear();
    }

    /// <summary>Clears every event channel at the end of a frame without allocating.</summary>
    public void ClearAll()
    {
        var count = _activeChannels.Count;
        for (var i = 0; i < count; i++)
            _activeChannels[i].Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private EventChannel<TEvent> GetOrCreateChannel<TEvent>(int initialCapacity)
        where TEvent : struct
    {
        var slot = ChannelSlot<TEvent>.Id;
        if ((uint)slot < (uint)_channels.Length && _channels[slot] is EventChannel<TEvent> existing)
            return existing;

        return CreateChannelSlow<TEvent>(slot, initialCapacity);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private EventChannel<TEvent> CreateChannelSlow<TEvent>(int slot, int initialCapacity)
        where TEvent : struct
    {
        if (slot >= _channels.Length)
        {
            var newLength = _channels.Length;
            while (newLength <= slot)
                newLength *= 2;
            Array.Resize(ref _channels, newLength);
        }

        var channel = new EventChannel<TEvent>(initialCapacity);
        _channels[slot] = channel;
        _activeChannels.Add(channel);
        return channel;
    }

    private interface IEventChannel
    {
        void Clear();
    }

    private sealed class EventChannel<TEvent>(int initialCapacity) : IEventChannel
        where TEvent : struct
    {
        private TEvent[] _items = new TEvent[initialCapacity];
        private int _count;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryAdd(in TEvent value)
        {
            if (_count == _items.Length)
                return false;
            _items[_count++] = value;
            return true;
        }

        public void Add(in TEvent value)
        {
            if (_count == _items.Length)
                Grow();

            _items[_count++] = value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<TEvent> AsSpan() => _items.AsSpan(0, _count);

        public void EnsureCapacity(int capacity)
        {
            if (capacity > _items.Length)
                Array.Resize(ref _items, capacity);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Clear()
        {
            if (_count == 0)
                return;

            if (RuntimeHelpers.IsReferenceOrContainsReferences<TEvent>())
                Array.Clear(_items, 0, _count);

            _count = 0;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Grow() => Array.Resize(ref _items, _items.Length * 2);
    }

    private static class ChannelSlot<TEvent>
        where TEvent : struct
    {
        public static readonly int Id = Interlocked.Increment(ref s_nextChannelId);
    }
}
