using System.Net;

namespace Smoke.Networking;

/// <summary>
/// One established connection, used by both sides. Reliable data is a stream of numbered fragments with selective
/// acknowledgement. The last fragment of a message is marked, so ordered delivery is enough to reassemble it.
/// </summary>
internal sealed class Connection
{
    public const int MaxDatagramPayload = Wire.MaxDatagramSize - Wire.TokenHeaderSize;
    public const int FragmentSize = Wire.MaxDatagramSize - Wire.ReliableHeaderSize;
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

    private readonly IDatagramSocket _socket;
    private readonly EventQueue _events;
    private readonly byte[] _scratch = new byte[Wire.MaxDatagramSize];

    private readonly byte[] _sendData = new byte[SendCapacity * Wire.MaxDatagramSize];
    private readonly Outgoing[] _outgoing = new Outgoing[SendCapacity];
    private ushort _sendBase;
    private ushort _sendNext;

    private readonly byte[] _receiveData = new byte[Window * FragmentSize];
    private readonly Incoming[] _incoming = new Incoming[Window];
    private readonly byte[] _assembly = new byte[NetworkOptions.MaxReliableMessageSize];
    private int _assembled;
    private ushort _expected;
    private bool _ackPending;

    private uint _unreliableNext;
    private uint _unreliableNewest;
    private long _smoothedRtt;
    private long _rttVariation;
    private long _nextPing;

    public Connection(IDatagramSocket socket, EventQueue events, SocketAddress address, int id, ulong token,
        uint initialSequence, long now)
    {
        _socket = socket;
        _events = events;
        Address = new SocketAddress(address.Family, address.Size);
        address.Buffer[..address.Size].CopyTo(Address.Buffer);
        Id = id;
        Token = token;
        _sendBase = _sendNext = _expected = (ushort)initialSequence;
        _unreliableNext = initialSequence;
        _unreliableNewest = initialSequence - 1;
        LastReceived = now;
        _nextPing = now;
    }

    public SocketAddress Address { get; }
    public int Id { get; }
    public ulong Token { get; }
    public long LastReceived { get; private set; }
    public TimeSpan RoundTripTime => new(_smoothedRtt);

    /// <summary>Takes replication data. Null unless the game uses replication.</summary>
    public IReplicationSink? Replication { get; set; }

    /// <summary>Takes prediction data. Null unless the game uses prediction.</summary>
    public IPredictionSink? Prediction { get; set; }

    public int QueuedFragments => Queued;

    private int Queued => (ushort)(_sendNext - _sendBase);

    public bool Send(ReadOnlySpan<byte> data, NetworkDelivery delivery, long now)
    {
        if (delivery == NetworkDelivery.Unreliable)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(data.Length, NetworkOptions.MaxUnreliableMessageSize, nameof(data));
            var packet = Header(Wire.Unreliable, Wire.UnreliableHeaderSize + data.Length);
            Wire.WriteU32(packet, 9, _unreliableNext++);
            data.CopyTo(packet[Wire.UnreliableHeaderSize..]);
            _socket.Send(packet, Address);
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
        var packet = Header(type, Wire.TokenHeaderSize + payload.Length);
        payload.CopyTo(packet[Wire.TokenHeaderSize..]);
        _socket.Send(packet, Address);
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
            var packet = _sendData.AsSpan(slot * Wire.MaxDatagramSize, Wire.ReliableHeaderSize + part.Length);
            packet[0] = Wire.Reliable;
            Wire.WriteU64(packet, 1, Token);
            Wire.WriteU16(packet, 9, _sendNext);
            packet[11] = (byte)(flags | (i == fragments - 1 ? Wire.LastFragment : 0));
            part.CopyTo(packet[Wire.ReliableHeaderSize..]);
            _outgoing[slot] = new Outgoing { Length = packet.Length };
            _sendNext++;
        }
        Flush(now);
        return true;
    }

    /// <summary>Handles a datagram that carries this connection's token. Disconnect is left to the caller.</summary>
    /// <returns>False when the peer broke the protocol.</returns>
    public bool Receive(ReadOnlySpan<byte> packet, long now)
    {
        switch (packet[0])
        {
            case Wire.Unreliable when packet.Length >= Wire.UnreliableHeaderSize:
                LastReceived = now;
                var sequence = Wire.ReadU32(packet, 9);
                var payload = packet[Wire.UnreliableHeaderSize..];
                if ((int)(sequence - _unreliableNewest) > 0 && _events.CanAccept(payload.Length))
                {
                    _unreliableNewest = sequence;
                    _events.Message(Id, NetworkDelivery.Unreliable, payload);
                }
                return true;
            case Wire.Reliable when packet.Length >= Wire.ReliableHeaderSize:
                LastReceived = now;
                ReceiveFragment(Wire.ReadU16(packet, 9), packet[11], packet[Wire.ReliableHeaderSize..]);
                return Deliver();
            case Wire.Snapshot or Wire.SnapshotAck:
                LastReceived = now;
                Replication?.ReceiveDatagram(Id, packet[0], packet[Wire.TokenHeaderSize..]);
                return true;
            case Wire.Input or Wire.PredictionState:
                LastReceived = now;
                Prediction?.ReceiveDatagram(Id, packet[0], packet[Wire.TokenHeaderSize..]);
                return true;
            case Wire.Ack when packet.Length == Wire.AckSize:
                LastReceived = now;
                ReceiveAck(Wire.ReadU16(packet, 9), Wire.ReadU64(packet, 11), now);
                return true;
            case Wire.Ping when packet.Length == Wire.PingSize:
                LastReceived = now;
                SendPing(Wire.Pong, Wire.ReadU32(packet, 9));
                return true;
            case Wire.Pong when packet.Length == Wire.PingSize:
                LastReceived = now;
                Sample(unchecked(Milliseconds(now) - Wire.ReadU32(packet, 9)));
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
            if (incoming.Last && !(incoming.Replication ? Replication?.CanAccept ?? true : _events.CanAccept(total)))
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
                    _events.Message(Id, NetworkDelivery.ReliableOrdered, _assembly.AsSpan(0, total));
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
            var packet = Header(Wire.Ack, Wire.AckSize);
            Wire.WriteU16(packet, 9, _expected);
            Wire.WriteU64(packet, 11, bits);
            _socket.Send(packet, Address);
        }
        if (now >= _nextPing)
        {
            _nextPing = now + heartbeat;
            SendPing(Wire.Ping, Milliseconds(now));
        }
    }

    public void SendDisconnect(NetworkDisconnectReason reason)
    {
        var packet = Header(Wire.Disconnect, Wire.DisconnectSize);
        packet[9] = (byte)reason;
        // Nothing acknowledges a disconnect, so repeat it. A peer that misses all copies times out.
        for (var i = 0; i < 3; i++)
            _socket.Send(packet, Address);
    }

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
            _socket.Send(_sendData.AsSpan(slot * Wire.MaxDatagramSize, outgoing.Length), Address);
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
        var packet = Header(type, Wire.PingSize);
        Wire.WriteU32(packet, 9, time);
        _socket.Send(packet, Address);
    }

    private Span<byte> Header(byte type, int length)
    {
        _scratch[0] = type;
        Wire.WriteU64(_scratch, 1, Token);
        return _scratch.AsSpan(0, length);
    }

    private static uint Milliseconds(long ticks) => unchecked((uint)(ticks / TimeSpan.TicksPerMillisecond));
}
