using Xunit;

namespace Smoke.Networking.Tests;

public sealed class DeliveryTests
{
    private static byte[] Numbered(int number, int length = 4)
    {
        var data = new byte[Math.Max(4, length)];
        new Random(number).NextBytes(data);
        BitConverter.TryWriteBytes(data, number);
        return data;
    }

    private static void Degrade(SimulatedNetwork network)
    {
        network.Loss = .25;
        network.Duplication = .15;
        network.Latency = TimeSpan.FromMilliseconds(40);
        network.Jitter = TimeSpan.FromMilliseconds(60);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(uint.MaxValue - 100)] // Both sequence widths wrap during the test.
    public void ReliableMessagesArriveOnceInOrderOverALossyLink(uint initialSequence)
    {
        using var session = new TestSession(new() { ProtocolId = 1, InitialSequence = initialSequence }, seed: 7);
        var client = session.Connect();
        Degrade(session.Network);

        int sentUp = 0, sentDown = 0;
        const int count = 1000;
        session.RunUntil(() =>
        {
            while (sentUp < count && client.Send(Numbered(sentUp), NetworkDelivery.ReliableOrdered))
                sentUp++;
            while (sentDown < count && session.Server.Send(0, Numbered(sentDown), NetworkDelivery.ReliableOrdered))
                sentDown++;
            return TestSession.Messages(session.ServerEvents, NetworkDelivery.ReliableOrdered).Count >= count &&
                TestSession.Messages(session.ClientEvents[0], NetworkDelivery.ReliableOrdered).Count >= count;
        });
        session.Run(200);

        var expected = Enumerable.Range(0, count).Select(i => Numbered(i)).ToList();
        Assert.Equal(expected, TestSession.Messages(session.ServerEvents, NetworkDelivery.ReliableOrdered));
        Assert.Equal(expected, TestSession.Messages(session.ClientEvents[0], NetworkDelivery.ReliableOrdered));
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(uint.MaxValue - 20)]
    public void UnreliableMessagesNeverArriveStaleOrTwice(uint initialSequence)
    {
        using var session = new TestSession(new() { ProtocolId = 1, InitialSequence = initialSequence });
        var client = session.Connect();
        Degrade(session.Network);

        for (var i = 0; i < 500; i++)
        {
            client.Send(Numbered(i), NetworkDelivery.Unreliable);
            session.Run();
        }
        session.Run(50);

        var numbers = TestSession.Messages(session.ServerEvents, NetworkDelivery.Unreliable)
            .Select(data => BitConverter.ToInt32(data)).ToList();
        Assert.InRange(numbers.Count, 100, 499);
        Assert.Equal(numbers.Distinct().Order(), numbers);
        Assert.True(numbers[^1] > 450);
    }

    [Fact]
    public void LargeReliableMessagesAreFragmentedAndReassembled()
    {
        using var session = new TestSession();
        var client = session.Connect();
        Degrade(session.Network);
        var fragment = 1188;
        int[] lengths = [0, 1, fragment, fragment + 1, NetworkOptions.MaxReliableMessageSize, 7, 20_000];
        var messages = lengths.Select((length, i) =>
        {
            var data = new byte[length];
            new Random(i).NextBytes(data);
            return data;
        }).ToList();

        foreach (var message in messages)
            Assert.True(client.Send(message, NetworkDelivery.ReliableOrdered));
        session.RunUntil(() => TestSession.Messages(session.ServerEvents, NetworkDelivery.ReliableOrdered).Count >= messages.Count);

        Assert.Equal(messages, TestSession.Messages(session.ServerEvents, NetworkDelivery.ReliableOrdered));
        Assert.All(session.Network.Sent, packet => Assert.InRange(packet.Data.Length, 1, 1200));
    }

    [Fact]
    public void MessageSizesAreBounded()
    {
        using var session = new TestSession();
        var client = session.Connect();

        Assert.True(client.Send(new byte[NetworkOptions.MaxUnreliableMessageSize], NetworkDelivery.Unreliable));
        session.Run(2);
        Assert.Equal(NetworkOptions.MaxUnreliableMessageSize,
            Assert.Single(TestSession.Messages(session.ServerEvents, NetworkDelivery.Unreliable)).Length);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            client.Send(new byte[NetworkOptions.MaxUnreliableMessageSize + 1], NetworkDelivery.Unreliable));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            client.Send(new byte[NetworkOptions.MaxReliableMessageSize + 1], NetworkDelivery.ReliableOrdered));
        Assert.Throws<ArgumentOutOfRangeException>(() => client.Send([], (NetworkDelivery)9));
    }

    [Fact]
    public void ReliableSendIsRefusedWhileTheWindowIsFullAndRecovers()
    {
        using var session = new TestSession();
        var client = session.Connect();
        session.Network.Loss = 1;

        var accepted = 0;
        while (accepted < 10_000 && client.Send(Numbered(accepted), NetworkDelivery.ReliableOrdered))
            accepted++;
        Assert.InRange(accepted, 1, 1000);

        session.Network.Loss = 0;
        session.RunUntil(() => TestSession.Messages(session.ServerEvents, NetworkDelivery.ReliableOrdered).Count == accepted);
        session.Run(50);
        Assert.True(client.Send(Numbered(accepted), NetworkDelivery.ReliableOrdered));
    }

    [Fact]
    public void AReceiverThatStopsReadingLosesNoReliableMessage()
    {
        using var session = new TestSession();
        var client = session.Connect();

        var sent = 0;
        for (var i = 0; i < 400; i++)
        {
            while (sent < 3000 && client.Send(Numbered(sent), NetworkDelivery.ReliableOrdered))
                sent++;
            session.Network.Advance(TestSession.Step);
            session.Server.Update(TestSession.Step); // Nothing reads the server's events.
            client.Update(TestSession.Step);
        }
        session.RunUntil(() =>
        {
            while (sent < 3000 && client.Send(Numbered(sent), NetworkDelivery.ReliableOrdered))
                sent++;
            return TestSession.Messages(session.ServerEvents, NetworkDelivery.ReliableOrdered).Count >= 3000;
        });

        Assert.Equal(Enumerable.Range(0, 3000),
            TestSession.Messages(session.ServerEvents, NetworkDelivery.ReliableOrdered).Select(data => BitConverter.ToInt32(data)));
    }

    [Fact]
    public void RoundTripTimeFollowsTheLink()
    {
        using var session = new TestSession();
        var client = session.Connect();
        session.Network.Latency = TimeSpan.FromMilliseconds(100);
        session.Run(2000);

        Assert.InRange(client.RoundTripTime.TotalMilliseconds, 190, 240);
        Assert.InRange(session.Server.GetRoundTripTime(0).TotalMilliseconds, 190, 240);
    }
}
