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
/// <remarks>The transport does not encrypt traffic or authenticate the server or the player.</remarks>
public sealed class NetworkClient : IDisposable
{
    private const int MaxDatagramsPerUpdate = 1024;
    private const long RetryInterval = 100 * TimeSpan.TicksPerMillisecond;

    private readonly NetworkOptions _options;
    private readonly EventQueue _events = new();
    private readonly byte[] _receive = new byte[64 * 1024];
    private readonly byte[] _request = new byte[Wire.PaddedRequestSize];
    private readonly IDatagramTransport? _custom; // Null when the client opens UDP sockets itself.
    private IDatagramTransport? _transport;
    private Connection? _connection;
    private NetworkAddress _server;
    private ulong _salt;
    private long _now;
    private long _started;
    private long _nextRetry;
    private bool _disposed;

    /// <summary>Connects over UDP, with a socket opened by <see cref="Connect(IPEndPoint)"/>.</summary>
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
    public void Connect(IPEndPoint server)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (_custom is not (null or UdpDatagramTransport))
            throw new InvalidOperationException("Connect with a NetworkAddress when the client uses another transport.");
        ThrowIfCannotConnect();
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
    public void Connect(NetworkAddress server)
    {
        if (_custom is null)
            throw new InvalidOperationException("Create the client with a transport to connect to a NetworkAddress.");
        if (server.Length == 0)
            throw new ArgumentException("The address identifies no peer.", nameof(server));
        ThrowIfCannotConnect();
        Start(server);
    }

    private void ThrowIfCannotConnect()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (State != NetworkClientState.Disconnected)
            throw new InvalidOperationException("Disconnect before connecting again.");
    }

    private void Start(NetworkAddress server)
    {
        _replication?.Reset();
        _prediction?.Reset();
        _server = server;
        _salt = Wire.ReadU64(RandomNumberGenerator.GetBytes(8), 0);
        Array.Clear(_request);
        _request[0] = Wire.ConnectRequest;
        Wire.WriteU32(_request, 1, _options.ProtocolId);
        Wire.WriteU16(_request, 5, _options.ProtocolVersion);
        Wire.WriteU64(_request, 7, _salt);
        Wire.WriteU32(_request, Wire.ReplicationSignatureOffset, _replication?.Signature ?? 0);
        Wire.WriteU32(_request, Wire.PredictionSignatureOffset, _prediction?.Signature ?? 0);
        State = NetworkClientState.Connecting;
        _started = _now;
        SendRequest();
    }

    /// <summary>Receives pending datagrams, detects a silent server and sends what is due.</summary>
    /// <param name="elapsed">The time since the previous call.</param>
    public void Update(TimeSpan elapsed)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(elapsed, TimeSpan.Zero);
        _now += elapsed.Ticks;
        _replication?.Advance(elapsed);
        for (var i = 0; i < MaxDatagramsPerUpdate && State != NetworkClientState.Disconnected &&
             _transport!.TryReceive(_receive, out var from, out var length); i++)
            if (length is > 0 and <= Wire.MaxDatagramSize && from == _server)
                Handle(_receive.AsSpan(0, length));

        if (State == NetworkClientState.Connecting)
        {
            if (_now - _started > _options.Timeout.Ticks)
                Close(NetworkDisconnectReason.TimedOut);
            else if (_now >= _nextRetry)
                SendRequest();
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
        _connection = null;
        State = NetworkClientState.Disconnected;
        _disposed = true;
        _transport?.Dispose();
    }

    private void SendRequest()
    {
        _nextRetry = _now + RetryInterval;
        _transport!.Send(_request, _server);
    }

    private void Handle(ReadOnlySpan<byte> packet)
    {
        if (State == NetworkClientState.Connecting)
        {
            switch (packet[0])
            {
                case Wire.Challenge when packet.Length == Wire.ChallengeSize && Wire.ReadU64(packet, 1) == _salt
                    && _request[0] == Wire.ConnectRequest:
                    _request[0] = Wire.ChallengeResponse;
                    Wire.WriteU64(_request, 15, Wire.ReadU64(packet, 9));
                    SendRequest();
                    break;
                case Wire.Denied when packet.Length == Wire.DeniedSize && Wire.ReadU64(packet, 1) == _salt:
                    var denial = (NetworkDisconnectReason)packet[9];
                    if (denial is NetworkDisconnectReason.ServerFull or NetworkDisconnectReason.VersionMismatch
                        or NetworkDisconnectReason.ConfigurationMismatch)
                        Close(denial);
                    break;
                case Wire.Accept when packet.Length == Wire.AcceptSize && Wire.ReadU64(packet, 9) == _salt:
                    _connection = new Connection(_transport!, _events, _server, 0, Wire.ReadU64(packet, 1),
                        _options.InitialSequence, _now)
                    {
                        Replication = _replication,
                        Prediction = _prediction,
                    };
                    State = NetworkClientState.Connected;
                    _events.Connected(0);
                    break;
            }
            return;
        }

        if (_connection is not { } connection || packet.Length < 9 || Wire.ReadU64(packet, 1) != connection.Token)
            return;
        if (packet[0] == Wire.Disconnect)
        {
            if (packet.Length == Wire.DisconnectSize)
            {
                var reason = (NetworkDisconnectReason)packet[9];
                Close(reason is NetworkDisconnectReason.ServerShutdown or NetworkDisconnectReason.ProtocolError
                    ? reason
                    : NetworkDisconnectReason.ClosedByRemote);
            }
        }
        else if (!connection.Receive(packet, _now))
        {
            Close(NetworkDisconnectReason.ProtocolError, NetworkDisconnectReason.ProtocolError);
        }
    }

    private void Close(NetworkDisconnectReason reason, NetworkDisconnectReason notify = NetworkDisconnectReason.None)
    {
        if (notify != NetworkDisconnectReason.None)
            _connection?.SendDisconnect(notify);
        _connection = null;
        State = NetworkClientState.Disconnected;
        _replication?.Reset();
        _prediction?.Reset();
        _events.Disconnected(0, reason);
    }
}
