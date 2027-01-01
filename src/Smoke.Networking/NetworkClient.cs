using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Smoke.Networking;

public enum NetworkClientState : byte
{
    Disconnected,
    Connecting,
    Connected,
}

/// <summary>
/// Connects to a <see cref="NetworkServer"/>, over UDP unless given another transport. Call <see cref="Update"/> regularly, then read
/// <see cref="TryReceive"/> until it returns false. The client starts no threads and is not thread safe.
/// </summary>
/// <remarks>
/// Traffic is always encrypted. Only <see cref="ConnectCredentials"/> tell an impostor from the server.
/// </remarks>
public sealed class NetworkClient : IDisposable
{
    private const int MaxDatagramsPerUpdate = 1024;
    private const long RetryInterval = 100 * TimeSpan.TicksPerMillisecond;

    private readonly NetworkOptions _options;
    private readonly EventQueue _events = new(1);
    private readonly byte[] _receive = new byte[64 * 1024];
    private readonly byte[] _hello = new byte[Wire.HelloSize];
    private readonly byte[] _auth = new byte[Wire.MaxAuthSize];
    private readonly byte[] _secret = new byte[ConnectCredentials.SecretSize];
    private byte[] _credential = [];
    private ECDiffieHellman? _pinned; // The server's long-term public key, when the game gives one.
    private byte[] _pinnedBytes = [];
    private ECDiffieHellman? _ephemeral;
    private KeySchedule? _keys;
    private SecureChannel? _channel; // The connection's keys until it exists.
    private Step _step;
    private int _authLength;
    private long _stepStarted;
    private bool _unverified; // A reply failed verification, which explains a connect that never completes.
    private readonly IDatagramTransport? _custom; // Null when the client opens UDP sockets itself.
    private IDatagramTransport? _transport;
    private Connection? _connection;
    private NetworkAddress _server;
    private ulong _salt;

    // What the client last sent while connecting.
    private enum Step : byte
    {
        Hello,
        Response,
        Auth,
    }

    private long _now;
    private long _started;
    private long _nextRetry;
    private bool _disposed;

    /// <summary>Connects over UDP, with a socket opened by <see cref="Connect(IPEndPoint, ConnectCredentials)"/>.</summary>
    public NetworkClient(NetworkOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
    }

    /// <summary>Connects through a transport, which the client then owns and keeps across connections.</summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The transport carries less than <see cref="NetworkOptions.MaxDatagramSize"/> bytes.
    /// </exception>
    public NetworkClient(NetworkOptions options, IDatagramTransport transport)
        : this(options)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentOutOfRangeException.ThrowIfLessThan(transport.MaxDatagramSize, NetworkOptions.MaxDatagramSize, nameof(transport));
        _custom = _transport = transport;
    }

    private IReplicationReceiver? _replication;
    private IPredictionSink? _prediction;

    internal Connection? Connection => _connection;

    public NetworkClientState State { get; private set; }

    internal void Attach(IReplicationReceiver replication)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_replication is not null)
            throw new InvalidOperationException("The client already has a replication client.");
        _replication = replication;
    }

    internal void Attach(IPredictionSink prediction)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_prediction is not null)
            throw new InvalidOperationException("The client already has a prediction client.");
        _prediction = prediction;
    }

    /// <summary>The measured round trip time, or zero before the first measurement.</summary>
    public TimeSpan RoundTripTime => _connection?.RoundTripTime ?? TimeSpan.Zero;

    /// <summary>
    /// Starts connecting over UDP. A later <see cref="NetworkEventType.Connected"/> or
    /// <see cref="NetworkEventType.Disconnected"/> event reports the result.
    /// </summary>
    /// <exception cref="InvalidOperationException">The client uses a transport other than UDP, or is not disconnected.</exception>
    public void Connect(IPEndPoint server, ConnectCredentials? credentials = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (_custom is not (null or UdpDatagramTransport))
            throw new InvalidOperationException("Connect with a NetworkAddress when the client uses another transport.");
        ThrowIfCannotConnect();
        Prepare(credentials);
        if (_custom is null)
        {
            _transport?.Dispose();
            _transport = new UdpDatagramTransport(new IPEndPoint(
                server.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
        }
        Start(UdpDatagramTransport.GetAddress(server));
    }

    /// <summary>Starts connecting to a server as the client's transport identifies it.</summary>
    /// <exception cref="InvalidOperationException">The client was created without a transport, or is not disconnected.</exception>
    public void Connect(NetworkAddress server, ConnectCredentials? credentials = null)
    {
        if (_custom is null)
            throw new InvalidOperationException("Create the client with a transport to connect to a NetworkAddress.");
        if (server.Length == 0)
            throw new ArgumentException("The address identifies no peer.", nameof(server));
        ThrowIfCannotConnect();
        Prepare(credentials);
        Start(server);
    }

    private void ThrowIfCannotConnect()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (State != NetworkClientState.Disconnected)
            throw new InvalidOperationException("Disconnect before connecting again.");
    }

    // Copies the credentials, so that the caller may clear them.
    private void Prepare(ConnectCredentials? credentials)
    {
        var data = credentials?.Data ?? default;
        var secret = credentials?.Secret ?? default;
        var publicKey = credentials?.ServerPublicKey ?? default;
        if (data.Length > ConnectCredentials.MaxDataSize)
            throw new ArgumentException("The credential data is too large.", nameof(credentials));
        if (secret.Length is not (0 or ConnectCredentials.SecretSize))
            throw new ArgumentException("The secret has the wrong size.", nameof(credentials));
        if (publicKey.Length is not (0 or NetworkServerKey.PublicKeySize))
            throw new ArgumentException("The server public key has the wrong size.", nameof(credentials));

        ECDiffieHellman? pinned = null;
        if (!publicKey.IsEmpty)
        {
            try
            {
                pinned = KeySchedule.ReadPublicKey(publicKey.Span);
            }
            catch (CryptographicException error)
            {
                throw new ArgumentException("The server public key is not valid.", nameof(credentials), error);
            }
        }
        Forget();
        _pinned = pinned;
        _pinnedBytes = publicKey.ToArray();
        _credential = data.ToArray();
        secret.Span.CopyTo(_secret);
    }

    private void Start(NetworkAddress server)
    {
        _replication?.Reset();
        _prediction?.Reset();
        _server = server;
        State = NetworkClientState.Connecting;
        _started = _now;
        _unverified = false;
        SendHello();
    }

    // Begins an attempt with a fresh salt and ephemeral key.
    private void SendHello()
    {
        DiscardKeys();
        _ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        Span<byte> salt = stackalloc byte[sizeof(ulong)];
        RandomNumberGenerator.Fill(salt);
        _salt = Wire.ReadU64(salt, 0);
        Array.Clear(_hello);
        _hello[0] = Wire.Hello;
        Wire.WriteU32(_hello, Wire.ProtocolOffset, _options.ProtocolId);
        _hello[Wire.HandshakeVersionOffset] = Wire.HandshakeVersion;
        _hello[Wire.SuiteOffset] = Wire.Suite;
        _hello[Wire.FlagsOffset] = _pinned is null ? (byte)0 : Wire.PinnedServer;
        Wire.WriteU16(_hello, Wire.GameVersionOffset, _options.ProtocolVersion);
        Wire.WriteU64(_hello, Wire.SaltOffset, _salt);
        Wire.WriteU32(_hello, Wire.ReplicationSignatureOffset, _replication?.Signature ?? 0);
        Wire.WriteU32(_hello, Wire.PredictionSignatureOffset, _prediction?.Signature ?? 0);
        Advance(Step.Hello);
    }

    private void Advance(Step step)
    {
        _step = step;
        _stepStarted = _now;
        Resend();
    }

    /// <summary>Receives pending datagrams, detects a silent server and sends what is due.</summary>
    /// <param name="elapsed">The time since the previous call.</param>
    public void Update(TimeSpan elapsed)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(elapsed, TimeSpan.Zero);
        _now += elapsed.Ticks;
        _replication?.Advance(elapsed);
        _connection?.BeginUpdate();
        _channel?.ResetFailures();
        for (var i = 0; i < MaxDatagramsPerUpdate && State != NetworkClientState.Disconnected &&
             _transport!.TryReceive(_receive, out var from, out var length); i++)
            if (length is > 0 and <= Wire.MaxDatagramSize && from == _server)
                Handle(_receive.AsSpan(0, length));

        if (State == NetworkClientState.Connecting)
        {
            if (_now - _started > _options.Timeout.Ticks)
                Close(_unverified ? NetworkDisconnectReason.HandshakeFailed : NetworkDisconnectReason.TimedOut);
            else if (_step != Step.Hello && _now - _stepStarted > _options.Timeout.Ticks / 2)
                SendHello(); // The server may have forgotten the handshake.
            else if (_now >= _nextRetry)
                Resend();
        }
        else if (_connection is { } connection)
        {
            if (_now - connection.LastReceived > _options.Timeout.Ticks)
                Close(NetworkDisconnectReason.TimedOut);
            else if (!connection.Deliver())
                Close(NetworkDisconnectReason.ProtocolError, NetworkDisconnectReason.ProtocolError);
            else
            {
                connection.Update(_now, _options.HeartbeatInterval.Ticks);
                _replication?.Flush(connection);
            }
        }
    }

    public bool TryReceive(out NetworkEvent networkEvent)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _events.TryDequeue(out networkEvent);
    }

    /// <summary>Sends a message to the server.</summary>
    /// <returns>
    /// False when not connected, or when too much reliable data is unacknowledged. Nothing is sent then.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">The message is larger than its delivery allows.</exception>
    public bool Send(ReadOnlySpan<byte> data, NetworkDelivery delivery)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _connection?.Send(data, delivery, _now) ?? false;
    }

    /// <summary>Leaves the server. Unacknowledged reliable messages are not delivered.</summary>
    public void Disconnect()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (State != NetworkClientState.Disconnected)
            Close(NetworkDisconnectReason.ClosedByLocal, NetworkDisconnectReason.ClosedByRemote);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _connection?.SendDisconnect(NetworkDisconnectReason.ClosedByRemote);
        _connection?.Dispose();
        _connection = null;
        Forget();
        State = NetworkClientState.Disconnected;
        _disposed = true;
        _transport?.Dispose();
    }

    private void Resend()
    {
        _nextRetry = _now + RetryInterval;
        _transport!.Send(_step == Step.Auth ? _auth.AsSpan(0, _authLength) : _hello, _server);
    }

    private void Handle(ReadOnlySpan<byte> packet)
    {
        if (State == NetworkClientState.Connecting)
        {
            HandleHandshake(packet);
            return;
        }

        if (_connection is not { } connection)
            return;
        var valid = connection.Receive(packet, _now, out var disconnect);
        if (_connection != connection)
            return;
        if (disconnect is { } reason)
            Close(reason is NetworkDisconnectReason.ServerShutdown or NetworkDisconnectReason.ProtocolError
                ? reason
                : NetworkDisconnectReason.ClosedByRemote);
        else if (!valid)
            Close(NetworkDisconnectReason.ProtocolError, NetworkDisconnectReason.ProtocolError);
    }

    private void HandleHandshake(ReadOnlySpan<byte> packet)
    {
        if (_step == Step.Auth && packet[0] == Wire.Accept)
        {
            Span<byte> payload = stackalloc byte[1];
            if (!_channel!.TryOpen(packet, payload[..0], out _, out _))
            {
                _unverified = true;
                return;
            }
            _connection = new Connection(_transport!, _events, _server, 0, _channel, _options.InitialSequence, _now)
            {
                Replication = _replication,
                Prediction = _prediction,
            };
            _channel = null;
            Forget();
            State = NetworkClientState.Connected;
            _events.Connected(0);
            return;
        }

        if (packet.Length < Wire.DeniedSize || Wire.ReadU64(packet, 1) != _salt)
            return;
        switch (packet[0])
        {
            case Wire.Challenge when _step == Step.Hello && packet.Length == Wire.ChallengeSize:
                _hello[0] = Wire.Response;
                packet[9..].CopyTo(_hello.AsSpan(Wire.CookieOffset));
                KeySchedule.WritePublicKey(_ephemeral!, _hello.AsSpan(Wire.ClientKeyOffset));
                Advance(Step.Response);
                break;
            case Wire.Denied when _step == Step.Hello && packet.Length == Wire.DeniedSize:
                var denial = (NetworkDisconnectReason)packet[9];
                if (denial is NetworkDisconnectReason.ServerFull or NetworkDisconnectReason.VersionMismatch
                    or NetworkDisconnectReason.ConfigurationMismatch or NetworkDisconnectReason.HandshakeFailed)
                    Close(denial);
                break;
            case Wire.ServerHello when _step == Step.Response && packet.Length == Wire.ServerHelloSize:
                HandleServerHello(packet);
                break;
            case Wire.Refused when _step == Step.Auth && packet.Length == Wire.RefusedSize:
                var refusal = (NetworkDisconnectReason)packet[9];
                if (!_keys!.VerifyRefusal(packet[9], packet[Wire.DeniedSize..]))
                    _unverified = true;
                else
                    Close(refusal);
                break;
        }
    }

    private void HandleServerHello(ReadOnlySpan<byte> packet)
    {
        KeySchedule keys;
        try
        {
            using var server = KeySchedule.ReadPublicKey(packet.Slice(Wire.ServerKeyOffset, KeySchedule.PublicKeySize));
            using var peer = server.PublicKey;
            var agreement = KeySchedule.Agree(_ephemeral!, peer);
            byte[] identity = [];
            if (_pinned is not null)
            {
                using var pinned = _pinned.PublicKey;
                identity = KeySchedule.Agree(_ephemeral!, pinned);
            }
            keys = new KeySchedule(_pinnedBytes, _hello, packet[..Wire.ServerHelloTagOffset], agreement, identity);
            CryptographicOperations.ZeroMemory(agreement);
            CryptographicOperations.ZeroMemory(identity);
        }
        catch (CryptographicException)
        {
            _unverified = true;
            return;
        }
        if (!keys.VerifyServerHello(packet[Wire.ServerHelloTagOffset..]))
        {
            keys.Dispose();
            _unverified = true;
            return;
        }

        _keys = keys;
        _ephemeral!.Dispose();
        _ephemeral = null;
        var length = _credential.Length;
        _authLength = Wire.MinAuthSize + length;
        var message = _auth.AsSpan(0, _authLength);
        message[0] = Wire.Auth;
        Wire.WriteU64(message, 1, _salt);
        Wire.WriteU16(message, 9, (ushort)length);
        keys.SealCredential(message[..Wire.AuthHeaderSize], _credential,
            message.Slice(Wire.AuthHeaderSize, length + KeySchedule.TagSize));
        Span<byte> transcript = stackalloc byte[KeySchedule.HashSize];
        _channel = keys.Derive(message[..^KeySchedule.TagSize], _secret, isServer: false, transcript);
        _channel.SealProof(transcript, message[^KeySchedule.TagSize..]);
        Advance(Step.Auth);
    }

    private void DiscardKeys()
    {
        _ephemeral?.Dispose();
        _ephemeral = null;
        _keys?.Dispose();
        _keys = null;
        _channel?.Dispose();
        _channel = null;
    }

    // Clears everything that only a connection attempt needs.
    private void Forget()
    {
        DiscardKeys();
        _pinned?.Dispose();
        _pinned = null;
        _pinnedBytes = [];
        CryptographicOperations.ZeroMemory(_credential);
        CryptographicOperations.ZeroMemory(_secret);
        _credential = [];
    }

    private void Close(NetworkDisconnectReason reason, NetworkDisconnectReason notify = NetworkDisconnectReason.None)
    {
        if (notify != NetworkDisconnectReason.None)
            _connection?.SendDisconnect(notify);
        _connection?.Dispose();
        _connection = null;
        Forget();
        State = NetworkClientState.Disconnected;
        _replication?.Reset();
        _prediction?.Reset();
        _events.Disconnected(0, reason);
    }
}
