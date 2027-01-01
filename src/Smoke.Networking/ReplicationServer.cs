using System.Numerics;

namespace Smoke.Networking;

/// <summary>
/// Replicates entities to the clients of a <see cref="NetworkServer"/>. Once per tick, update the server, set the state
/// of the entities that moved or changed, and call <see cref="Send"/>. Replication is not thread safe.
/// </summary>
/// <remarks>
/// <para>
/// Spawns and despawns travel on the reliable stream of each connection, in order with the game's reliable messages
/// sent before and after the <see cref="Send"/> that carried them. State travels in unreliable datagrams and only
/// updates an entity that the reliable stream has spawned and not yet despawned on that client: a late datagram never
/// creates an entity or brings one back. State may reach a client before its spawn; the client then leaves the datagram
/// unacknowledged and the server sends that state again.
/// </para>
/// <para>
/// A client receives only what changed since the state it acknowledged. A client that joins late receives every live
/// entity. An entity spawned and despawned between two calls to <see cref="Send"/> is never sent, and one despawned
/// while its spawn waits for room reaches no client that did not have it.
/// </para>
/// </remarks>
public sealed class ReplicationServer : IReplicationSink
{
    private const int PacketHistory = 512;
    private const int RecordHistory = 16 * 1024;
    private const int MaxQueuedFragments = 128; // Leaves half of the reliable stream to the game.
    private const uint ClockTicks = 10;

    private struct Entity
    {
        public uint PositionTick;
        public uint OrientationTick;
        public uint DataTick;
        public uint TeleportTick;
        public uint HeldTick; // The last tick before the pose started to change.
        public uint Orientation;
        public int X, Y, Z;
        public ushort Type;
        public ushort Generation;
        public byte DataLength;
        public bool Alive;

        public readonly uint ChangedTick => Math.Max(Math.Max(PositionTick, OrientationTick), DataTick);
    }

    private struct Known
    {
        public uint Acked; // The client has the entity as it was at this tick.
        public uint Sent;
        public ushort Generation; // Zero when the client does not have the slot.
    }

    private struct Packet
    {
        public long Start;
        public uint Sequence;
        public uint Tick;
        public int Count;
        public bool Waiting;
    }

    private sealed class Client(int maxEntities)
    {
        public readonly Known[] Entities = new Known[maxEntities];
        public readonly Packet[] Packets = new Packet[PacketHistory];
        public readonly NetworkEntityId[] Records = new NetworkEntityId[RecordHistory];
        public long RecordCount;
        public int ConnectionId;
        public uint Sequence;
        public uint LastDatagramTick;
        public int Cursor;

        public void Reset(int connectionId)
        {
            Array.Clear(Entities);
            Array.Clear(Packets);
            RecordCount = 0;
            ConnectionId = connectionId;
            Sequence = 0;
            LastDatagramTick = 0;
            Cursor = 0;
        }
    }

    private readonly NetworkServer _server;
    private readonly ReplicationOptions _options;
    private readonly Entity[] _entities;
    private readonly byte[] _data;
    private readonly int[] _free;
    private readonly long[] _candidates;
    private readonly Client?[] _clients;
    private readonly byte[] _message = new byte[Connection.FragmentSize];
    private readonly byte[] _datagram = new byte[Connection.MaxDatagramPayload];
    private int _freeHead;
    private int _freeCount;

    public ReplicationServer(NetworkServer server, ReplicationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        _options = options ?? new ReplicationOptions();
        _options.Validate();
        _server = server;
        _entities = new Entity[_options.MaxEntities];
        _data = new byte[_options.MaxEntities * _options.MaxDataSize];
        _candidates = new long[_options.MaxEntities];
        _free = new int[_options.MaxEntities];
        for (var i = 0; i < _free.Length; i++)
            _free[i] = i;
        _freeCount = _free.Length;
        _clients = new Client?[server.Slots];
        server.Attach(this);
    }

    /// <summary>The tick of the latest <see cref="Send"/>.</summary>
    public uint Tick { get; private set; }

    public int Count => _entities.Length - _freeCount;

    /// <summary>Adds an entity. <paramref name="type"/> tells clients what to create.</summary>
    /// <exception cref="InvalidOperationException"><see cref="ReplicationOptions.MaxEntities"/> exist.</exception>
    public NetworkEntityId Spawn(ushort type, Vector3 position, Quaternion orientation, ReadOnlySpan<byte> data = default)
    {
        CheckData(data);
        if (_freeCount == 0)
            throw new InvalidOperationException("No free entity. Raise ReplicationOptions.MaxEntities.");
        var x = ReplicationWire.Quantize(position.X, _options.PositionPrecision);
        var y = ReplicationWire.Quantize(position.Y, _options.PositionPrecision);
        var z = ReplicationWire.Quantize(position.Z, _options.PositionPrecision);
        // Reuse the slot freed longest ago, so that generations wrap as late as possible.
        var index = _free[_freeHead];
        _freeHead = (_freeHead + 1) % _free.Length;
        _freeCount--;
        ref var entity = ref _entities[index];
        var generation = (ushort)(entity.Generation + 1);
        var stamp = Tick + 1;
        entity = new Entity
        {
            Alive = true,
            Generation = generation == 0 ? (ushort)1 : generation,
            Type = type,
            X = x,
            Y = y,
            Z = z,
            Orientation = ReplicationWire.Pack(orientation),
            PositionTick = stamp,
            OrientationTick = stamp,
            DataTick = stamp,
        };
        StoreData(index, ref entity, data);
        return new NetworkEntityId(index, entity.Generation);
    }

    /// <summary>Removes an entity. Returns false when it does not exist.</summary>
    public bool Despawn(NetworkEntityId id)
    {
        if (!Exists(id))
            return false;
        _entities[id.Index].Alive = false;
        _free[(_freeHead + _freeCount) % _free.Length] = id.Index;
        _freeCount++;
        return true;
    }

    public bool Exists(NetworkEntityId id) =>
        id.Index < _entities.Length && _entities[id.Index] is { Alive: true } entity && entity.Generation == id.Generation;

    /// <summary>
    /// Moves an entity. Clients blend from the pose of an earlier tick. A pose that rounds to the sent one costs nothing.
    /// </summary>
    public bool SetPose(NetworkEntityId id, Vector3 position, Quaternion orientation)
    {
        if (!Exists(id))
            return false;
        ref var entity = ref _entities[id.Index];
        var x = ReplicationWire.Quantize(position.X, _options.PositionPrecision);
        var y = ReplicationWire.Quantize(position.Y, _options.PositionPrecision);
        var z = ReplicationWire.Quantize(position.Z, _options.PositionPrecision);
        var packed = ReplicationWire.Pack(orientation);
        var moved = x != entity.X || y != entity.Y || z != entity.Z;
        var turned = packed != entity.Orientation;
        if (!moved && !turned)
            return true;
        var stamp = Tick + 1;
        var changed = Math.Max(entity.PositionTick, entity.OrientationTick);
        if (stamp > changed + 1)
            entity.HeldTick = stamp - 1;
        if (moved)
        {
            (entity.X, entity.Y, entity.Z) = (x, y, z);
            entity.PositionTick = stamp;
        }
        if (turned)
        {
            entity.Orientation = packed;
            entity.OrientationTick = stamp;
        }
        return true;
    }

    /// <summary>Moves an entity so that clients show the new pose without blending toward it.</summary>
    public bool Teleport(NetworkEntityId id, Vector3 position, Quaternion orientation)
    {
        if (!SetPose(id, position, orientation))
            return false;
        ref var entity = ref _entities[id.Index];
        entity.TeleportTick = entity.PositionTick = entity.OrientationTick = Tick + 1;
        return true;
    }

    /// <summary>Replaces the game-defined bytes of an entity.</summary>
    public bool SetData(NetworkEntityId id, ReadOnlySpan<byte> data)
    {
        CheckData(data);
        if (!Exists(id))
            return false;
        ref var entity = ref _entities[id.Index];
        if (data.SequenceEqual(Data(id.Index, entity.DataLength)))
            return true;
        StoreData(id.Index, ref entity, data);
        entity.DataTick = Tick + 1;
        return true;
    }

    /// <summary>Starts the next tick and sends each client what it lacks, up to its bytes per tick.</summary>
    public void Send()
    {
        Tick++;
        for (var slot = 0; slot < _clients.Length; slot++)
        {
            if (_server.ConnectionAt(slot) is not { } connection)
                continue;
            var client = _clients[slot];
            if (client is null)
            {
                _clients[slot] = client = new Client(_entities.Length);
                client.Reset(connection.Id);
            }
            else if (client.ConnectionId != connection.Id)
            {
                client.Reset(connection.Id);
            }
            var used = SendSpawns(client, connection);
            SendState(client, connection, _options.BytesPerTick - used);
        }
    }

    uint IReplicationSink.Signature => _options.Signature;

    bool IReplicationSink.CanAccept => true;

    void IReplicationSink.ReceiveReliable(int connectionId, ReadOnlySpan<byte> message) { }

    void IReplicationSink.ReceiveDatagram(int connectionId, byte type, ReadOnlySpan<byte> payload)
    {
        if (type != Wire.SnapshotAck || payload.Length != ReplicationWire.AckSize)
            return;
        Client? client = null;
        foreach (var candidate in _clients)
            if (candidate?.ConnectionId == connectionId)
                client = candidate;
        if (client is null)
            return;

        var newest = Wire.ReadU32(payload, 0);
        for (var word = 0; word < ReplicationWire.AckWords; word++)
        {
            var bits = Wire.ReadU64(payload, 4 + word * 8);
            while (bits != 0)
            {
                var bit = BitOperations.TrailingZeroCount(bits);
                bits &= bits - 1;
                Acknowledge(client, unchecked(newest - (uint)(word * 64 + bit)));
            }
        }
    }

    private static void Acknowledge(Client client, uint sequence)
    {
        ref var packet = ref client.Packets[sequence % PacketHistory];
        if (!packet.Waiting || packet.Sequence != sequence || client.RecordCount - packet.Start > RecordHistory)
            return;
        packet.Waiting = false;
        for (var i = 0; i < packet.Count; i++)
        {
            var id = client.Records[(packet.Start + i) % RecordHistory];
            ref var known = ref client.Entities[id.Index];
            if (known.Generation == id.Generation && packet.Tick > known.Acked)
                known.Acked = packet.Tick;
        }
    }

    // Brings the entities a client has in line with the live ones, through the reliable stream.
    private int SendSpawns(Client client, Connection connection)
    {
        var budget = _options.BytesPerTick / 2;
        var used = 0;
        var length = 4;
        var pending = 0;
        Wire.WriteU32(_message, 0, Tick);
        var start = client.Cursor;
        for (var n = 0; n < _entities.Length; n++)
        {
            var index = (start + n) % _entities.Length;
            var known = client.Entities[index];
            ref readonly var entity = ref _entities[index];
            var wanted = entity.Alive ? entity.Generation : (ushort)0;
            if (known.Generation == wanted)
                continue;
            var size = (known.Generation != 0 ? ReplicationWire.DespawnSize : 0) +
                (wanted != 0 ? ReplicationWire.SpawnSize + entity.DataLength : 0);
            if (length + size > _message.Length)
            {
                if (!Flush(client, connection, length, pending))
                    return used;
                used += length + Wire.Overhead + Wire.ReliableHeaderSize;
                length = 4;
                pending = 0;
            }
            if (used + length + size + Wire.Overhead + Wire.ReliableHeaderSize > budget && used + length > 4)
            {
                client.Cursor = index;
                break;
            }

            if (known.Generation != 0)
            {
                _message[length] = ReplicationWire.Despawn;
                Wire.WriteU32(_message, length + 1, new NetworkEntityId(index, known.Generation).Value);
                length += ReplicationWire.DespawnSize;
            }
            if (wanted != 0)
            {
                var record = _message.AsSpan(length);
                record[0] = ReplicationWire.Spawn;
                Wire.WriteU32(record, 1, new NetworkEntityId(index, wanted).Value);
                Wire.WriteU16(record, 5, entity.Type);
                WritePosition(record[7..], entity);
                Wire.WriteU32(record, 16, entity.Orientation);
                record[20] = entity.DataLength;
                Data(index, entity.DataLength).CopyTo(record[ReplicationWire.SpawnSize..]);
                length += ReplicationWire.SpawnSize + entity.DataLength;
            }
            // Remember what the message holds, so that it can be undone if the stream refuses it.
            _candidates[pending++] = (long)index << 32 | (uint)known.Generation;
        }
        if (length > 4 && Flush(client, connection, length, pending))
            used += length + Wire.Overhead + Wire.ReliableHeaderSize;
        return used;
    }

    private bool Flush(Client client, Connection connection, int length, int pending)
    {
        if (connection.QueuedFragments >= MaxQueuedFragments ||
            !connection.SendReplication(_message.AsSpan(0, length), _server.Now))
        {
            client.Cursor = (int)(_candidates[0] >> 32);
            return false;
        }
        for (var i = 0; i < pending; i++)
        {
            var index = (int)(_candidates[i] >> 32);
            ref readonly var entity = ref _entities[index];
            // The stream delivers the spawn or drops the connection, so it counts as acknowledged.
            client.Entities[index] = entity.Alive ? new Known { Generation = entity.Generation, Acked = Tick, Sent = Tick } : default;
        }
        return true;
    }

    private void SendState(Client client, Connection connection, int budget)
    {
        var roundTrip = connection.RoundTripTime.Ticks;
        var resend = roundTrip == 0 ? 6 : (uint)(roundTrip * 5 / 4 / _options.TickInterval.Ticks) + 2;
        var count = 0;
        for (var i = 0; i < _entities.Length; i++)
        {
            ref readonly var entity = ref _entities[i];
            var known = client.Entities[i];
            if (!entity.Alive || known.Generation != entity.Generation)
                continue;
            var changed = entity.ChangedTick;
            if (changed > known.Acked && (changed > known.Sent || Tick - known.Sent >= resend))
                _candidates[count++] = (long)known.Sent << 16 | (uint)i;
        }
        // Longest unsent first, so every changed entity is sent however small the budget is.
        _candidates.AsSpan(0, count).Sort();

        var length = ReplicationWire.SnapshotHeaderSize;
        var records = 0;
        var start = client.RecordCount;
        for (var c = 0; c < count; c++)
        {
            var index = (int)(_candidates[c] & 0xFFFF);
            ref readonly var entity = ref _entities[index];
            ref var known = ref client.Entities[index];
            byte flags = 0;
            var size = ReplicationWire.RecordHeaderSize;
            if (entity.PositionTick > known.Acked)
            {
                flags |= ReplicationWire.Position;
                size += ReplicationWire.PositionSize;
            }
            if (entity.OrientationTick > known.Acked)
            {
                flags |= ReplicationWire.Orientation;
                size += ReplicationWire.OrientationSize;
            }
            var pose = flags != 0;
            if (entity.DataTick > known.Acked)
            {
                flags |= ReplicationWire.Data;
                size += 1 + entity.DataLength;
            }
            if (entity.TeleportTick > known.Acked)
            {
                flags |= ReplicationWire.Teleported;
                size++;
            }
            if (pose && entity.HeldTick != 0 && entity.HeldTick >= known.Acked && Tick - entity.HeldTick <= byte.MaxValue)
            {
                flags |= ReplicationWire.Held;
                size++;
            }

            if (length + size > _datagram.Length && records > 0)
            {
                budget -= SendSnapshot(client, connection, length, start, records);
                length = ReplicationWire.SnapshotHeaderSize;
                records = 0;
                start = client.RecordCount;
            }
            if (length + size + Wire.Overhead > budget)
                break;

            var record = _datagram.AsSpan(length, size);
            var id = new NetworkEntityId(index, entity.Generation);
            Wire.WriteU32(record, 0, id.Value);
            record[4] = flags;
            var at = ReplicationWire.RecordHeaderSize;
            if ((flags & ReplicationWire.Position) != 0)
            {
                WritePosition(record[at..], entity);
                at += ReplicationWire.PositionSize;
            }
            if ((flags & ReplicationWire.Orientation) != 0)
            {
                Wire.WriteU32(record, at, entity.Orientation);
                at += ReplicationWire.OrientationSize;
            }
            if ((flags & ReplicationWire.Data) != 0)
            {
                record[at++] = entity.DataLength;
                Data(index, entity.DataLength).CopyTo(record[at..]);
                at += entity.DataLength;
            }
            if ((flags & ReplicationWire.Teleported) != 0)
                record[at++] = (byte)Math.Min(Tick - entity.TeleportTick, byte.MaxValue);
            if ((flags & ReplicationWire.Held) != 0)
                record[at] = (byte)(Tick - entity.HeldTick);

            client.Records[client.RecordCount++ % RecordHistory] = id;
            records++;
            length += size;
            known.Sent = Tick;
        }
        if (records > 0)
            SendSnapshot(client, connection, length, start, records);
        else if (count == 0 && Tick - client.LastDatagramTick >= ClockTicks && budget >= length + Wire.Overhead)
            SendSnapshot(client, connection, length, start, 0); // Keeps the client's clock while nothing changes.
    }

    private int SendSnapshot(Client client, Connection connection, int length, long start, int records)
    {
        var sequence = client.Sequence++;
        Wire.WriteU32(_datagram, 0, sequence);
        Wire.WriteU32(_datagram, 4, Tick);
        client.Packets[sequence % PacketHistory] = new Packet
        {
            Sequence = sequence,
            Tick = Tick,
            Start = start,
            Count = records,
            Waiting = records > 0,
        };
        client.LastDatagramTick = Tick;
        connection.SendDatagram(Wire.Snapshot, _datagram.AsSpan(0, length));
        return length + Wire.Overhead;
    }

    private static void WritePosition(Span<byte> data, in Entity entity)
    {
        ReplicationWire.WriteCoordinate(data, entity.X);
        ReplicationWire.WriteCoordinate(data[3..], entity.Y);
        ReplicationWire.WriteCoordinate(data[6..], entity.Z);
    }

    private ReadOnlySpan<byte> Data(int index, int length) => _data.AsSpan(index * _options.MaxDataSize, length);

    private void StoreData(int index, ref Entity entity, ReadOnlySpan<byte> data)
    {
        data.CopyTo(_data.AsSpan(index * _options.MaxDataSize));
        entity.DataLength = (byte)data.Length;
    }

    private void CheckData(ReadOnlySpan<byte> data) =>
        ArgumentOutOfRangeException.ThrowIfGreaterThan(data.Length, _options.MaxDataSize, nameof(data));
}
