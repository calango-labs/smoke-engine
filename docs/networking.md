# Multiplayer networking

`Smoke.Networking` provides server-authoritative multiplayer for co-op and competitive 3D games with up to 16 players. It has three layers, and a game pays only for the ones it creates.

- `NetworkServer` and `NetworkClient` carry unreliable and reliable ordered messages over UDP, or over a [custom transport](#custom-transports).
- `ReplicationServer` and `ReplicationClient` show the server's entities on every client, interpolated.
- `PredictionServer` and `PredictionClient` make the local player respond at once and reconcile it with the server.

The assembly depends on neither the game framework nor physics. It starts no threads. Call it from one thread.

## Shared rules

The game defines one tick of input, the predicted state, and the step that both sides run. Input and state are unmanaged structs copied as raw memory, so both builds must declare them identically.

```csharp
using System.Diagnostics;
using System.Net;
using System.Numerics;
using Smoke.Networking;

public struct Move
{
    public float X;
    public float Z;
}

public struct Body
{
    public Vector3 Position;
}

public sealed class Walking : IPredictionSimulation<Move, Body>
{
    public void Step(ref Body state, in Move input)
    {
        // Input comes from an untrusted client. Validate every value.
        state.Position += new Vector3(Axis(input.X), 0, Axis(input.Z)) * 0.15f;
    }

    public bool Matches(in Body predicted, in Body authoritative) =>
        Vector3.DistanceSquared(predicted.Position, authoritative.Position) < 0.0001f;

    public PredictedPose GetPose(in Body state) => new(state.Position, Quaternion.Identity);

    private static float Axis(float value) => float.IsFinite(value) ? Math.Clamp(value, -1, 1) : 0;
}
```

`Step` must depend only on its arguments and on data both sides share, such as the level. The client repeats it during replay, so do not play sounds or spawn effects there. `Substitute` can be overridden to drop one-shot commands, such as a jump, when the server has to stand in for a missing input.

## Server

```csharp
public static class Server
{
    public static void Run(CancellationToken cancellation)
    {
        var tick = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 30);
        using var server = new NetworkServer(new NetworkOptions { ProtocolId = 0x47414D45 },
            new IPEndPoint(IPAddress.Any, 27015));
        var replication = new ReplicationServer(server);
        var prediction = new PredictionServer<Move, Body>(server, new Walking());
        var players = new Dictionary<int, NetworkEntityId>();

        var clock = Stopwatch.StartNew();
        var next = TimeSpan.Zero;
        while (!cancellation.IsCancellationRequested)
        {
            if (clock.Elapsed < next)
            {
                Thread.Sleep(1);
                continue;
            }
            next += tick; // Missed ticks run back to back.

            server.Update(tick);
            while (server.TryReceive(out var e))
            {
                if (e.Type == NetworkEventType.Connected)
                {
                    prediction.Add(e.ConnectionId, new Body());
                    players[e.ConnectionId] = replication.Spawn(0, default, Quaternion.Identity);
                    // Tell the owner which entity is its own.
                    server.Send(e.ConnectionId, BitConverter.GetBytes(players[e.ConnectionId].Value),
                        NetworkDelivery.ReliableOrdered);
                }
                else if (e.Type == NetworkEventType.Disconnected && players.Remove(e.ConnectionId, out var entity))
                {
                    replication.Despawn(entity);
                }
            }

            prediction.Step();
            foreach (var (connection, entity) in players)
                if (prediction.TryGetState(connection, out var body))
                    replication.SetPose(entity, body.Position, Quaternion.Identity);
            prediction.Send();
            replication.Send();
        }
    }
}
```

Run one iteration for each elapsed tick, as above. A server that runs slower than its clients eventually disconnects them as too fast, so do not pace it with a timer that drops late ticks.

## Client

```csharp
public sealed class Client : IDisposable
{
    private readonly NetworkClient _client = new(new NetworkOptions { ProtocolId = 0x47414D45 });
    private readonly ReplicationClient _replication;
    private readonly PredictionClient<Move, Body> _prediction;
    private readonly List<NetworkEntityId> _entities = [];
    private NetworkEntityId _own;

    public Client(IPEndPoint server)
    {
        // Create both before connecting.
        _replication = new ReplicationClient(_client);
        _prediction = new PredictionClient<Move, Body>(_client, new Walking());
        _client.Connect(server);
    }

    public void Frame(TimeSpan elapsed, Move input)
    {
        _client.Update(elapsed);
        while (_client.TryReceive(out var e))
            if (e.Type == NetworkEventType.Message && e.Data.Length == 4)
                _own = new NetworkEntityId(BitConverter.ToUInt32(e.Data.Span));
        while (_replication.TryReceive(out var change))
        {
            if (change.Type == ReplicationEventType.Spawned)
                _entities.Add(change.Id);
            else
                _entities.Remove(change.Id);
        }

        for (var due = _prediction.Advance(elapsed); due > 0; due--)
            _prediction.Predict(input);

        if (_prediction.TryGetPose(out var position, out var orientation))
            Draw(position, orientation);
        foreach (var id in _entities)
            if (id != _own && _replication.TryGetPose(id, out position, out orientation))
                Draw(position, orientation);
    }

    public void Dispose() => _client.Dispose();

    private static void Draw(Vector3 position, Quaternion orientation) { }
}
```

## Tick order

Server, once per tick:

1. `NetworkServer.Update`, then read `TryReceive`.
2. `PredictionServer.Step` consumes one input per player.
3. Apply the game's own changes with `PredictionServer.SetState`, and copy poses into replication.
4. `PredictionServer.Send` and `ReplicationServer.Send`.

Client, once per frame:

1. `NetworkClient.Update`, which also reconciles the predicted player. Read both `TryReceive` queues.
2. `PredictionClient.Advance`, then `Predict` as many times as it returned. Sample one-shot commands so that a press is used by exactly one tick.
3. Draw `PredictionClient.TryGetPose` for the local player and `ReplicationClient.TryGetPose` for the others.

## Behaviour of prediction

- The server keeps `PredictionOptions.JitterBufferTicks` spare inputs for each player. The client runs its input clock up to 5% fast or slow to keep that level, which also absorbs clock drift.
- A lost input is covered by the copies in later datagrams. If one still does not arrive in time, the server substitutes it and ignores it when it arrives.
- A player whose inputs stop keeps moving for `MaxSubstitutedTicks`, then freezes until they resume.
- A backlog above `MaxBufferedInputs`, left by a stall, is skipped.
- A client that keeps producing inputs faster than the server steps is disconnected. It cannot move faster than the server's clock before that.
- A correction replays the unprocessed inputs and fades out visually. One farther than `SnapDistance` is shown at once.
- The state travels outside replication, so `ReplicationOptions.BytesPerTick` never delays it. It must fit one datagram.

## Custom transports

UDP is the default. To use a relay, an in-process link or another datagram protocol, implement `IDatagramTransport` and pass it to `NetworkServer` or `NetworkClient`. Transport, replication and prediction work unchanged. The contract is in the interface's documentation:

- Datagrams may be lost, duplicated or reordered. No method blocks or throws on network failures.
- The transport carries at least `NetworkOptions.MaxDatagramSize` (1200) bytes. One that declares less is rejected, so split datagrams inside the transport if the link needs it.
- The server or client owns the transport, disposes it and calls it only on its own thread.
- A `NetworkAddress` is up to 32 bytes that only the transport interprets. Each peer keeps the same one.

A relay that knows players by a 64-bit identifier uses `NetworkAddress.FromId(id)`. The client calls `Connect` with the host's address, and the server reads a player's with `TryGetAddress` and `NetworkAddress.TryGetId`. `LocalEndPoint` is null on such a server.

A transport can also wrap another, for example to try a game on a poor link:

```csharp
public sealed class LossyTransport(IDatagramTransport inner, double loss) : IDatagramTransport
{
    public int MaxDatagramSize => inner.MaxDatagramSize;

    public bool TryReceive(Span<byte> buffer, out NetworkAddress from, out int length) =>
        inner.TryReceive(buffer, out from, out length);

    public void Send(ReadOnlySpan<byte> datagram, in NetworkAddress to)
    {
        if (Random.Shared.NextDouble() >= loss)
            inner.Send(datagram, to);
    }

    public void Dispose() => inner.Dispose();
}

public static class Lossy
{
    public static NetworkClient Connect(NetworkOptions options, IPEndPoint server)
    {
        var udp = new UdpDatagramTransport(new IPEndPoint(IPAddress.Any, 0));
        var client = new NetworkClient(options, new LossyTransport(udp, 0.05));
        client.Connect(UdpDatagramTransport.GetAddress(server));
        return client;
    }
}
```

## Settings

`NetworkOptions.ProtocolId` and `ProtocolVersion` must match. Change the version when message formats or simulation rules change. A server also denies a client whose replication or prediction settings differ, with `ConfigurationMismatch`. This covers tick intervals, entity limits, data size, position precision, jitter buffer and the sizes of the input and state types. It does not detect a change of fields that keeps those sizes. Set the same `TickInterval` on replication and prediction unless you schedule them separately.

## Limits

- No encryption, and no authentication of players or servers. Anyone who can read the network can read and forge traffic. Do not send secrets.
- No interest management. Every client receives every entity.
- No lag compensation. The server does not rewind other entities to what a shooter saw.
- No prediction of shared physics objects. Only the local player is predicted, and the others trail by `ReplicationOptions.InterpolationDelay`.
- No matchmaking, NAT traversal or relay. A relay can be used through a custom transport.
