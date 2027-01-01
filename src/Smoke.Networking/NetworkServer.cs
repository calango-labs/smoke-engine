using System.Net;
using System.Security.Cryptography;

namespace Smoke.Networking;

/// <summary>
/// Accepts clients and exchanges messages with them, over UDP unless given another transport. Call <see cref="Update"/> regularly, then read
/// <see cref="TryReceive"/> until it returns false. The server starts no threads and is not thread safe.
/// </summary>
/// <remarks>
/// A server keeps no state for an address until the client proves it receives datagrams there. The transport does not
/// encrypt traffic or authenticate players.
/// </remarks>
public sealed class NetworkServer : IDisposable
{
    private const int MaxDatagramsPerUpdate = 2048;

    private readonly NetworkOptions _options;
    private readonly IDatagramTransport _transport;
    private readonly EventQueue _events = new();
    private readonly Connection?[] _connections;
    private readonly byte[] _receive = new byte[64 * 1024];
    private readonly byte[] _reply = new byte[Wire.ChallengeSize];
    private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);
    // Tokens of closed connections, so that a delayed handshake datagram cannot reopen one.
    private readonly ulong[] _closed = new ulong[64];
    private int _closedNext;
    private int _nextId;
    private long _now;
    private NetworkAddress _from; // The sender of the datagram being handled.
    private bool _disposed;

    /// <summary>Binds a UDP socket. Use port 0 to let the system choose one.</summary>
    public NetworkServer(NetworkOptions options, IPEndPoint endPoint)
        : this(options, Open(options, endPoint)) { }

    /// <summary>Accepts clients through a transport, which the server then owns.</summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The transport carries less than <see cref="NetworkOptions.MaxDatagramSize"/> bytes.
    /// </exception>
    public NetworkServer(NetworkOptions options, IDatagramTransport transport)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(transport);
        options.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(transport.MaxDatagramSize, NetworkOptions.MaxDatagramSize, nameof(transport));
        _options = options;
        _transport = transport;
        _connections = new Connection?[options.MaxClients];
    }

    /// <summary>The bound end point over UDP, or null with another transport.</summary>
    public IPEndPoint? LocalEndPoint => (_transport as UdpDatagramTransport)?.LocalEndPoint;

    private IReplicationSink? _replication;
    private IPredictionSink? _prediction;

    internal TimeSpan Timeout => _options.Timeout;

    internal void Attach(IPredictionSink prediction)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_prediction is not null)
            throw new InvalidOperationException("The server already has a prediction server.");
        _prediction = prediction;
        foreach (var connection in _connections)
            if (connection is not null)
                connection.Prediction = prediction;
    }

    /// <summary>Drops a client that broke the protocol.</summary>
    internal void Reject(int slot) => Close(slot, NetworkDisconnectReason.ProtocolError, NetworkDisconnectReason.ProtocolError);

    internal int Slots => _connections.Length;

    internal long Now => _now;

    internal Connection? ConnectionAt(int slot) => _disposed ? null : _connections[slot];

    internal void Attach(IReplicationSink replication)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_replication is not null)
            throw new InvalidOperationException("The server already has a replication server.");
        _replication = replication;
        foreach (var connection in _connections)
            if (connection is not null)
                connection.Replication = replication;
    }

    public int ConnectionCount { get; private set; }

    /// <summary>Receives pending datagrams, drops silent clients and sends what is due.</summary>
    /// <param name="elapsed">The time since the previous call.</param>
    public void Update(TimeSpan elapsed)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(elapsed, TimeSpan.Zero);
        _now += elapsed.Ticks;
        for (var i = 0; i < MaxDatagramsPerUpdate && _transport.TryReceive(_receive, out _from, out var length); i++)
            if (length is > 0 and <= Wire.MaxDatagramSize)
                Handle(_receive.AsSpan(0, length));

        for (var i = 0; i < _connections.Length; i++)
        {
            if (_connections[i] is not { } connection)
                continue;
            if (_now - connection.LastReceived > _options.Timeout.Ticks)
                Close(i, NetworkDisconnectReason.TimedOut);
            else if (!connection.Deliver())
                Close(i, NetworkDisconnectReason.ProtocolError, NetworkDisconnectReason.ProtocolError);
            else
                connection.Update(_now, _options.HeartbeatInterval.Ticks);
        }
    }

    public bool TryReceive(out NetworkEvent networkEvent)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _events.TryDequeue(out networkEvent);
    }

    /// <summary>Sends a message to one client.</summary>
    /// <returns>
    /// False when the client is not connected, or when too much reliable data is unacknowledged. Nothing is sent then.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">The message is larger than its delivery allows.</exception>
    public bool Send(int connectionId, ReadOnlySpan<byte> data, NetworkDelivery delivery)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var index = IndexOf(connectionId);
        return index >= 0 && _connections[index]!.Send(data, delivery, _now);
    }

    /// <summary>Removes a client. Unacknowledged reliable messages are not delivered.</summary>
    public bool Disconnect(int connectionId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var index = IndexOf(connectionId);
        if (index < 0)
            return false;
        Close(index, NetworkDisconnectReason.ClosedByLocal, NetworkDisconnectReason.ClosedByRemote);
        return true;
    }

    /// <summary>The transport address of a connected client, for example a relay's player identifier.</summary>
    public bool TryGetAddress(int connectionId, out NetworkAddress address)
    {
        var index = IndexOf(connectionId);
        address = index < 0 ? default : _connections[index]!.Address;
        return index >= 0;
    }

    /// <summary>The measured round trip time to a client, or zero before the first measurement.</summary>
    public TimeSpan GetRoundTripTime(int connectionId)
    {
        var index = IndexOf(connectionId);
        return index < 0 ? TimeSpan.Zero : _connections[index]!.RoundTripTime;
    }

    /// <summary>Tells the clients that the server is shutting down and disposes the transport.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        foreach (var connection in _connections)
            connection?.SendDisconnect(NetworkDisconnectReason.ServerShutdown);
        Array.Clear(_connections);
        ConnectionCount = 0;
        _disposed = true;
        _transport.Dispose();
    }

    private static UdpDatagramTransport Open(NetworkOptions options, IPEndPoint endPoint)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(endPoint);
        options.Validate();
        return new UdpDatagramTransport(endPoint);
    }

    private void Handle(ReadOnlySpan<byte> packet)
    {
        switch (packet[0])
        {
            case Wire.ConnectRequest when packet.Length == Wire.PaddedRequestSize:
                HandleRequest(packet);
                return;
            case Wire.ChallengeResponse when packet.Length == Wire.PaddedRequestSize:
                HandleResponse(packet);
                return;
        }

        if (packet.Length < 9)
            return;
        var index = IndexOf(_from);
        if (index < 0 || _connections[index]!.Token != Wire.ReadU64(packet, 1))
            return;
        if (packet[0] == Wire.Disconnect)
        {
            if (packet.Length == Wire.DisconnectSize)
                Close(index, NetworkDisconnectReason.ClosedByRemote);
        }
        else if (!_connections[index]!.Receive(packet, _now))
        {
            Close(index, NetworkDisconnectReason.ProtocolError, NetworkDisconnectReason.ProtocolError);
        }
    }

    private void HandleRequest(ReadOnlySpan<byte> packet)
    {
        if (Wire.ReadU32(packet, 1) != _options.ProtocolId)
            return;
        var salt = Wire.ReadU64(packet, 7);
        if (Wire.ReadU16(packet, 5) != _options.ProtocolVersion)
            Deny(salt, NetworkDisconnectReason.VersionMismatch);
        else if (Differs(packet, Wire.ReplicationSignatureOffset, _replication?.Signature) ||
                 Differs(packet, Wire.PredictionSignatureOffset, _prediction?.Signature))
            Deny(salt, NetworkDisconnectReason.ConfigurationMismatch);
        else if (ConnectionCount == _connections.Length && IndexOf(_from) < 0)
            Deny(salt, NetworkDisconnectReason.ServerFull);
        else
        {
            _reply[0] = Wire.Challenge;
            Wire.WriteU64(_reply, 1, salt);
            Wire.WriteU64(_reply, 9, Cookie(salt, Bucket));
            _transport.Send(_reply.AsSpan(0, Wire.ChallengeSize), _from);
        }
    }

    // A side that does not use a feature sends or holds no signature, which matches anything.
    private static bool Differs(ReadOnlySpan<byte> request, int offset, uint? expected) =>
        expected is { } value && Wire.ReadU32(request, offset) is var sent and not 0 && sent != value;

    private void HandleResponse(ReadOnlySpan<byte> packet)
    {
        if (Wire.ReadU32(packet, 1) != _options.ProtocolId || Wire.ReadU16(packet, 5) != _options.ProtocolVersion)
            return;
        var salt = Wire.ReadU64(packet, 7);
        var cookie = Wire.ReadU64(packet, 15);
        if (cookie != Cookie(salt, Bucket) && cookie != Cookie(salt, Bucket - 1))
            return;

        var index = IndexOf(_from);
        if (index >= 0 && _connections[index]!.Token == cookie)
        {
            SendAccept(cookie, salt); // The first accept was lost.
            return;
        }
        if (Array.IndexOf(_closed, cookie) >= 0 || _events.IsFull)
            return;
        if (index >= 0)
            Close(index, NetworkDisconnectReason.ClosedByRemote); // The client restarted on the same port.

        var free = Array.IndexOf(_connections, null);
        if (free < 0)
        {
            Deny(salt, NetworkDisconnectReason.ServerFull);
            return;
        }
        var connection = new Connection(_transport, _events, _from, _nextId++, cookie, _options.InitialSequence, _now)
        {
            Replication = _replication,
            Prediction = _prediction,
        };
        _connections[free] = connection;
        ConnectionCount++;
        _events.Connected(connection.Id);
        SendAccept(cookie, salt);
    }

    private void SendAccept(ulong token, ulong salt)
    {
        _reply[0] = Wire.Accept;
        Wire.WriteU64(_reply, 1, token);
        Wire.WriteU64(_reply, 9, salt);
        _transport.Send(_reply.AsSpan(0, Wire.AcceptSize), _from);
    }

    private void Deny(ulong salt, NetworkDisconnectReason reason)
    {
        _reply[0] = Wire.Denied;
        Wire.WriteU64(_reply, 1, salt);
        _reply[9] = (byte)reason;
        _transport.Send(_reply.AsSpan(0, Wire.DeniedSize), _from);
    }

    // A cookie stays valid for at least one connection timeout.
    private long Bucket => _now / _options.Timeout.Ticks;

    private ulong Cookie(ulong salt, long bucket)
    {
        Span<byte> input = stackalloc byte[NetworkAddress.MaxSize + 16];
        var length = _from.Length;
        _from.CopyTo(input);
        Wire.WriteU64(input, length, salt);
        Wire.WriteU64(input, length + 8, (ulong)bucket);
        Span<byte> hash = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(_secret, input[..(length + 16)], hash);
        return Wire.ReadU64(hash, 0);
    }

    private int IndexOf(int connectionId)
    {
        for (var i = 0; i < _connections.Length; i++)
            if (_connections[i]?.Id == connectionId)
                return i;
        return -1;
    }

    private int IndexOf(NetworkAddress address)
    {
        for (var i = 0; i < _connections.Length; i++)
            if (_connections[i] is { } connection && connection.Address.Equals(address))
                return i;
        return -1;
    }

    private void Close(int index, NetworkDisconnectReason reason, NetworkDisconnectReason notify = NetworkDisconnectReason.None)
    {
        var connection = _connections[index]!;
        if (notify != NetworkDisconnectReason.None)
            connection.SendDisconnect(notify);
        _closed[_closedNext++ % _closed.Length] = connection.Token;
        _connections[index] = null;
        ConnectionCount--;
        _events.Disconnected(connection.Id, reason);
    }
}
