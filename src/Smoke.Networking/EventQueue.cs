namespace Smoke.Networking;

/// <summary>Events waiting for TryReceive, with reused message buffers and a bound on what a peer can queue.</summary>
internal sealed class EventQueue
{
    private const int MaxEvents = 1024;
    private const int MaxBytes = 4 * 1024 * 1024;
    private const int SmallSize = Wire.MaxDatagramSize;

    private readonly Queue<NetworkEvent> _events = new();
    private readonly Stack<byte[]> _small = new();
    private readonly Stack<byte[]> _large = new();
    private byte[]? _lent;
    private int _bytes;

    public bool IsFull => _events.Count >= MaxEvents;

    public bool CanAccept(int length) => !IsFull && _bytes + length <= MaxBytes;

    public void Message(int connectionId, NetworkDelivery delivery, ReadOnlySpan<byte> data)
    {
        var pool = data.Length <= SmallSize ? _small : _large;
        if (!pool.TryPop(out var buffer))
            buffer = new byte[data.Length <= SmallSize ? SmallSize : NetworkOptions.MaxReliableMessageSize];
        data.CopyTo(buffer);
        _bytes += data.Length;
        _events.Enqueue(new(NetworkEventType.Message, connectionId, delivery, default, buffer, data.Length));
    }

    public void Connected(int connectionId) =>
        _events.Enqueue(new(NetworkEventType.Connected, connectionId, default, default, null, 0));

    public void Disconnected(int connectionId, NetworkDisconnectReason reason) =>
        _events.Enqueue(new(NetworkEventType.Disconnected, connectionId, default, reason, null, 0));

    public bool TryDequeue(out NetworkEvent next)
    {
        if (_lent is not null)
        {
            (_lent.Length == SmallSize ? _small : _large).Push(_lent);
            _lent = null;
        }
        if (!_events.TryDequeue(out next))
            return false;
        _lent = next.Buffer;
        _bytes -= next.Length;
        return true;
    }
}
