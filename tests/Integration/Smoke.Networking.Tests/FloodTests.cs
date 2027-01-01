using Xunit;

namespace Smoke.Networking.Tests;

public sealed class FloodTests
{
    [Theory]
    [InlineData(3, false)]
    [InlineData(4, true)]
    public void AHandshakeStopsListeningAfterAFewBadAuths(int bad, bool startsOver)
    {
        using var session = new TestSession();
        var altered = 0;
        session.Network.Tamper = data =>
        {
            if (data[0] == Wire.Auth && altered < bad)
            {
                altered++;
                data[Wire.AuthHeaderSize] ^= 1;
            }
            return data;
        };
        var client = session.AddClient();

        session.Run(100);
        Assert.Equal(!startsOver, client.State == NetworkClientState.Connected);
        session.RunUntil(() => client.State == NetworkClientState.Connected);
        Assert.Equal(startsOver ? 2 : 1, session.Network.Sent.Count(p => p.Data[0] == Wire.ServerHello));
    }

    [Theory]
    [InlineData(SecureChannel.MaxFailuresPerUpdate - 1, true)]
    [InlineData(SecureChannel.MaxFailuresPerUpdate, false)]
    public void ForgedDatagramsAreReadOnlySoOftenInAnUpdate(int forged, bool arrives)
    {
        using var session = new TestSession();
        var client = session.Connect();
        var address = session.Network.Sent[0].From;
        var data = new byte[Wire.Overhead + 8];
        data[0] = Wire.Unreliable;
        for (var i = 0; i < forged; i++)
        {
            BitConverter.TryWriteBytes(data.AsSpan(1), 1_000_000UL + (ulong)i);
            session.Network.Inject(address, session.ServerAddress, data);
        }
        client.Send([1], NetworkDelivery.Unreliable);
        session.Run();

        Assert.Equal(arrives, TestSession.Messages(session.ServerEvents, NetworkDelivery.Unreliable).Count == 1);

        // The next update reads again.
        client.Send([2], NetworkDelivery.Unreliable);
        session.Run(2);
        Assert.Equal([2], TestSession.Messages(session.ServerEvents, NetworkDelivery.Unreliable)[^1]);
        Assert.Equal(1, session.Server.ConnectionCount);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(3000)] // More than the server reads for all clients in an update.
    public void AFloodingClientLeavesRoomForTheOthers(int flood)
    {
        using var session = new TestSession();
        var noisy = session.Connect();
        var quiet = session.Connect();
        for (var i = 0; i < flood; i++)
            noisy.Send([1], NetworkDelivery.Unreliable);
        quiet.Send([2], NetworkDelivery.Unreliable);
        session.Run();

        var messages = TestSession.Messages(session.ServerEvents, NetworkDelivery.Unreliable);
        Assert.Single(messages, m => m[0] == 2);
        Assert.Equal(64, messages.Count(m => m[0] == 1));
    }

    [Fact]
    public void ReliableMessagesBeyondTheShareWaitAndArrive()
    {
        using var session = new TestSession();
        var client = session.Connect();
        for (var i = 0; i < 200; i++)
            Assert.True(client.Send([(byte)i], NetworkDelivery.ReliableOrdered));
        session.Run(200);

        var messages = TestSession.Messages(session.ServerEvents, NetworkDelivery.ReliableOrdered);
        Assert.Equal(Enumerable.Range(0, 200), messages.Select(m => (int)m[0]));
    }

    [Theory]
    [InlineData(NetworkOptions.MaxDatagramSize, 1024)]
    [InlineData(NetworkOptions.MaxDatagramSize + 1, 1024)]
    [InlineData(5000, 256)]
    [InlineData(20_000, 64)]
    public void AMessageIsChargedTheBufferItHolds(int length, int most)
    {
        var queue = new EventQueue(1);
        var quota = new EventQuota();
        var message = new byte[length];
        var count = 0;
        for (; queue.CanAccept(quota, length); count++)
            queue.Message(quota, 0, NetworkDelivery.ReliableOrdered, message);

        Assert.Equal(most, count);
        while (queue.TryDequeue(out var e))
            Assert.Equal(length, e.Data.Length);
        Assert.Equal((0, 0), (quota.Events, quota.Bytes));
    }

    [Fact]
    public void OneConnectionsShareLeavesTheRestOfTheQueue()
    {
        var queue = new EventQueue(256);
        var quotas = Enumerable.Range(0, 256).Select(_ => new EventQuota()).ToArray();
        foreach (var quota in quotas)
        {
            var count = 0;
            for (; queue.CanAccept(quota, 1); count++)
                queue.Message(quota, 0, NetworkDelivery.Unreliable, [1]);
            Assert.Equal(64, count);
        }
    }
}
