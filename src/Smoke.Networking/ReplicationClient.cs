using System.Numerics;

namespace Smoke.Networking;

/// <summary>
/// Holds the entities a <see cref="ReplicationServer"/> sends to a <see cref="NetworkClient"/>. Create it before the
/// client connects. <see cref="NetworkClient.Update"/> drives it. After each update, read <see cref="TryReceive"/>
/// until it returns false, then read the poses to draw. Spawns, and the reliable messages behind them, wait while too many
/// events are unread. Replication is not thread safe.
/// </summary>
/// <remarks>
/// Events report the latest state of the server, while <see cref="TryGetPose"/> trails it by
/// <see cref="ReplicationOptions.InterpolationDelay"/>. Disconnecting despawns every entity.
/// </remarks>
public sealed class ReplicationClient : IReplicationReceiver
{
    private const double ClockSmoothing = 0.05;

    private struct Entity
    {
        public uint Tick;
        public ushort Type;
        public ushort Generation; // Of the latest spawn in this slot, alive or not.
        public byte DataLength;
        public byte Newest; // The newest sample in the ring.
        public byte Samples;
        public bool Alive;
    }

    private struct Sample
    {
        public Vector3 Position;
        public Quaternion Orientation;
        public uint Tick;
        public bool Snap; // Reached by a teleport.
    }

    private readonly ReplicationOptions _options;
    private readonly Entity[] _entities;
    private readonly byte[] _data;
    private readonly Sample[] _samples;
    private readonly int _history;
    private readonly Queue<ReplicationEvent> _events;
    private readonly int _eventLimit;
    private readonly ulong[] _received = new ulong[ReplicationWire.AckWords];
    private readonly byte[] _ack = new byte[ReplicationWire.AckSize];
    private uint _newestSequence;
    private bool _anyReceived;
    private bool _ackPending;
    private long _now;
    private double _clockOffset; // Server ticks minus local time in ticks.
    private bool _clockSet;
    private double _renderTick;

    public ReplicationClient(NetworkClient client, ReplicationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (client.State != NetworkClientState.Disconnected)
            throw new InvalidOperationException("Create the replication client before connecting, or it misses spawns.");
        _options = options ?? new ReplicationOptions();
        _options.Validate();
        var delayTicks = (int)(_options.InterpolationDelay.Ticks / _options.TickInterval.Ticks);
        _history = Math.Clamp(delayTicks * 2 + 4, 8, 64);
        _entities = new Entity[_options.MaxEntities];
        _data = new byte[_options.MaxEntities * _options.MaxDataSize];
        _samples = new Sample[_options.MaxEntities * _history];
        // Room for one message of events beyond a full replacement of the entities.
        _eventLimit = _options.MaxEntities * 2;
        _events = new Queue<ReplicationEvent>(_eventLimit + Connection.FragmentSize / ReplicationWire.DespawnSize);
        client.Attach(this);
    }

    /// <summary>The newest server tick received.</summary>
    public uint ServerTick { get; private set; }

    public int Count { get; private set; }

    public bool TryReceive(out ReplicationEvent replicationEvent) => _events.TryDequeue(out replicationEvent);

    /// <summary>The pose to draw now, blended between received states.</summary>
    public bool TryGetPose(NetworkEntityId id, out Vector3 position, out Quaternion orientation)
    {
        if (!Exists(id))
        {
            position = default;
            orientation = Quaternion.Identity;
            return false;
        }
        var index = id.Index;
        ref readonly var entity = ref _entities[index];
        var to = At(index, entity.Newest);
        var from = to;
        for (var back = 1; back < entity.Samples && from.Tick > _renderTick; back++)
        {
            to = from;
            from = At(index, (entity.Newest - back + _history) % _history);
        }

        if (from.Tick >= _renderTick || to.Tick <= from.Tick)
        {
            (position, orientation) = (from.Position, from.Orientation);
        }
        else if (_renderTick >= to.Tick)
        {
            (position, orientation) = (to.Position, to.Orientation);
        }
        else if (to.Snap)
        {
            (position, orientation) = (from.Position, from.Orientation);
        }
        else
        {
            var blend = (float)((_renderTick - from.Tick) / (to.Tick - from.Tick));
            position = Vector3.Lerp(from.Position, to.Position, blend);
            orientation = Quaternion.Normalize(Quaternion.Slerp(from.Orientation, to.Orientation, blend));
        }
        return true;
    }

    /// <summary>The newest state received, for prediction and game logic.</summary>
    public bool TryGetLatest(NetworkEntityId id, out NetworkEntityState state)
    {
        if (!Exists(id))
        {
            state = default;
            return false;
        }
        ref readonly var entity = ref _entities[id.Index];
        var newest = At(id.Index, entity.Newest);
        state = new NetworkEntityState(entity.Type, newest.Position, newest.Orientation, entity.Tick);
        return true;
    }

    /// <summary>
    /// The game-defined bytes of the newest state, empty for an unknown entity. The memory is valid until the next
    /// <see cref="NetworkClient.Update"/>.
    /// </summary>
    public ReadOnlySpan<byte> GetData(NetworkEntityId id) =>
        Exists(id) ? _data.AsSpan(id.Index * _options.MaxDataSize, _entities[id.Index].DataLength) : default;

    public bool Exists(NetworkEntityId id) =>
        id.Index < _entities.Length && _entities[id.Index] is { Alive: true } entity && entity.Generation == id.Generation;

    uint IReplicationSink.Signature => _options.Signature;

    bool IReplicationSink.CanAccept => _events.Count <= _eventLimit;

    void IReplicationSink.ReceiveReliable(int connectionId, ReadOnlySpan<byte> message)
    {
        if (message.Length < 4)
            return;
        var tick = Wire.ReadU32(message, 0);
        if (!_clockSet)
            SyncClock(tick);
        ServerTick = Math.Max(ServerTick, tick);
        for (var rest = message[4..]; rest.Length >= ReplicationWire.DespawnSize;)
        {
            var id = new NetworkEntityId(Wire.ReadU32(rest, 1));
            if (id.Index >= _entities.Length || id.Generation == 0)
                return;
            if (rest[0] == ReplicationWire.Despawn)
            {
                if (Exists(id))
                    Remove(id.Index);
                rest = rest[ReplicationWire.DespawnSize..];
                continue;
            }
            if (rest[0] != ReplicationWire.Spawn || rest.Length < ReplicationWire.SpawnSize)
                return;
            int length = rest[20];
            if (length > _options.MaxDataSize || rest.Length < ReplicationWire.SpawnSize + length)
                return;

            ref var entity = ref _entities[id.Index];
            if (entity.Alive)
                Remove(id.Index);
            entity = new Entity
            {
                Alive = true,
                Generation = id.Generation,
                Type = Wire.ReadU16(rest, 5),
                Tick = tick,
                DataLength = (byte)length,
                Samples = 1,
            };
            At(id.Index, 0) = new Sample
            {
                Tick = tick,
                Position = ReplicationWire.ReadPosition(rest[7..], _options.PositionPrecision),
                Orientation = ReplicationWire.Unpack(Wire.ReadU32(rest, 16)),
            };
            rest.Slice(ReplicationWire.SpawnSize, length).CopyTo(_data.AsSpan(id.Index * _options.MaxDataSize));
            Count++;
            _events.Enqueue(new(ReplicationEventType.Spawned, id, entity.Type));
            rest = rest[(ReplicationWire.SpawnSize + length)..];
        }
    }

    void IReplicationSink.ReceiveDatagram(int connectionId, byte type, ReadOnlySpan<byte> payload)
    {
        if (type != Wire.Snapshot || payload.Length < ReplicationWire.SnapshotHeaderSize)
            return;
        var sequence = Wire.ReadU32(payload, 0);
        var tick = Wire.ReadU32(payload, 4);
        if (!_clockSet || tick > ServerTick)
            SyncClock(tick);
        ServerTick = Math.Max(ServerTick, tick);

        var complete = true;
        var rest = payload[ReplicationWire.SnapshotHeaderSize..];
        while (rest.Length > 0)
        {
            var size = Apply(rest, tick, ref complete);
            if (size == 0)
                return; // Malformed. Leave it unacknowledged.
            rest = rest[size..];
        }
        // A datagram that arrived before one of its spawns stays unacknowledged, so the server repeats it.
        if (complete && payload.Length > ReplicationWire.SnapshotHeaderSize)
            Acknowledge(sequence);
    }

    void IReplicationReceiver.Advance(TimeSpan elapsed) => _now += elapsed.Ticks;

    // Runs after the datagrams of an update: moves the time to draw and acknowledges them.
    void IReplicationReceiver.Flush(Connection connection)
    {
        if (_clockSet)
        {
            var target = LocalTicks + _clockOffset - DelayTicks;
            // Never step back for a small correction.
            _renderTick = Math.Abs(target - _renderTick) > TicksPerSecond ? target : Math.Max(_renderTick, target);
        }
        if (!_ackPending)
            return;
        _ackPending = false;
        Wire.WriteU32(_ack, 0, _newestSequence);
        for (var i = 0; i < _received.Length; i++)
            Wire.WriteU64(_ack, 4 + i * 8, _received[i]);
        connection.SendDatagram(Wire.SnapshotAck, _ack);
    }

    void IReplicationReceiver.Reset()
    {
        for (var i = 0; i < _entities.Length; i++)
        {
            if (_entities[i].Alive)
                Remove(i);
            _entities[i] = default;
        }
        Array.Clear(_received);
        _anyReceived = _ackPending = _clockSet = false;
        _newestSequence = 0;
        _renderTick = 0;
        ServerTick = 0;
    }

    private double LocalTicks => (double)_now / _options.TickInterval.Ticks;

    private double DelayTicks => (double)_options.InterpolationDelay.Ticks / _options.TickInterval.Ticks;

    private double TicksPerSecond => (double)TimeSpan.TicksPerSecond / _options.TickInterval.Ticks;

    private void SyncClock(uint tick)
    {
        var offset = tick - LocalTicks;
        if (!_clockSet || Math.Abs(offset - _clockOffset) > TicksPerSecond)
        {
            _clockOffset = offset;
            _renderTick = tick - DelayTicks;
            _clockSet = true;
        }
        else
        {
            _clockOffset += (offset - _clockOffset) * ClockSmoothing;
        }
    }

    /// <summary>Returns the size of the record, or 0 when it is malformed.</summary>
    private int Apply(ReadOnlySpan<byte> data, uint tick, ref bool complete)
    {
        if (data.Length < ReplicationWire.RecordHeaderSize)
            return 0;
        var id = new NetworkEntityId(Wire.ReadU32(data, 0));
        var flags = data[4];
        if (id.Index >= _entities.Length || id.Generation == 0 || (flags & ~ReplicationWire.AllFlags) != 0)
            return 0;

        var size = ReplicationWire.RecordHeaderSize;
        var position = size;
        if ((flags & ReplicationWire.Position) != 0)
            size += ReplicationWire.PositionSize;
        var orientation = size;
        if ((flags & ReplicationWire.Orientation) != 0)
            size += ReplicationWire.OrientationSize;
        var bytes = size;
        var length = 0;
        if ((flags & ReplicationWire.Data) != 0)
        {
            if (data.Length <= bytes || (length = data[bytes]) > _options.MaxDataSize)
                return 0;
            size += 1 + length;
        }
        var teleport = size;
        if ((flags & ReplicationWire.Teleported) != 0)
            size++;
        var held = size;
        if ((flags & ReplicationWire.Held) != 0)
            size++;
        if (data.Length < size)
            return 0;

        ref var entity = ref _entities[id.Index];
        if (entity.Generation == 0 || (short)(id.Generation - entity.Generation) > 0)
        {
            complete = false; // Its spawn has not arrived.
            return size;
        }
        // An older or despawned entity, or a state older than the one held.
        if (id.Generation != entity.Generation || !entity.Alive || tick <= entity.Tick)
            return size;

        entity.Tick = tick;
        if ((flags & ReplicationWire.Data) != 0)
        {
            data.Slice(bytes + 1, length).CopyTo(_data.AsSpan(id.Index * _options.MaxDataSize));
            entity.DataLength = (byte)length;
        }
        if ((flags & (ReplicationWire.Position | ReplicationWire.Orientation | ReplicationWire.Teleported)) == 0)
            return size;

        var sample = At(id.Index, entity.Newest);
        // The entity rested until shortly before this state. Without this sample it would creep from its old pose.
        if ((flags & ReplicationWire.Held) != 0 && tick - data[held] > sample.Tick && data[held] > 0)
        {
            sample.Tick = tick - data[held];
            sample.Snap = false;
            Push(id.Index, ref entity, sample);
        }
        sample.Snap = (flags & ReplicationWire.Teleported) != 0 && tick - data[teleport] > sample.Tick;
        sample.Tick = tick;
        if ((flags & ReplicationWire.Position) != 0)
            sample.Position = ReplicationWire.ReadPosition(data[position..], _options.PositionPrecision);
        if ((flags & ReplicationWire.Orientation) != 0)
            sample.Orientation = ReplicationWire.Unpack(Wire.ReadU32(data, orientation));
        Push(id.Index, ref entity, sample);
        return size;
    }

    private ref Sample At(int index, int slot) => ref _samples[index * _history + slot];

    private void Push(int index, ref Entity entity, in Sample sample)
    {
        entity.Newest = (byte)((entity.Newest + 1) % _history);
        entity.Samples = (byte)Math.Min(entity.Samples + 1, _history);
        At(index, entity.Newest) = sample;
    }

    private void Remove(int index)
    {
        ref var entity = ref _entities[index];
        entity.Alive = false;
        Count--;
        _events.Enqueue(new(ReplicationEventType.Despawned, new NetworkEntityId(index, entity.Generation), entity.Type));
    }

    private void Acknowledge(uint sequence)
    {
        var ahead = _anyReceived ? unchecked((int)(sequence - _newestSequence)) : int.MaxValue;
        if (ahead > 0)
        {
            var words = ahead / 64;
            var bits = ahead % 64;
            for (var i = _received.Length - 1; i >= 0; i--)
            {
                var value = i >= words ? _received[i - words] << bits : 0;
                if (bits != 0 && i > words)
                    value |= _received[i - words - 1] >> (64 - bits);
                _received[i] = value;
            }
            _received[0] |= 1;
            _newestSequence = sequence;
            _anyReceived = true;
        }
        else
        {
            var behind = -(long)ahead;
            if (behind >= _received.Length * 64)
                return;
            _received[behind / 64] |= 1UL << (int)(behind % 64);
        }
        _ackPending = true;
    }
}
