using System.Security.Cryptography;
using Xunit;

namespace Smoke.Networking.Tests;

public sealed class SecurityTests
{
    private const uint ProtocolId = 0x534D4F4B;
    private static readonly byte[] BackendKey = RandomNumberGenerator.GetBytes(ConnectToken.KeySize);

    private static ConnectCredentials Token(Clock clock, ulong playerId = 7, TimeSpan? lifetime = null,
        ReadOnlyMemory<byte> serverPublicKey = default, byte[]? key = null, uint protocolId = ProtocolId) =>
        ConnectToken.Issue(key ?? BackendKey, protocolId, playerId, clock.GetUtcNow() + (lifetime ?? TimeSpan.FromMinutes(1)),
            [1, 2, 3], serverPublicKey);

    private static ConnectTokenAuthenticator Tokens(Clock clock, int capacity = 64) =>
        new(BackendKey, ProtocolId, capacity, clock);

    private static NetworkDisconnectReason Refusal(TestSession session, ConnectCredentials? credentials)
    {
        var client = session.AddClient(credentials: credentials);
        var events = session.ClientEvents[^1];
        session.RunUntil(() => events.Count > 0);
        Assert.NotEqual(NetworkClientState.Connected, client.State);
        return events[0].Reason;
    }

    private static void Accepts(TestSession session, ConnectCredentials? credentials)
    {
        var client = session.AddClient(credentials: credentials);
        session.RunUntil(() => client.State != NetworkClientState.Connecting);
        Assert.Equal(NetworkClientState.Connected, client.State);
    }

    [Fact]
    public void ATokenIdentifiesThePlayerAndIsAcceptedOnce()
    {
        var clock = new Clock();
        using var tokens = Tokens(clock);
        using var session = new TestSession(authenticator: tokens);
        var credentials = Token(clock, playerId: 42);

        Accepts(session, credentials);
        Assert.True(session.Server.TryGetPlayer(0, out var player));
        Assert.Equal(42UL, player.Id);
        Assert.Equal([1, 2, 3], player.Data.ToArray());
        Assert.False(session.Server.TryGetPlayer(1, out _));
        // Neither the token nor the secret crosses the link in the clear.
        foreach (var (_, _, data) in session.Network.Sent)
        {
            Assert.Equal(-1, data.AsSpan().IndexOf(credentials.Data.Span[1..17]));
            Assert.Equal(-1, data.AsSpan().IndexOf(credentials.Secret.Span[..8]));
        }

        Assert.Equal(NetworkDisconnectReason.AuthenticationFailed, Refusal(session, credentials));
        session.Clients[0].Disconnect();
        session.Run(2);
        Assert.Equal(NetworkDisconnectReason.AuthenticationFailed, Refusal(session, credentials));
        Accepts(session, Token(clock));
    }

    [Fact]
    public void BadTokensAreRefused()
    {
        var clock = new Clock();
        using var tokens = Tokens(clock);
        using var session = new TestSession(authenticator: tokens);

        var expired = Token(clock, lifetime: TimeSpan.FromSeconds(30));
        var valid = Token(clock, lifetime: TimeSpan.FromHours(1));
        clock.Advance(TimeSpan.FromSeconds(31));
        var bad = new List<ConnectCredentials?>
        {
            null,
            expired,
            Token(clock, key: RandomNumberGenerator.GetBytes(32)),
            Token(clock, protocolId: ProtocolId + 1),
            new() { Data = valid.Data, Secret = RandomNumberGenerator.GetBytes(32) }, // A stolen token without its secret.
            new() { Data = valid.Data },
        };
        // Every byte of a token is authenticated.
        for (var i = 0; i < valid.Data.Length; i++)
        {
            var forged = valid.Data.ToArray();
            forged[i] ^= 1;
            Assert.False(tokens.TryAuthenticate(forged, new byte[32], out _), $"Byte {i}.");
        }
        foreach (var length in new[] { 0, 1, 40, valid.Data.Length - 1, 1024 })
        {
            var forged = new byte[length];
            valid.Data.Span[..Math.Min(length, valid.Data.Length)].CopyTo(forged);
            bad.Add(new() { Data = forged, Secret = valid.Secret });
        }

        foreach (var credentials in bad)
            Assert.Equal(NetworkDisconnectReason.AuthenticationFailed, Refusal(session, credentials));
        Assert.Equal(0, session.Server.ConnectionCount);
        Accepts(session, valid); // The failed attempts did not use it up.
    }

    [Fact]
    public void AFullTokenMemoryRefusesRatherThanForgets()
    {
        var clock = new Clock();
        using var tokens = Tokens(clock, capacity: 2);
        var first = Token(clock, lifetime: TimeSpan.FromSeconds(10)).Data.Span.ToArray();
        var second = Token(clock, lifetime: TimeSpan.FromSeconds(100)).Data.Span.ToArray();
        var third = Token(clock, lifetime: TimeSpan.FromSeconds(100)).Data.Span.ToArray();

        Assert.True(tokens.Admit(first));
        Assert.True(tokens.Admit(second));
        Assert.False(tokens.Admit(third));
        Assert.False(tokens.Admit(first));

        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.True(tokens.Admit(third)); // The expired one made room.
        Assert.False(tokens.Admit(second));

        clock.Advance(TimeSpan.FromSeconds(-11)); // A clock set back does not revive the forgotten token.
        Assert.False(tokens.Admit(first));
        Assert.False(tokens.TryAuthenticate(first, new byte[32], out _));
    }

    [Fact]
    public void AClientThatPinsTheServerKeyRejectsAnImpostor()
    {
        using var identity = NetworkServerKey.Create();
        using var other = NetworkServerKey.Create();
        using var restored = NetworkServerKey.ImportPkcs8(identity.ExportPkcs8());
        Assert.Equal(identity.PublicKey.ToArray(), restored.PublicKey.ToArray());
        var pinned = new ConnectCredentials { ServerPublicKey = identity.PublicKey };

        using (var real = new TestSession(key: restored))
        {
            Accepts(real, pinned);
            Accepts(real, null); // Pinning is the client's choice.
        }
        using (var impostor = new TestSession(key: other))
            Assert.Equal(NetworkDisconnectReason.HandshakeFailed, Refusal(impostor, pinned));
        using (var keyless = new TestSession())
            Assert.Equal(NetworkDisconnectReason.HandshakeFailed, Refusal(keyless, pinned));
    }

    [Fact]
    public void WithoutPinningOrASecretAnImpostorIsAccepted()
    {
        // The documented limit: only passive eavesdropping is prevented.
        using var impostor = new TestSession();
        Accepts(impostor, new() { Data = new byte[] { 1 } });
    }

    [Fact]
    public void AnImpostorThatReadsATokenCanNeitherPoseAsTheServerNorUseIt()
    {
        var clock = new Clock();
        var thief = new Thief();
        using var impostor = new TestSession(authenticator: thief);
        var credentials = Token(clock);

        Assert.Equal(NetworkDisconnectReason.AuthenticationFailed, Refusal(impostor, credentials));
        Assert.Equal(credentials.Data.ToArray(), thief.Credential);

        using var tokens = Tokens(clock);
        using var real = new TestSession(authenticator: tokens);
        var stolen = new ConnectCredentials { Data = thief.Credential, Secret = new byte[32] };
        Assert.Equal(NetworkDisconnectReason.AuthenticationFailed, Refusal(real, stolen));
        Accepts(real, credentials);
    }

    [Theory]
    [InlineData(Wire.Hello)]
    [InlineData(Wire.Challenge)]
    [InlineData(Wire.Response)]
    [InlineData(Wire.ServerHello)]
    [InlineData(Wire.Auth)]
    [InlineData(Wire.Accept)]
    public void AlteringAnyByteOfAHandshakeMessagePreventsTheConnection(byte type)
    {
        var clock = new Clock();
        using var identity = NetworkServerKey.Create();
        using var tokens = Tokens(clock, capacity: 4096);
        var options = new NetworkOptions { ProtocolId = ProtocolId, Timeout = TimeSpan.FromMilliseconds(600) };
        var length = 0;
        for (var offset = 0; offset == 0 || offset < length; offset++)
        {
            using var session = new TestSession(options, authenticator: tokens, key: identity);
            session.Network.Tamper = data =>
            {
                if (data[0] != type)
                    return data;
                length = data.Length;
                data[offset] ^= 1;
                return data;
            };
            var client = session.AddClient(credentials: Token(clock, serverPublicKey: identity.PublicKey));
            session.Run(80);

            // The connection depends on nothing in a hello: the response repeats it. With a server key and no replication
            // or prediction, the flags, the signatures and the zeros after them change no answer.
            var ignored = type == Wire.Hello && (offset == Wire.FlagsOffset || offset >= Wire.ReplicationSignatureOffset);
            Assert.True(ignored == (client.State == NetworkClientState.Connected), $"Type {type}, byte {offset}.");
        }
        Assert.True(length > 0);
    }

    [Theory]
    [InlineData(Wire.Hello)]
    [InlineData(Wire.Challenge)]
    [InlineData(Wire.Response)]
    [InlineData(Wire.ServerHello)]
    [InlineData(Wire.Auth)]
    [InlineData(Wire.Accept)]
    public void AHandshakeRecoversFromOneAlteredOrLostMessage(byte type)
    {
        var clock = new Clock();
        using var tokens = Tokens(clock);
        foreach (var lose in new[] { false, true })
        {
            using var session = new TestSession(authenticator: tokens);
            var done = false;
            session.Network.Tamper = data =>
            {
                if (data[0] != type || done)
                    return data;
                done = true;
                if (lose)
                    return [0];
                // The last byte of an Auth is the proof, which the server answers with a refusal.
                data[type == Wire.Auth ? Wire.AuthHeaderSize : data.Length - 1] ^= 1;
                return data;
            };
            Accepts(session, Token(clock));
            Assert.True(done);
            Assert.Equal(1, session.Server.ConnectionCount);
        }
    }

    [Fact]
    public void ADowngradeFailsTheConnect()
    {
        // Every message the client sends is rewritten to claim no pinning, so the server leaves its key out.
        using var identity = NetworkServerKey.Create();
        using var session = new TestSession(key: identity);
        session.Network.Tamper = data =>
        {
            if (data[0] is Wire.Hello or Wire.Response)
                data[Wire.FlagsOffset] = 0;
            return data;
        };
        Assert.Equal(NetworkDisconnectReason.HandshakeFailed,
            Refusal(session, new() { ServerPublicKey = identity.PublicKey }));
        Assert.Equal(0, session.Server.ConnectionCount);
    }

    [Fact]
    public void AlteredReplayedAndForgedDatagramsChangeNothing()
    {
        using var session = new TestSession();
        var client = session.Connect();
        client.Send([1, 2, 3], NetworkDelivery.Unreliable);
        client.Send([4, 5, 6], NetworkDelivery.ReliableOrdered);
        session.Server.Send(0, [7], NetworkDelivery.Unreliable);
        session.Run(50);
        client.Disconnect();
        var captured = session.Network.Sent.Where(p => p.Data[0] >= Wire.Accept).ToArray();
        Assert.Contains(captured, p => p.Data[0] == Wire.Disconnect);

        // A second connection from the same address, so the first one's datagrams come from the right place.
        session.Run(2);
        client.Connect(session.ServerAddress);
        session.RunUntil(() => client.State == NetworkClientState.Connected);
        session.Run(5);
        var current = session.Network.Sent.Skip(session.Network.Sent.FindLastIndex(p => p.Data[0] == Wire.Accept) + 1).ToArray();
        var events = (session.ServerEvents.Count, session.ClientEvents[0].Count);

        foreach (var (from, to, data) in captured.Concat(current))
        {
            session.Network.Inject(from, to, data); // Replayed.
            for (var i = 0; i < data.Length; i++)
            {
                var altered = data.ToArray();
                altered[i] ^= 0x80;
                session.Network.Inject(from, to, altered);
            }
            session.Network.Inject(from, to, data.AsSpan(0, data.Length - 1));
        }
        session.Run(5);

        Assert.Equal(events, (session.ServerEvents.Count, session.ClientEvents[0].Count));
        Assert.Equal(1, session.Server.ConnectionCount);
        Assert.Equal(NetworkClientState.Connected, client.State);
    }

    [Fact]
    public void NoCounterIsUsedTwiceUnderAKey()
    {
        using var session = new TestSession();
        session.Network.Loss = .3;
        session.Network.Duplication = .2;
        var client = session.Connect();
        for (var i = 0; i < 200; i++)
        {
            client.Send(new byte[3000], NetworkDelivery.ReliableOrdered);
            session.Server.Send(0, [1], NetworkDelivery.ReliableOrdered);
            session.Run();
        }
        client.Disconnect();

        var connected = session.Network.Sent.Where(p => p.Data[0] >= Wire.Accept).ToArray();
        foreach (var direction in connected.GroupBy(p => p.From))
        {
            var counters = direction.Select(p => BitConverter.ToUInt64(p.Data, 1)).ToArray();
            Assert.Equal(counters.Length, counters.Distinct().Count());
        }
        // The handshake repeats its messages byte for byte.
        foreach (var type in new[] { Wire.ServerHello, Wire.Auth })
            Assert.Single(session.Network.Sent.Where(p => p.Data[0] == type).Select(p => Convert.ToHexString(p.Data)).Distinct());
    }

    [Fact]
    public void TheReplayWindowAcceptsEachCounterOnce()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var sender = new SecureChannel(new AesGcm(key, 16), new AesGcm(key, 16));
        using var receiver = new SecureChannel(new AesGcm(key, 16), new AesGcm(key, 16));
        var datagrams = Enumerable.Range(0, 3000).Select(_ =>
        {
            var datagram = new byte[Wire.Overhead];
            sender.Seal(Wire.Ping, default, datagram);
            return datagram;
        }).ToArray();
        bool Open(int index) => receiver.TryOpen(datagrams[index], [], out _, out _);

        Assert.True(Open(5));
        Assert.True(Open(0));
        Assert.False(Open(5));
        Assert.True(Open(1500));
        Assert.False(Open(1500 - SecureChannel.ReplayWindow)); // Too old to tell.
        Assert.True(Open(1501 - SecureChannel.ReplayWindow));
        Assert.True(Open(1499));
        Assert.True(Open(2999));
        Assert.False(Open(1499));
        Assert.True(Open(2998));
        Assert.True(Open(2999 - SecureChannel.ReplayWindow + 1));
    }

    [Fact]
    public void KeyExchangesInOneUpdateAreBounded()
    {
        using var session = new TestSession();
        var clients = Enumerable.Range(0, 12).Select(_ => session.AddClient()).ToArray();
        session.Run(3);
        var batches = new List<int>();
        for (var i = 0; i < 40; i++)
        {
            var before = session.Network.Sent.Count;
            session.Run();
            batches.Add(session.Network.Sent.Skip(before).Count(p => p.Data[0] == Wire.ServerHello));
        }

        Assert.InRange(batches.Max(), 1, 4);
        session.RunUntil(() => clients.All(c => c.State == NetworkClientState.Connected));
    }

    [Fact]
    public void RandomKeysAndHandshakeNoiseAreIgnored()
    {
        using var identity = NetworkServerKey.Create();
        using var session = new TestSession(key: identity);
        var client = session.AddClient(credentials: new() { ServerPublicKey = identity.PublicKey });
        session.RunUntil(() => client.State == NetworkClientState.Connected);
        var response = session.Network.Sent.Last(p => p.Data[0] == Wire.Response);
        var auth = session.Network.Sent.Last(p => p.Data[0] == Wire.Auth);
        client.Disconnect();
        session.Run(2);
        var random = new Random(5);

        // The cookie is still good, so these reach the key exchange with points that are not on the curve.
        for (var i = 0; i < 200; i++)
        {
            var data = response.Data.ToArray();
            random.NextBytes(data.AsSpan(Wire.ClientKeyOffset));
            if (i == 0)
                Array.Clear(data, Wire.ClientKeyOffset, KeySchedule.PublicKeySize);
            session.Network.Inject(response.From, response.To, data);
            var noise = new byte[random.Next(Wire.MinAuthSize, Wire.MaxAuthSize + 1)];
            random.NextBytes(noise);
            auth.Data.AsSpan(0, Wire.AuthHeaderSize).CopyTo(noise);
            session.Network.Inject(auth.From, auth.To, noise);
            if (i % 2 == 0)
                session.Run();
        }
        session.Run(5);

        Assert.Equal(0, session.Server.ConnectionCount);
        client.Connect(session.ServerAddress);
        session.RunUntil(() => client.State == NetworkClientState.Connected);
    }

    [Fact]
    public void ThePinnedKeyIsPartOfTheTranscript()
    {
        var hello = new byte[Wire.HelloSize];
        var serverHello = new byte[Wire.ServerHelloTagOffset];
        var agreement = new byte[32];
        var tag = new byte[KeySchedule.TagSize];
        var pinned = new byte[KeySchedule.PublicKeySize];
        using var server = new KeySchedule(pinned, hello, serverHello, agreement, agreement);
        server.SealServerHello(tag);
        var other = pinned.ToArray();
        other[0] = 1;

        using var same = new KeySchedule(pinned, hello, serverHello, agreement, agreement);
        using var different = new KeySchedule(other, hello, serverHello, agreement, agreement);
        Assert.True(same.VerifyServerHello(tag));
        Assert.False(different.VerifyServerHello(tag));
    }

    [Fact]
    public void CredentialsAreChecked()
    {
        var options = new NetworkOptions { ProtocolId = ProtocolId };
        using var client = new NetworkClient(options);
        var server = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 9);

        Assert.Throws<ArgumentException>(() => client.Connect(server, new() { Data = new byte[1025] }));
        Assert.Throws<ArgumentException>(() => client.Connect(server, new() { Secret = new byte[31] }));
        Assert.Throws<ArgumentException>(() => client.Connect(server, new() { ServerPublicKey = new byte[63] }));
        Assert.Throws<ArgumentException>(() => client.Connect(server, new() { ServerPublicKey = new byte[64] }));
        Assert.Throws<ArgumentException>(() => ConnectToken.Issue(new byte[16], ProtocolId, 1, DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentException>(() => new ConnectTokenAuthenticator(new byte[16], ProtocolId));
        Assert.Equal(NetworkClientState.Disconnected, client.State);
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public void Advance(TimeSpan elapsed) => _now += elapsed;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    /// <summary>An impostor's authenticator: it keeps what clients send and lets them all in.</summary>
    private sealed class Thief : INetworkAuthenticator
    {
        public byte[] Credential { get; private set; } = [];

        public bool TryAuthenticate(ReadOnlySpan<byte> credential, Span<byte> secret, out NetworkPlayer player)
        {
            Credential = credential.ToArray();
            player = default;
            return true;
        }
    }
}
