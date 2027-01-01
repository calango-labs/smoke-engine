using Xunit;

namespace Smoke.Networking.Tests;

public sealed class ConnectionTests
{
    [Fact]
    public void HandshakeAndDisconnectSurviveALossyLink()
    {
        for (var seed = 0; seed < 20; seed++)
        {
            using var session = new TestSession(seed: seed);
            session.Network.Loss = .4;
            session.Network.Duplication = .3;
            session.Network.Jitter = TimeSpan.FromMilliseconds(100);
            var client = session.Connect();
            session.Network.Loss = 0;
            client.Disconnect();
            session.Run(1000);

            Assert.Equal(0, session.Server.ConnectionCount);
            Assert.Equal([NetworkEventType.Connected, NetworkEventType.Disconnected], session.ServerEvents.Select(e => e.Type));
            Assert.Equal(NetworkDisconnectReason.ClosedByRemote, session.ServerEvents[1].Reason);
            Assert.Equal(NetworkDisconnectReason.ClosedByLocal, session.ClientEvents[0][^1].Reason);
        }
    }

    [Fact]
    public void ServerCanRemoveAClientAndShutDown()
    {
        using var session = new TestSession();
        var first = session.Connect();
        var second = session.Connect();

        Assert.True(session.Server.Disconnect(0));
        Assert.False(session.Server.Disconnect(0));
        Assert.False(session.Server.Send(0, [1], NetworkDelivery.ReliableOrdered));
        session.Run(2);
        Assert.Equal(NetworkDisconnectReason.ClosedByRemote, session.ClientEvents[0][^1].Reason);
        Assert.False(first.Send([1], NetworkDelivery.Unreliable));

        session.Server.Dispose();
        session.Network.Advance(TestSession.Step);
        second.Update(TestSession.Step);
        NetworkEvent last = default;
        while (second.TryReceive(out var e))
            last = e;
        Assert.Equal(NetworkDisconnectReason.ServerShutdown, last.Reason);
    }

    [Fact]
    public void SilentPeersTimeOut()
    {
        using var session = new TestSession();
        var client = session.Connect();
        session.Run(1000); // Heartbeats keep an idle connection open.
        Assert.Equal(NetworkClientState.Connected, client.State);

        session.Network.Loss = 1;
        session.Run(600);

        Assert.Equal(NetworkClientState.Disconnected, client.State);
        Assert.Equal(0, session.Server.ConnectionCount);
        Assert.Equal(NetworkDisconnectReason.TimedOut, session.ServerEvents[^1].Reason);
        Assert.Equal(NetworkDisconnectReason.TimedOut, session.ClientEvents[0][^1].Reason);
    }

    [Fact]
    public void AFullServerDeniesTheNextClientUntilASlotFrees()
    {
        using var session = new TestSession();
        for (var i = 0; i < 16; i++)
            session.Connect();

        var extra = session.AddClient();
        session.Run(10);
        Assert.Equal(NetworkDisconnectReason.ServerFull, Assert.Single(session.ClientEvents[16]).Reason);
        Assert.Equal(16, session.Server.ConnectionCount);

        session.Clients[3].Disconnect();
        extra.Connect(session.ServerAddress);
        session.RunUntil(() => extra.State == NetworkClientState.Connected);
        Assert.Equal(16, session.ServerEvents[^1].ConnectionId); // Identifiers are not reused.
    }

    [Fact]
    public void VersionAndProtocolAreChecked()
    {
        using var session = new TestSession();
        session.AddClient(new() { ProtocolId = session.Options.ProtocolId, ProtocolVersion = 2 });
        session.AddClient(new() { ProtocolId = 99 });
        session.Run(600);

        Assert.Equal(NetworkDisconnectReason.VersionMismatch, Assert.Single(session.ClientEvents[0]).Reason);
        Assert.Equal(NetworkDisconnectReason.TimedOut, Assert.Single(session.ClientEvents[1]).Reason);
        Assert.Empty(session.ServerEvents);
    }

    [Fact]
    public void AnUnprovenAddressGetsNoStateAndNoLargerReply()
    {
        using var session = new TestSession();
        var victim = NetworkAddress.FromId(1001);
        var client = session.AddClient();
        var request = session.Network.Sent[0].Data;
        client.Disconnect();

        // A spoofed request, then a guessed response.
        session.Network.Inject(victim, session.ServerAddress, request);
        var guess = (byte[])request.Clone();
        guess[0] = 3; // A response with a cookie of zeros.
        session.Network.Inject(victim, session.ServerAddress, guess);
        session.Run(5);

        Assert.Equal(0, session.Server.ConnectionCount);
        Assert.Empty(session.ServerEvents);
        var reply = Assert.Single(session.Network.Sent, packet => packet.To.Equals(victim));
        Assert.True(reply.Data.Length <= request.Length);
    }

    [Fact]
    public void ReplayedHandshakeCannotReopenAClosedConnection()
    {
        using var session = new TestSession();
        var client = session.Connect();
        var handshake = session.Network.Sent.Where(packet => packet.To.Equals(session.ServerAddress)).ToArray();
        client.Disconnect();
        session.Run(2);

        foreach (var packet in handshake)
            session.Network.Inject(packet.From, packet.To, packet.Data);
        session.Run(2);
        Assert.Equal(0, session.Server.ConnectionCount);

        // Nor after the server forgot the handshake.
        session.Run(600);
        foreach (var packet in handshake)
            session.Network.Inject(packet.From, packet.To, packet.Data);
        session.Run(2);
        Assert.Equal(0, session.Server.ConnectionCount);
    }

    [Fact]
    public void MalformedDatagramsAreDroppedWithoutThrowing()
    {
        using var session = new TestSession();
        var client = session.Connect();
        client.Send(new byte[5000], NetworkDelivery.ReliableOrdered);
        client.Send([1, 2, 3], NetworkDelivery.Unreliable);
        session.Run(100);
        var captured = session.Network.Sent.ToArray();
        var clientAddress = captured[0].From;
        var stranger = NetworkAddress.FromId(1002);
        var random = new Random(3);

        // Random bytes, and every type at every length with a wrong token.
        for (var i = 0; i < 3000; i++)
        {
            var data = new byte[random.Next(0, 1400)];
            random.NextBytes(data);
            if (data.Length > 0 && i % 2 == 0)
                data[0] = (byte)random.Next(0, 20);
            session.Network.Inject(stranger, session.ServerAddress, data);
            session.Network.Inject(clientAddress, session.ServerAddress, data);
            session.Network.Inject(session.ServerAddress, clientAddress, data);
            if (i % 100 == 0)
                session.Run();
        }
        session.Run(5);
        Assert.Equal(1, session.Server.ConnectionCount);
        Assert.Equal(NetworkClientState.Connected, client.State);

        // Damaged copies of real datagrams change nothing.
        for (var i = 0; i < 20_000; i++)
        {
            var (from, to, original) = captured[random.Next(captured.Length)];
            var data = original.AsSpan(0, random.Next(4) == 0 ? random.Next(original.Length + 1) : original.Length).ToArray();
            for (var flips = random.Next(1, 4); flips > 0 && data.Length > 0; flips--)
                data[random.Next(data.Length)] ^= (byte)(1 << random.Next(8));
            session.Network.Inject(from, to, data);
            if (i % 50 == 0)
                session.Run();
        }
        session.Run(100);
        Assert.Equal(1, session.Server.ConnectionCount);
        Assert.Equal(NetworkClientState.Connected, client.State);
    }

    [Fact]
    public void AnOversizedReliableStreamEndsTheConnection()
    {
        using var session = new TestSession();
        var client = session.Connect();
        var fragment = new byte[Wire.MaxPayload];
        for (ushort sequence = 0; sequence < 60; sequence++)
        {
            BitConverter.TryWriteBytes(fragment, sequence);
            client.Connection!.SendDatagram(Wire.Reliable, fragment);
        }
        session.Run(3);

        Assert.Equal(0, session.Server.ConnectionCount);
        Assert.Equal(NetworkDisconnectReason.ProtocolError, session.ServerEvents[^1].Reason);
        Assert.Equal(NetworkDisconnectReason.ProtocolError, session.ClientEvents[0][^1].Reason);
    }
}
