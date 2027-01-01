using System.Numerics;

namespace Smoke.Networking;

/// <summary>
/// Names a replicated entity on the server and its clients. The identifier of a despawned entity is not given to the
/// next entity that takes its place. The default value names no entity.
/// </summary>
public readonly record struct NetworkEntityId(uint Value)
{
    internal NetworkEntityId(int index, ushort generation) : this((uint)(index | generation << 16)) { }

    internal int Index => (ushort)Value;
    internal ushort Generation => (ushort)(Value >> 16);
}

public enum ReplicationEventType : byte
{
    Spawned,
    Despawned,
}

/// <summary>An entity that appeared or disappeared on a client.</summary>
/// <param name="EntityType">The type the server gave to <see cref="ReplicationServer.Spawn"/>.</param>
public readonly record struct ReplicationEvent(ReplicationEventType Type, NetworkEntityId Id, ushort EntityType);

/// <summary>The newest state a client received for an entity, without interpolation.</summary>
/// <param name="Tick">The server tick of the newest data received for this entity.</param>
public readonly record struct NetworkEntityState(
    ushort EntityType, Vector3 Position, Quaternion Orientation, uint Tick);

/// <summary>What a connection hands to replication. The transport knows nothing else about it.</summary>
internal interface IReplicationSink
{
    /// <summary>Identifies settings both sides must share. Never zero.</summary>
    uint Signature { get; }

    /// <summary>False delays the reliable stream until there is room for the events of one message.</summary>
    bool CanAccept { get; }

    void ReceiveReliable(int connectionId, ReadOnlySpan<byte> message);

    void ReceiveDatagram(int connectionId, byte type, ReadOnlySpan<byte> payload);
}

internal interface IReplicationReceiver : IReplicationSink
{
    void Advance(TimeSpan elapsed);

    void Flush(Connection connection);

    void Reset();
}
