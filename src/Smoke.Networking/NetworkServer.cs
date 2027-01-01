using System.Net;
using System.Security.Cryptography;

namespace Smoke.Networking;

/// <summary>
/// Accepts clients and exchanges messages with them, over UDP unless given another transport. Call <see cref="Update"/> regularly, then read
/// <see cref="TryReceive"/> until it returns false. The server starts no threads and is not thread safe.
/// </summary>
/// <remarks>
/// Traffic is always encrypted. A server keeps no state for an address, and does no public key work for it, until the
/// client proves it receives datagrams there. Without an <see cref="INetworkAuthenticator"/> it accepts every client.
/// </remarks>
public sealed class NetworkServer : IDisposable
{
    private const int MaxDatagramsPerUpdate = 2048;
    private const int MaxKeyExchangesPerUpdate = 4;
    private const int MaxAuthFailures = 4;
    private const int MinDatagramShare = 64;
    // Datagrams beyond a client's share are dropped unread and do not count, up to this many received in all.
    private const int MaxReceivesPerUpdate = 4 * MaxDatagramsPerUpdate;
    private const int MinHandshakes = 32;

    /// <summary>A handshake with an address that answered the challenge.</summary>
    private sealed class Handshake
    {
        public required NetworkAddress Address { get; init; }
        public required long Started { get; init; }
        public required byte[] Hello { get; init; }
        public required byte[] ServerHello { get; init; }
        public KeySchedule? Keys; // Null once the handshake is decided or abandoned.
        public int Failures;
        public byte[]? Refusal;
        public byte[]? Auth; // The message that was accepted.
        public int ConnectionId;
    }

    private readonly NetworkOptions _options;
    private readonly IDatagramTransport _transport;
    private readonly INetworkAuthenticator? _authenticator;
    private readonly NetworkServerKey? _key;
    private readonly EventQueue _events;
    private readonly int _datagramShare;
    private readonly Connection?[] _connections;
    private readonly NetworkPlayer[] _players;
    private readonly Handshake?[] _handshakes;
    private readonly byte[] _receive = new byte[64 * 1024];
    private readonly byte[] _reply = new byte[Wire.ChallengeSize];
    private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);
    private int _exchanges;
    private int _nextId;
    private long _now;
    private NetworkAddress _from; // The sender of the datagram being handled.
    private bool _disposed;

    /// <summary>Binds a UDP socket. Use port 0 to let the system choose one.</summary>
    /// <param name="options">Settings shared with the clients.</param>
    /// <param name="endPoint">The address to listen on.</param>
    /// <param name="authenticator">Decides which clients join. Null to accept all.</param>
    /// <param name="key">The key clients may pin. The caller keeps and disposes it.</param>
    public NetworkServer(NetworkOptions options, IPEndPoint endPoint, INetworkAuthenticator? authenticator = null,
        NetworkServerKey? key = null)
        : this(options, Open(options, endPoint), authenticator, key) { }

    /// <summary>Accepts clients through a transport, which the server then owns.</summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The transport carries less than <see cref="NetworkOptions.MaxDatagramSize"/> bytes.
    /// </exception>
    public NetworkServer(NetworkOptions options, IDatagramTransport transport, INetworkAuthenticator? authenticator = null,
        NetworkServerKey? key = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(transport);
        options.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(transport.MaxDatagramSize, NetworkOptions.MaxDatagramSize, nameof(transport));
        _options = options;
        _transport = transport;
        _authenticator = authenticator;
        _key = key;
        _events = new EventQueue(options.MaxClients);
        _datagramShare = Math.Max(MinDatagramShare, MaxDatagramsPerUpdate / options.MaxClients);
        _connections = new Connection?[options.MaxClients];
        _players = new NetworkPlayer[options.MaxClients];
        _handshakes = new Handshake?[Math.Max(MinHandshakes, 2 * options.MaxClients)];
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
        _exchanges = 0;
        for (var i = 0; i < _handshakes.Length; i++)
            if (_handshakes[i] is { } handshake && _now - handshake.Started > _options.Timeout.Ticks)
                Forget(i);
        foreach (var connection in _connections)
            connection?.BeginUpdate();
        for (int received = 0, handled = 0; received < MaxReceivesPerUpdate && handled < MaxDatagramsPerUpdate &&
             _transport.TryReceive(_receive, out _from, out var length); received++)
            if (length is <= 0 or > Wire.MaxDatagramSize || Handle(_receive.AsSpan(0, length)))
                handled++;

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

    /// <summary>
    /// Who a connected client is, as the authenticator established. The default value without an authenticator.
    /// </summary>
    public bool TryGetPlayer(int connectionId, out NetworkPlayer player)
    {
        var index = IndexOf(connectionId);
        player = index < 0 ? default : _players[index];
        return index >= 0;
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
        {
            connection?.SendDisconnect(NetworkDisconnectReason.ServerShutdown);
            connection?.Dispose();
        }
        Array.Clear(_connections);
        for (var i = 0; i < _handshakes.Length; i++)
            Forget(i);
        CryptographicOperations.ZeroMemory(_secret);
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

    // False for a datagram dropped because its client had its share.
    private bool Handle(ReadOnlySpan<byte> packet)
    {
        switch (packet[0])
        {
            case Wire.Hello when packet.Length == Wire.HelloSize:
                HandleHello(packet);
                return true;
            case Wire.Response when packet.Length == Wire.HelloSize:
                HandleResponse(packet);
                return true;
            case Wire.Auth when packet.Length is >= Wire.MinAuthSize and <= Wire.MaxAuthSize:
                HandleAuth(packet);
                return true;
        }

        var index = IndexOf(_from);
        if (index < 0)
            return true;
        var connection = _connections[index]!;
        if (!connection.TakeDatagram(_datagramShare))
            return false;
        var valid = connection.Receive(packet, _now, out var disconnect);
        if (_connections[index] != connection)
            return true; // Handling the datagram dropped the client.
        if (disconnect is not null)
            Close(index, NetworkDisconnectReason.ClosedByRemote);
        else if (!valid)
            Close(index, NetworkDisconnectReason.ProtocolError, NetworkDisconnectReason.ProtocolError);
        return true;
    }

    private void HandleHello(ReadOnlySpan<byte> packet)
    {
        if (Wire.ReadU32(packet, Wire.ProtocolOffset) != _options.ProtocolId)
            return;
        var salt = Wire.ReadU64(packet, Wire.SaltOffset);
        if (!IsSameVersion(packet))
            Deny(salt, NetworkDisconnectReason.VersionMismatch);
        else if (!IsSameConfiguration(packet))
            Deny(salt, NetworkDisconnectReason.ConfigurationMismatch);
        else if (IsPinned(packet) && _key is null)
            Deny(salt, NetworkDisconnectReason.HandshakeFailed);
        else if (ConnectionCount == _connections.Length && IndexOf(_from) < 0)
            Deny(salt, NetworkDisconnectReason.ServerFull);
        else
        {
            _reply[0] = Wire.Challenge;
            Wire.WriteU64(_reply, 1, salt);
            Cookie(salt, Bucket, _reply.AsSpan(9, Wire.CookieSize));
            _transport.Send(_reply.AsSpan(0, Wire.ChallengeSize), _from);
        }
    }

    private bool IsSameVersion(ReadOnlySpan<byte> hello) =>
        hello[Wire.HandshakeVersionOffset] == Wire.HandshakeVersion && hello[Wire.SuiteOffset] == Wire.Suite &&
        Wire.ReadU16(hello, Wire.GameVersionOffset) == _options.ProtocolVersion;

    private bool IsSameConfiguration(ReadOnlySpan<byte> hello) =>
        !Differs(hello, Wire.ReplicationSignatureOffset, _replication?.Signature) &&
        !Differs(hello, Wire.PredictionSignatureOffset, _prediction?.Signature);

    private static bool IsPinned(ReadOnlySpan<byte> hello) => (hello[Wire.FlagsOffset] & Wire.PinnedServer) != 0;

    // A side that does not use a feature sends or holds no signature, which matches anything.
    private static bool Differs(ReadOnlySpan<byte> hello, int offset, uint? expected) =>
        expected is { } value && Wire.ReadU32(hello, offset) is var sent and not 0 && sent != value;

    private void HandleResponse(ReadOnlySpan<byte> packet)
    {
        if (Wire.ReadU32(packet, Wire.ProtocolOffset) != _options.ProtocolId || !IsSameVersion(packet) ||
            !IsSameConfiguration(packet) || IsPinned(packet) && _key is null)
            return;
        var salt = Wire.ReadU64(packet, Wire.SaltOffset);
        var cookie = packet.Slice(Wire.CookieOffset, Wire.CookieSize);
        if (!IsCookie(cookie, salt, Bucket) && !IsCookie(cookie, salt, Bucket - 1))
            return;

        var slot = IndexOfHandshake(_from);
        if (slot >= 0 && packet.SequenceEqual(_handshakes[slot]!.Hello))
        {
            _transport.Send(_handshakes[slot]!.ServerHello, _from); // The first one was lost.
            return;
        }
        // One exchange for an address and a few for all addresses in each update. The client asks again.
        if (_exchanges >= MaxKeyExchangesPerUpdate || slot >= 0 && _handshakes[slot]!.Started == _now)
            return;
        _exchanges++;

        var serverHello = new byte[Wire.ServerHelloSize];
        serverHello[0] = Wire.ServerHello;
        Wire.WriteU64(serverHello, 1, salt);
        KeySchedule keys;
        try
        {
            using var client = KeySchedule.ReadPublicKey(packet[Wire.ClientKeyOffset..]);
            using var peer = client.PublicKey;
            using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            KeySchedule.WritePublicKey(ephemeral, serverHello.AsSpan(Wire.ServerKeyOffset));
            var agreement = KeySchedule.Agree(ephemeral, peer);
            var identity = IsPinned(packet) ? _key!.Agree(peer) : [];
            var serverKey = IsPinned(packet) ? _key!.PublicKey.Span : default;
            keys = new KeySchedule(serverKey, packet, serverHello.AsSpan(0, Wire.ServerHelloTagOffset), agreement, identity);
            CryptographicOperations.ZeroMemory(agreement);
            CryptographicOperations.ZeroMemory(identity);
        }
        catch (CryptographicException)
        {
            return; // Not a point on the curve.
        }
        keys.SealServerHello(serverHello.AsSpan(Wire.ServerHelloTagOffset));

        // One handshake per address. When all are taken, the oldest makes room.
        if (slot < 0)
        {
            slot = 0;
            for (var i = 0; i < _handshakes.Length && _handshakes[slot] is not null; i++)
                if (_handshakes[i] is null || _handshakes[i]!.Started < _handshakes[slot]!.Started)
                    slot = i;
        }
        Forget(slot);
        _handshakes[slot] = new Handshake
        {
            Address = _from,
            Started = _now,
            Hello = packet.ToArray(),
            ServerHello = serverHello,
            Keys = keys,
        };
        _transport.Send(serverHello, _from);
    }

    private void HandleAuth(ReadOnlySpan<byte> packet)
    {
        var slot = IndexOfHandshake(_from);
        if (slot < 0)
            return;
        var handshake = _handshakes[slot]!;
        var salt = Wire.ReadU64(packet, 1);
        if (salt != Wire.ReadU64(handshake.Hello, Wire.SaltOffset))
            return;
        if (handshake.Refusal is not null)
        {
            _transport.Send(handshake.Refusal, _from);
            return;
        }
        if (handshake.Auth is not null)
        {
            // The accept was lost.
            var known = IndexOf(handshake.ConnectionId);
            if (known >= 0 && packet.SequenceEqual(handshake.Auth))
                _connections[known]!.SendDatagram(Wire.Accept, default);
            return;
        }

        if (handshake.Keys is not { } keys)
            return; // Abandoned after too many failures.
        var length = Wire.ReadU16(packet, 9);
        if (packet.Length != Wire.MinAuthSize + length)
            return;
        Span<byte> credential = stackalloc byte[ConnectCredentials.MaxDataSize];
        Span<byte> secret = stackalloc byte[ConnectCredentials.SecretSize];
        secret.Clear();
        try
        {
            Admit(handshake, keys, salt, packet, credential[..length], secret);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(credential);
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    // The caller clears the credential and secret.
    private void Admit(Handshake handshake, KeySchedule keys, ulong salt, ReadOnlySpan<byte> packet, Span<byte> credential,
        Span<byte> secret)
    {
        var header = packet[..Wire.AuthHeaderSize];
        var sealedCredential = packet.Slice(Wire.AuthHeaderSize, credential.Length + KeySchedule.TagSize);
        if (!keys.TryOpenCredential(header, sealedCredential, credential))
        {
            // Each failure costs a decryption, so stop listening. The client starts over.
            if (++handshake.Failures >= MaxAuthFailures)
            {
                keys.Dispose();
                handshake.Keys = null;
            }
            return;
        }

        var player = default(NetworkPlayer);
        if (_authenticator is not null && !_authenticator.TryAuthenticate(credential, secret, out player))
        {
            Refuse(handshake, salt, NetworkDisconnectReason.AuthenticationFailed);
            return;
        }

        Span<byte> transcript = stackalloc byte[KeySchedule.HashSize];
        var channel = keys.Derive(packet[..^KeySchedule.TagSize], secret, isServer: true, transcript);
        if (!channel.VerifyProof(transcript, packet[^KeySchedule.TagSize..]))
        {
            channel.Dispose();
            Refuse(handshake, salt, NetworkDisconnectReason.AuthenticationFailed);
            return;
        }

        var previous = IndexOf(_from); // The client restarted on the same port.
        var free = previous >= 0 ? previous : Array.IndexOf(_connections, null);
        if (_events.IsFull)
        {
            channel.Dispose();
            return;
        }
        var refusal = free < 0 ? NetworkDisconnectReason.ServerFull
            : _authenticator?.Admit(credential) == false ? NetworkDisconnectReason.AuthenticationFailed
            : NetworkDisconnectReason.None;
        if (refusal != NetworkDisconnectReason.None)
        {
            channel.Dispose();
            Refuse(handshake, salt, refusal);
            return;
        }
        if (previous >= 0)
            Close(previous, NetworkDisconnectReason.ClosedByRemote);

        var connection = new Connection(_transport, _events, _from, _nextId++, channel, _options.InitialSequence, _now)
        {
            Replication = _replication,
            Prediction = _prediction,
        };
        _connections[free] = connection;
        _players[free] = player;
        ConnectionCount++;
        handshake.Auth = packet.ToArray();
        handshake.ConnectionId = connection.Id;
        handshake.Keys = null;
        keys.Dispose();
        _events.Connected(connection.Id);
        connection.SendDatagram(Wire.Accept, default);
    }

    private void Refuse(Handshake handshake, ulong salt, NetworkDisconnectReason reason)
    {
        var refusal = new byte[Wire.RefusedSize];
        refusal[0] = Wire.Refused;
        Wire.WriteU64(refusal, 1, salt);
        refusal[9] = (byte)reason;
        handshake.Keys!.SealRefusal((byte)reason, refusal.AsSpan(Wire.DeniedSize));
        handshake.Refusal = refusal;
        handshake.Keys.Dispose();
        handshake.Keys = null;
        _transport.Send(refusal, _from);
    }

    private void Forget(int slot)
    {
        _handshakes[slot]?.Keys?.Dispose();
        _handshakes[slot] = null;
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

    private bool IsCookie(ReadOnlySpan<byte> cookie, ulong salt, long bucket)
    {
        Span<byte> expected = stackalloc byte[Wire.CookieSize];
        Cookie(salt, bucket, expected);
        return CryptographicOperations.FixedTimeEquals(cookie, expected);
    }

    private void Cookie(ulong salt, long bucket, Span<byte> cookie)
    {
        Span<byte> input = stackalloc byte[NetworkAddress.MaxSize + 16];
        var length = _from.Length;
        _from.CopyTo(input);
        Wire.WriteU64(input, length, salt);
        Wire.WriteU64(input, length + 8, (ulong)bucket);
        Span<byte> hash = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(_secret, input[..(length + 16)], hash);
        hash[..Wire.CookieSize].CopyTo(cookie);
    }

    private int IndexOfHandshake(NetworkAddress address)
    {
        for (var i = 0; i < _handshakes.Length; i++)
            if (_handshakes[i] is { } handshake && handshake.Address.Equals(address))
                return i;
        return -1;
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
        connection.Dispose();
        _connections[index] = null;
        _players[index] = default;
        ConnectionCount--;
        _events.Disconnected(connection.Id, reason);
    }
}
