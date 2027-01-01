namespace Smoke.Networking;

/// <summary>How a message travels.</summary>
public enum NetworkDelivery : byte
{
    /// <summary>
    /// Sent once. The message may be lost. The receiver drops duplicates and messages older than one it already has.
    /// </summary>
    Unreliable,

    /// <summary>Resent until acknowledged, and received once, in the order sent.</summary>
    ReliableOrdered,
}

public enum NetworkEventType : byte
{
    Connected,
    Message,
    Disconnected,
}

public enum NetworkDisconnectReason : byte
{
    None,
    /// <summary>This side called Disconnect.</summary>
    ClosedByLocal,
    /// <summary>The other side called Disconnect or was disposed.</summary>
    ClosedByRemote,
    TimedOut,
    ServerFull,
    VersionMismatch,
    ServerShutdown,
    /// <summary>The other side sent data that breaks the protocol.</summary>
    ProtocolError,
    /// <summary>The replication or prediction settings of the two sides differ.</summary>
    ConfigurationMismatch,
    /// <summary>The server refused the client's credential, or the two sides hold different secrets.</summary>
    AuthenticationFailed,
    /// <summary>
    /// The peer could not prove that it derived the same keys: the handshake was altered, or the server is not the one
    /// the client expects.
    /// </summary>
    HandshakeFailed,
}

/// <summary>Something that happened on a server or client, read with TryReceive.</summary>
public readonly struct NetworkEvent
{
    internal NetworkEvent(NetworkEventType type, int connectionId, NetworkDelivery delivery,
        NetworkDisconnectReason reason, byte[]? buffer, int length,
        EventQuota? quota = null)
    {
        Type = type;
        ConnectionId = connectionId;
        Delivery = delivery;
        Reason = reason;
        Buffer = buffer;
        Length = length;
        Quota = quota;
    }

    public NetworkEventType Type { get; }

    /// <summary>The client on a server. A server never reuses an identifier. Always 0 on a client.</summary>
    public int ConnectionId { get; }

    /// <summary>How a <see cref="NetworkEventType.Message"/> travelled.</summary>
    public NetworkDelivery Delivery { get; }

    /// <summary>Why a <see cref="NetworkEventType.Disconnected"/> event happened.</summary>
    public NetworkDisconnectReason Reason { get; }

    /// <summary>
    /// The message. The transport reuses this memory, so it is valid only until the next call to TryReceive.
    /// </summary>
    public ReadOnlyMemory<byte> Data => Buffer.AsMemory(0, Length);

    internal byte[]? Buffer { get; }
    internal int Length { get; }
    internal EventQuota? Quota { get; } // The connection a message is charged to.
}
