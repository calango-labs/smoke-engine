# Multiplayer networking

`Smoke.Networking` provides server-authoritative multiplayer for co-op and competitive 3D games with up to 16 players. Traffic is always [encrypted](#security), and the server decides [who joins](#authentication). It has three layers, and a game pays only for the ones it creates.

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

## Security

Every connection is encrypted. There is no plaintext mode. What the two sides know about each other decides what an attacker can do:

| The client has | A passive eavesdropper | An active man in the middle |
| --- | --- | --- |
| Nothing | Learns nothing of the content | **Can pose as the server to the client, and as a client to the server, and read and change everything** |
| The server's public key | Learns nothing | Cannot pose as the server. The connection fails |
| A connect token and its secret | Learns nothing | Cannot pose as either side. The connection fails |

### Authentication

Without an authenticator a server accepts everyone who knows the protocol. With one, a client sends credential bytes, encrypted, and the server accepts or refuses them and learns a `NetworkPlayer`.

The provided implementation is a connect token in the style of netcode.io. The backend signs the player in by its own means, then issues a token with a key that it shares with the game server. The player receives the token and a secret over HTTPS.

```csharp
public static class Backend
{
    // The 32 byte key is random, secret and different for each game server.
    public static (byte[] Token, byte[] Secret) Join(byte[] sharedKey, ulong playerId)
    {
        var credentials = ConnectToken.Issue(sharedKey, protocolId: 0x47414D45, playerId,
            DateTimeOffset.UtcNow.AddSeconds(60), userData: "red team"u8);
        return (credentials.Data.ToArray(), credentials.Secret.ToArray()); // Send only over HTTPS.
    }
}

public static class SecureSession
{
    public static void Serve(NetworkOptions options, byte[] sharedKey, byte[] serverKeyPkcs8)
    {
        using var tokens = new ConnectTokenAuthenticator(sharedKey, options.ProtocolId);
        using var key = NetworkServerKey.ImportPkcs8(serverKeyPkcs8);
        using var server = new NetworkServer(options, new IPEndPoint(IPAddress.Any, 27015), tokens, key);
        server.Update(TimeSpan.Zero);
        while (server.TryReceive(out var e))
            if (e.Type == NetworkEventType.Connected && server.TryGetPlayer(e.ConnectionId, out var player))
                Console.WriteLine($"{player.Id} joined.");
    }

    // The public key ships with the game, or comes from the backend with the token.
    public static void Join(NetworkClient client, IPEndPoint server, byte[] token, byte[] secret, byte[] publicKey) =>
        client.Connect(server, new ConnectCredentials { Data = token, Secret = secret, ServerPublicKey = publicKey });
}
```

Create a server key once with `NetworkServerKey.Create`, keep `ExportPkcs8` as a secret of the server and give `PublicKey` to clients.

A token works once, until it expires, on the server that holds its key. Ask the backend for a new one to reconnect. The client's secret never crosses the game connection. A scheme of your own must also use a random one: a man in the middle whom a pinned key does not stop can test guesses at a weak secret against the client's proof. It is mixed into the connection's keys, so a stolen or intercepted token is useless without it. The authenticator records a token only after the client proves that it holds the secret, so failed attempts do not use it up. `ConnectTokenAuthenticator` remembers used tokens until they expire. While its memory, set by `capacity`, is full, it refuses new tokens rather than forget one.

Implement `INetworkAuthenticator` for other schemes. Check the credential in `TryAuthenticate`, write the client's secret if there is one, and record single use in `Admit`. Both run on the server's thread and must not block, so verify signatures locally instead of calling a service. A credential that is valid by itself, such as a password or a platform session ticket, is readable by a man in the middle unless the client pins the server key.

A connect fails with `AuthenticationFailed` when the server refuses the credential or the secrets differ, and with `HandshakeFailed` when the peer cannot prove it derived the same keys: an altered handshake, or a server without the expected key. Some alterations only look like loss and end in `TimedOut`.

### Protocol

Suite 1 of handshake version 1 is ECDH over NIST P-256, HKDF with SHA-256, and AES-256-GCM with 16 byte tags. Integers are little endian. The first byte of a datagram is its type. The construction follows Noise NKpsk with key confirmation, a stateless cookie as in DTLS, and connect tokens as in netcode.io. It is not wire compatible with any of them.

| Message | Direction | Content after the type | Size |
| --- | --- | --- | --- |
| 1 Hello | client | protocol id u32, handshake version u8, suite u8, flags u8, game version u16, salt u64, replication signature u32, prediction signature u32, cookie (16, zero), client key (64, zero) | 106 |
| 2 Challenge | server | salt, cookie (16) | 25 |
| 3 Response | client | as Hello, with the cookie and the client's ephemeral key | 106 |
| 4 ServerHello | server | salt, server's ephemeral key (64), tag (16) | 89 |
| 5 Auth | client | salt, credential length u16, sealed credential, proof tag (16) | 43 + credential |
| 8 Accept | server | a connected datagram with no payload | 25 |
| 6 Denied | server | salt, reason u8 | 10 |
| 7 Refused | server | salt, reason u8, tag (16) | 26 |

- A key on the wire is the X then the Y coordinate, 32 bytes each. A point off the curve is dropped.
- Flag bit 0 says that the client pins the server's long-term key.
- The cookie is the first 16 bytes of HMAC-SHA256, under a random key of the server, over the address, the salt and a time bucket as long as the timeout. The current and previous buckets are accepted. Until a client returns it, the server keeps nothing and does no public key work.
- Replies to a Hello are at most 25 bytes, and to a Response 89, both smaller than what they answer.

Key schedule, where `||` concatenates, `DH(a, B)` is SHA-256 of the X coordinate of the shared point, `e` and `E` are the client's and server's ephemeral keys and `S` the server's long-term key:

```text
h0  = SHA256("Smoke.Net handshake 1" || S)                        S only when flag bit 0 is set
h1  = SHA256(h0 || Response)                                      the whole datagram
h2  = SHA256(h1 || ServerHello without its tag)
ikm = DH(e, E) || DH(e, S)                                        the second part only when flag bit 0 is set
hs  = HKDF-Extract(salt = h2, ikm)
ks  = HKDF-Expand(hs, "server handshake", 32)
kc  = HKDF-Expand(hs, "client handshake", 32)

ServerHello tag = AES-GCM(ks, nonce 0, plaintext empty, aad = h2)
h3  = SHA256(h2 || ServerHello tag)
sealed credential = AES-GCM(kc, nonce 0, credential, aad = h3 || Auth[0..11])
Refused tag = AES-GCM(ks, nonce 1, plaintext empty, aad = h3 || reason)

h4     = SHA256(h3 || Auth without its proof tag)
master = HKDF-Extract(salt = h4, hs || secret)                    secret is 32 zero bytes when there is none
c2s    = HKDF-Expand(master, "client to server", 32)
s2c    = HKDF-Expand(master, "server to client", 32)
proof tag = AES-GCM(c2s, nonce 0, plaintext empty, aad = h4)
```

The Hello and Challenge are not in the transcript. The Response repeats every field of the Hello and carries the cookie, so altering either side's view of them changes the keys or gets no answer. The handshake version, suite, game version, protocol id, settings signatures, salt, flags and both ephemeral keys are therefore bound to the keys, and a downgrade fails.

A connected datagram is `type u8, counter u64, ciphertext, tag (16)`. The nonce is four zero bytes and the counter. The type and counter are the associated data. Each direction has its own key and counter, which grows with every datagram sealed, including retransmissions and repeated disconnects; the client's proof takes its counter 0. A receiver accepts a counter once, and no counter 1024 or more behind the newest. A datagram that fails either check is dropped without effect. A repeated ServerHello, Auth or Refused is sent byte for byte as before, and a repeated Accept is sealed again with a new counter, so no nonce seals two plaintexts.

The token is `format u8 (1), id (16, random), expiry i64 (Unix ms), ciphertext, tag (16)`. The ciphertext holds the player id u64, the secret (32) and the user data. Its key is `HKDF-SHA256(ikm = shared key, salt = id, info = "Smoke.Net connect token 1")`, its nonce zero, and its associated data the first 25 bytes followed by the protocol id u32.

The server keeps one handshake for each address and at most `max(32, 2 * MaxClients)`, replacing the oldest, and forgets each after the timeout. In one `Update` it does at most four key exchanges, and one for each address. After four Auth messages of a handshake fail to decrypt, it ignores that handshake's Auth. A client that has a Challenge and gets no further for half the timeout starts over with a new salt and ephemeral key.

New primitives, including a post-quantum or hybrid key exchange, get a new suite byte. A post-quantum key is larger than these messages, so that suite also changes their layout and needs a new handshake version.

### Not protected

- **Man in the middle without a pinned key or a token secret**, as above.
- **Denial of service.** An attacker on the path can drop or alter datagrams. One with a few real addresses can use up the key exchanges of each update or the handshake slots and delay joins. Denied messages are not authenticated: an attacker who sees a client's Hello can make the connect fail. A flood of datagrams still costs receive time. Rate limit at the network edge.
- **Floods from a connected client or its address.** Each connection has a share of the events waiting for `TryReceive` (an equal part, at least 64 events and 256 KiB of buffers) and, on a server, of each update's datagrams (an equal part of 2048, at least 64). Beyond them unreliable messages are dropped and reliable ones wait. The socket's receive buffer and the 8192 datagrams a server reads in one update remain shared, so a fast enough sender still delays or loses the others' datagrams. Whoever can spoof a client's address can use up its share, and after 64 datagrams of a connection fail to decrypt in one update the rest of that update's are dropped unread. The connection is not closed, but times out if this never stops.
- **Traffic analysis.** Addresses, sizes, timing, message types and counters are visible. The Hello shows the game and its versions.
- **Endpoints.** A modified client holds its own keys and can send anything, so validate input. Encryption is no anti-cheat.
- **Stolen secrets.** Whoever has the shared key can issue tokens. Whoever has a token and its secret can join once, as that player, before it expires. Whoever has the server key can pose as the server to clients that pin it, but cannot decrypt recorded connections, because each uses ephemeral keys.
- **Replay of a token after a restart.** Used tokens are held in memory. A restarted server, or a second one with the same shared key, accepts an unexpired token again. Keep lifetimes short and keys separate.
- **Future quantum computers** could decrypt recorded traffic. The token secret, sent over HTTPS, would add protection only as long as that channel holds.
- **No rekeying** within a connection, and no certificate chains, key rotation or revocation for the server key.
- Keys are cleared when their connection ends as far as .NET allows. Copies that the runtime or the operating system made are not.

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

`NetworkOptions.ProtocolId` and `ProtocolVersion` must match. A server ignores another protocol and denies another version. Change the version when message formats or simulation rules change. A server also denies a client whose replication or prediction settings differ, with `ConfigurationMismatch`. This covers tick intervals, entity limits, data size, position precision, jitter buffer and the sizes of the input and state types. It does not detect a change of fields that keeps those sizes. Set the same `TickInterval` on replication and prediction unless you schedule them separately.

## Limits

- No account system. [Authentication](#authentication) checks what a backend issued. See also [what is not protected](#not-protected).
- No interest management. Every client receives every entity.
- No lag compensation. The server does not rewind other entities to what a shooter saw.
- No prediction of shared physics objects. Only the local player is predicted, and the others trail by `ReplicationOptions.InterpolationDelay`.
- No matchmaking, NAT traversal or relay. A relay can be used through a custom transport.
