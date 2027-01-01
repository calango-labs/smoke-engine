using System.Net;

namespace Smoke.Networking;

/// <summary>
/// One established connection, used by both sides. Reliable data is a stream of numbered fragments with selective
/// acknowledgement. The last fragment of a message is marked, so ordered delivery is enough to reassemble it.
/// </summary>
internal sealed class Connection : IDisposable
{
    public const int MaxDatagramPayload = Wire.MaxPayload;
    public const int FragmentSize = Wire.MaxPayload - Wire.ReliableHeaderSize;
    private const int Window = 64;         // Fragments in flight. Matches the bits of an acknowledgement.
    private const int SendCapacity = 256;  // Fragments in flight or waiting. Divides 65536.
    private const int MaxBackoffShift = 3;
    private const long MinResend = 50 * TimeSpan.TicksPerMillisecond;
    private const long MaxResend = TimeSpan.TicksPerSecond;

    private struct Outgoing
    {
        public long SentAt;
        public int Length;
        public int Sends;
        public bool Acked;
    }

    private struct Incoming
    {
        public int Length;
        public bool Present;
        public bool Last;
        public bool Replication;
    }

    private readonly IDatagramTransport _transport;
    private readonly EventQueue _events;
    private readonly SecureChannel _channel;
    private readonly byte[] _datagram = new byte[Wire.MaxDatagramSize];
    private readonly byte[] _opened = new byte[Wire.MaxPayload];

    private readonly byte[] _sendData = new byte[SendCapacity * Wire.MaxPayload];
    private readonly Outgoing[] _outgoing = new Outgoing[SendCapacity];
    private ushort _sendBase;
    private ushort _sendNext;

    private readonly byte[] _receiveData = new byte[Window * FragmentSize];
    private readonly Incoming[] _incoming = new Incoming[Window];
    private readonly byte[] _assembly = new byte[NetworkOptions.MaxReliableMessageSize];
    private int _assembled;
    private ushort _expected;
    private bool _ackPending;

    private readonly EventQuota _quota = new();
    private int _datagrams; // Taken in this update.
    private ulong _unreliableNewest; // Counters grow in the order sent, so they also order unreliable messages.
    private long _smoothedRtt;
    private long _rttVariation;
    private long _nextPing;

    public Connection(IDatagramTransport transport, EventQueue events, NetworkAddress address, int id, SecureChannel channel,
        uint initialSequence, long now)
    {
        _transport = transport;
        _events = events;
        Address = address;
        Id = id;
        _channel = channel;
        _sendBase = _sendNext = _expected = (ushort)initialSequence;
        LastReceived = now;
        _nextPing = now;
    }

    public NetworkAddress Address { get; }
    public int Id { get; }
    public long LastReceived { get; private set; }
    public TimeSpan RoundTripTime => new(_smoothedRtt);

    /// <summary>Takes replication data. Null unless the game uses replication.</summary>
    public IReplicationSink? Replication { get; set; }

    /// <summary>Takes prediction data. Null unless the game uses prediction.</summary>
    public IPredictionSink? Prediction { get; set; }

    public int QueuedFragments => Queued;

    public void BeginUpdate()
    {
        _datagrams = 0;
        _channel.ResetFailures();
    }

    /// <summary>False once this peer had its share of the update's datagrams.</summary>
    public bool TakeDatagram(int share) => _datagrams++ < share;

    private int Queued => (ushort)(_sendNext - _sendBase);

    public bool Send(ReadOnlySpan<byte> data, NetworkDelivery delivery, long now)
    {
        if (delivery == NetworkDelivery.Unreliable)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(data.Length, NetworkOptions.MaxUnreliableMessageSize, nameof(data));
            SendDatagram(Wire.Unreliable, data);
            return true;
        }

        if (delivery != NetworkDelivery.ReliableOrdered)
            throw new ArgumentOutOfRangeException(nameof(delivery));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(data.Length, NetworkOptions.MaxReliableMessageSize, nameof(data));
        return Enqueue(data, 0, now);
    }

    /// <summary>Queues a replication message of at most one fragment on the reliable stream.</summary>
    public bool SendReplication(ReadOnlySpan<byte> data, long now) => Enqueue(data, Wire.ReplicationMessage, now);

    public void SendDatagram(byte type, ReadOnlySpan<byte> payload)
    {
        var length = _channel.Seal(type, payload, _datagram);
        if (length > 0)
            _transport.Send(_datagram.AsSpan(0, length), Address);
    }

    private bool Enqueue(ReadOnlySpan<byte> data, byte flags, long now)
    {
        var fragments = Math.Max(1, (data.Length + FragmentSize - 1) / FragmentSize);
        if (Queued + fragments > SendCapacity)
            return false;

        for (var i = 0; i < fragments; i++)
        {
            var slot = _sendNext % SendCapacity;
            var part = data.Slice(i * FragmentSize, Math.Min(FragmentSize, data.Length - i * FragmentSize));
            var fragment = _sendData.AsSpan(slot * Wire.MaxPayload, Wire.ReliableHeaderSize + part.Length);
            Wire.WriteU16(fragment, 0, _sendNext);
            fragment[2] = (byte)(flags | (i == fragments - 1 ? Wire.LastFragment : 0));
            part.CopyTo(fragment[Wire.ReliableHeaderSize..]);
            _outgoing[slot] = new Outgoing { Length = fragment.Length };
            _sendNext++;
        }
        Flush(now);
        return true;
    }

    /// <summary>
    /// Decrypts and handles a datagram. A forged, damaged or repeated one changes nothing. A disconnect is left to the
    /// caller.
    /// </summary>
    /// <returns>False when the peer broke the protocol.</returns>
    public bool Receive(ReadOnlySpan<byte> datagram, long now, out NetworkDisconnectReason? disconnect)
    {
        disconnect = null;
        if (!_channel.TryOpen(datagram, _opened, out var counter, out var length))
            return true;
        LastReceived = now;
        var type = datagram[0];
        var payload = _opened.AsSpan(0, length);
        switch (type)
        {
            case Wire.Unreliable:
                if (counter > _unreliableNewest && _events.CanAccept(_quota, payload.Length))
                {
                    _unreliableNewest = counter;
                    _events.Message(_quota, Id, NetworkDelivery.Unreliable, payload);
                }
                return true;
            case Wire.Reliable when payload.Length >= Wire.ReliableHeaderSize:
                ReceiveFragment(Wire.ReadU16(payload, 0), payload[2], payload[Wire.ReliableHeaderSize..]);
                return Deliver();
            case Wire.Snapshot or Wire.SnapshotAck:
                Replication?.ReceiveDatagram(Id, type, payload);
                return true;
            case Wire.Input or Wire.PredictionState:
                Prediction?.ReceiveDatagram(Id, type, payload);
                return true;
            case Wire.Ack when payload.Length == Wire.AckSize:
                ReceiveAck(Wire.ReadU16(payload, 0), Wire.ReadU64(payload, 2), now);
                return true;
            case Wire.Ping when payload.Length == Wire.PingSize:
                SendPing(Wire.Pong, Wire.ReadU32(payload, 0));
                return true;
            case Wire.Pong when payload.Length == Wire.PingSize:
                Sample(unchecked(Milliseconds(now) - Wire.ReadU32(payload, 0)));
                return true;
            case Wire.Disconnect when payload.Length == Wire.DisconnectSize:
                disconnect = (NetworkDisconnectReason)payload[0];
                return true;
            default:
                return true;
        }
    }

    /// <summary>Delivers reassembled messages. Stops while the event queue is full and resumes on a later call.</summary>
    public bool Deliver()
    {
        while (true)
        {
            var slot = _expected % Window;
            var incoming = _incoming[slot];
            if (!incoming.Present)
                return true;
            var total = _assembled + incoming.Length;
            if (total > _assembly.Length)
                return false;
            if (incoming.Last && !(incoming.Replication ? Replication?.CanAccept ?? true : _events.CanAccept(_quota, total)))
                return true;
            _receiveData.AsSpan(slot * FragmentSize, incoming.Length).CopyTo(_assembly.AsSpan(_assembled));
            _incoming[slot] = default;
            _expected++;
            _ackPending = true;
            if (incoming.Last)
            {
                if (incoming.Replication)
                    Replication?.ReceiveReliable(Id, _assembly.AsSpan(0, total));
                else
                    _events.Message(_quota, Id, NetworkDelivery.ReliableOrdered, _assembly.AsSpan(0, total));
                _assembled = 0;
            }
            else
            {
                _assembled = total;
            }
        }
    }

    /// <summary>Sends what is due: resends, one acknowledgement and the heartbeat.</summary>
    public void Update(long now, long heartbeat)
    {
        Flush(now);
        if (_ackPending)
        {
            _ackPending = false;
            var bits = 0UL;
            for (var i = 0; i < Window; i++)
                if (_incoming[(ushort)(_expected + i) % Window].Present)
                    bits |= 1UL << i;
            Span<byte> ack = stackalloc byte[Wire.AckSize];
            Wire.WriteU16(ack, 0, _expected);
            Wire.WriteU64(ack, 2, bits);
            SendDatagram(Wire.Ack, ack);
        }
        if (now >= _nextPing)
        {
            _nextPing = now + heartbeat;
            SendPing(Wire.Ping, Milliseconds(now));
        }
    }

    public void SendDisconnect(NetworkDisconnectReason reason)
    {
        ReadOnlySpan<byte> payload = [(byte)reason];
        // Nothing acknowledges a disconnect, so repeat it. A peer that misses all copies times out.
        for (var i = 0; i < 3; i++)
            SendDatagram(Wire.Disconnect, payload);
    }

    public void Dispose() => _channel.Dispose();

    private void ReceiveFragment(ushort sequence, byte flags, ReadOnlySpan<byte> payload)
    {
        // Acknowledge duplicates too, because the earlier acknowledgement may be lost.
        _ackPending = true;
        if ((ushort)(sequence - _expected) >= Window || payload.Length > FragmentSize)
            return;
        var slot = sequence % Window;
        if (_incoming[slot].Present)
            return;
        payload.CopyTo(_receiveData.AsSpan(slot * FragmentSize));
        _incoming[slot] = new Incoming
        {
            Present = true,
            Last = (flags & Wire.LastFragment) != 0,
            Replication = (flags & Wire.ReplicationMessage) != 0,
            Length = payload.Length,
        };
    }

    private void ReceiveAck(ushort next, ulong bits, long now)
    {
        var queued = Queued;
        var cumulative = (ushort)(next - _sendBase);
        if (cumulative > queued)
            return; // Older than what is already acknowledged, or never sent.
        for (var i = 0; i < cumulative; i++)
            _outgoing[(ushort)(_sendBase + i) % SendCapacity].Acked = true;
        for (var i = 0; i < Window && cumulative + i < queued; i++)
            if ((bits & (1UL << i)) != 0)
                _outgoing[(ushort)(next + i) % SendCapacity].Acked = true;
        while (_sendBase != _sendNext && _outgoing[_sendBase % SendCapacity].Acked)
            _sendBase++;
        Flush(now);
    }

    private void Flush(long now)
    {
        var timeout = _smoothedRtt == 0
            ? 200 * TimeSpan.TicksPerMillisecond
            : Math.Clamp(_smoothedRtt + 4 * _rttVariation, MinResend, MaxResend);
        var count = Math.Min(Queued, Window);
        for (var i = 0; i < count; i++)
        {
            var slot = (ushort)(_sendBase + i) % SendCapacity;
            ref var outgoing = ref _outgoing[slot];
            if (outgoing.Acked ||
                outgoing.Sends > 0 && now - outgoing.SentAt < timeout << Math.Min(outgoing.Sends - 1, MaxBackoffShift))
                continue;
            outgoing.SentAt = now;
            outgoing.Sends++;
            SendDatagram(Wire.Reliable, _sendData.AsSpan(slot * Wire.MaxPayload, outgoing.Length));
        }
    }

    private void Sample(uint milliseconds)
    {
        if (milliseconds > 60_000)
            return;
        var sample = Math.Max(1, milliseconds * TimeSpan.TicksPerMillisecond);
        if (_smoothedRtt == 0)
        {
            _smoothedRtt = sample;
            _rttVariation = sample / 2;
            return;
        }
        _rttVariation += (Math.Abs(_smoothedRtt - sample) - _rttVariation) / 4;
        _smoothedRtt += (sample - _smoothedRtt) / 8;
    }

    private void SendPing(byte type, uint time)
    {
        Span<byte> payload = stackalloc byte[Wire.PingSize];
        Wire.WriteU32(payload, 0, time);
        SendDatagram(type, payload);
    }

    private static uint Milliseconds(long ticks) => unchecked((uint)(ticks / TimeSpan.TicksPerMillisecond));
}
