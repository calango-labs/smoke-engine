namespace Smoke.Networking;

/// <summary>Settings shared by a <see cref="NetworkServer"/> and its <see cref="NetworkClient"/>s.</summary>
/// <remarks>
/// The transport does not encrypt traffic or authenticate players. Anyone who can read the network can read and forge
/// messages, and anyone who knows the protocol identifier can connect. Do not send secrets through it.
/// </remarks>
public sealed class NetworkOptions
{
    /// <summary>The largest datagram sent, which every <see cref="IDatagramTransport"/> has to carry.</summary>
    public const int MaxDatagramSize = Wire.MaxDatagramSize;

    /// <summary>The largest unreliable message, which always travels in one datagram.</summary>
    public const int MaxUnreliableMessageSize = Wire.MaxDatagramSize - Wire.UnreliableHeaderSize;

    /// <summary>The largest reliable message. The transport splits it into datagrams.</summary>
    public const int MaxReliableMessageSize = 64 * 1024;

    /// <summary>Identifies the game. The server ignores datagrams that carry another value.</summary>
    public required uint ProtocolId { get; init; }

    /// <summary>The game's message format. The server denies clients that use another version.</summary>
    public ushort ProtocolVersion { get; init; }

    /// <summary>The number of clients a server accepts, from 1 to 256.</summary>
    public int MaxClients { get; init; } = 16;

    /// <summary>The time between keep-alive datagrams, which also measure the round trip time.</summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>The silence after which a connection, or a connection attempt, is dropped.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The first sequence number of each stream. Tests use it to reach wraparound.</summary>
    internal uint InitialSequence { get; init; }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxClients, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxClients, 256);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(HeartbeatInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Timeout, HeartbeatInterval);
    }
}
