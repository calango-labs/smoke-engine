namespace Smoke.Networking;

/// <summary>What one connection has waiting in an <see cref="EventQueue"/>.</summary>
internal sealed class EventQuota
{
    public int Events;
    public int Bytes;
}

/// <summary>
/// Events waiting for TryReceive, with reused message buffers and a bound on what each peer and all of them together can
/// queue. Buffers come in a few sizes, and a message is charged the size of its buffer.
/// </summary>
internal sealed class EventQueue
{
    private const int MinEvents = 1024;
    private const int MinBytes = 4 * 1024 * 1024;
    private const int MinEventShare = 64;
    private const int MinByteShare = 4 * NetworkOptions.MaxReliableMessageSize;

    private static readonly int[] Sizes = [Wire.MaxDatagramSize, 4 * 1024, 16 * 1024, NetworkOptions.MaxReliableMessageSize];

    private readonly Queue<NetworkEvent> _events = new();
    private readonly Stack<byte[]>[] _pools = [new(), new(), new(), new()];
    private readonly int _maxEvents;
    private readonly int _maxBytes;
    private readonly int _eventShare;
    private readonly int _byteShare;
    private byte[]? _lent;
    private int _bytes;

    /// <param name="connections">The most connections that share the queue.</param>
    public EventQueue(int connections)
    {
        _eventShare = Math.Max(MinEventShare, MinEvents / connections);
        _byteShare = Math.Max(MinByteShare, MinBytes / connections);
        // Room for every connection's share, so that one cannot take another's.
        _maxEvents = Math.Max(MinEvents, _eventShare * connections);
        _maxBytes = Math.Max(MinBytes, _byteShare * connections);
    }

    public bool IsFull => _events.Count >= _maxEvents;

    public bool CanAccept(EventQuota quota, int length)
    {
        var size = Sizes[ClassOf(length)];
        return !IsFull && quota.Events < _eventShare && quota.Bytes + size <= _byteShare && _bytes + size <= _maxBytes;
    }

    public void Message(EventQuota quota, int connectionId, NetworkDelivery delivery, ReadOnlySpan<byte> data)
    {
        var size = ClassOf(data.Length);
        if (!_pools[size].TryPop(out var buffer))
            buffer = new byte[Sizes[size]];
        data.CopyTo(buffer);
        _bytes += buffer.Length;
        quota.Bytes += buffer.Length;
        quota.Events++;
        _events.Enqueue(new(NetworkEventType.Message, connectionId, delivery, default, buffer, data.Length, quota));
    }

    public void Connected(int connectionId) =>
        _events.Enqueue(new(NetworkEventType.Connected, connectionId, default, default, null, 0));

    public void Disconnected(int connectionId, NetworkDisconnectReason reason) =>
        _events.Enqueue(new(NetworkEventType.Disconnected, connectionId, default, reason, null, 0));

    public bool TryDequeue(out NetworkEvent next)
    {
        if (_lent is not null)
        {
            _pools[ClassOf(_lent.Length)].Push(_lent);
            _lent = null;
        }
        if (!_events.TryDequeue(out next))
            return false;
        _lent = next.Buffer;
        if (next.Quota is { } quota)
        {
            _bytes -= next.Buffer!.Length;
            quota.Bytes -= next.Buffer.Length;
            quota.Events--;
        }
        return true;
    }

    private static int ClassOf(int length)
    {
        var size = 0;
        while (length > Sizes[size])
            size++;
        return size;
    }
}
