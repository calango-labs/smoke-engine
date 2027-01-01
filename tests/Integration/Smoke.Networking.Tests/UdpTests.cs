using System.Net;
using System.Net.Sockets;
using Xunit;

namespace Smoke.Networking.Tests;

public sealed class UdpTests
{
    private static readonly NetworkOptions Options = new() { ProtocolId = 42, Timeout = TimeSpan.FromSeconds(20) };
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(5);

    private static void Pump(NetworkServer server, NetworkClient client, Func<bool> done)
    {
        for (var i = 0; i < 4000 && !done(); i++)
        {
            server.Update(Step);
            client.Update(Step);
            Thread.Sleep(1);
        }
        Assert.True(done(), "The condition was not met in time.");
    }

    private static List<(NetworkEventType Type, byte[] Data)> Drain(NetworkServer server)
    {
        var events = new List<(NetworkEventType, byte[])>();
        while (server.TryReceive(out var e))
            events.Add((e.Type, e.Data.ToArray()));
        return events;
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public void ClientAndServerConnectExchangeAndDisconnectOverLoopback(string address)
    {
        if (address == "::1" && !Socket.OSSupportsIPv6)
            return;
        using var server = new NetworkServer(Options, new IPEndPoint(IPAddress.Parse(address), 0));
        using var client = new NetworkClient(Options);
        client.Connect(server.LocalEndPoint!);
        Pump(server, client, () => client.State == NetworkClientState.Connected && server.ConnectionCount == 1);

        // Oversized and unrelated datagrams reach the real socket first.
        using (var stranger = new UdpClient(server.LocalEndPoint!.AddressFamily))
        {
            stranger.Send(new byte[3000], server.LocalEndPoint);
            stranger.Send([255, 1], server.LocalEndPoint);
        }

        var large = new byte[NetworkOptions.MaxReliableMessageSize];
        new Random(1).NextBytes(large);
        Assert.True(client.Send(large, NetworkDelivery.ReliableOrdered));
        var received = new List<(NetworkEventType Type, byte[] Data)>();
        Pump(server, client, () =>
        {
            received.AddRange(Drain(server));
            return received.Count == 2;
        });
        Assert.Equal(large, received[1].Data);

        Assert.True(server.Send(0, [4, 5], NetworkDelivery.Unreliable));
        var reply = Array.Empty<byte>();
        Pump(server, client, () =>
        {
            while (client.TryReceive(out var e))
                if (e.Type == NetworkEventType.Message)
                    reply = e.Data.ToArray();
            return reply.Length > 0;
        });
        Assert.Equal([4, 5], reply);

        client.Disconnect();
        Pump(server, client, () => server.ConnectionCount == 0);
    }

    [Fact]
    public void AnUnreachableServerTimesOutWithoutThrowing()
    {
        int port;
        using (var closed = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            port = ((IPEndPoint)closed.Client.LocalEndPoint!).Port;
        using var client = new NetworkClient(new() { ProtocolId = 1, Timeout = TimeSpan.FromSeconds(1) });
        client.Connect(new IPEndPoint(IPAddress.Loopback, port));

        for (var i = 0; i < 300; i++)
            client.Update(TimeSpan.FromMilliseconds(10));

        Assert.Equal(NetworkClientState.Disconnected, client.State);
    }

    [Fact]
    public void SteadyStateExchangeDoesNotAllocate()
    {
        using var server = new NetworkServer(Options, new IPEndPoint(IPAddress.Loopback, 0));
        using var client = new NetworkClient(Options);
        client.Connect(server.LocalEndPoint!);
        Pump(server, client, () => client.State == NetworkClientState.Connected && server.ConnectionCount == 1);
        var small = new byte[200];
        var large = new byte[5000];
        var messages = 0;

        void Frames(int count)
        {
            for (var i = 0; i < count; i++)
            {
                client.Send(small, NetworkDelivery.Unreliable);
                client.Send(large, NetworkDelivery.ReliableOrdered);
                server.Send(0, small, NetworkDelivery.Unreliable);
                server.Send(0, small, NetworkDelivery.ReliableOrdered);
                server.Update(Step);
                while (server.TryReceive(out _))
                    messages++;
                client.Update(Step);
                while (client.TryReceive(out _))
                    messages++;
            }
        }

        // Buffers are pooled on demand, so queue a larger burst than any measured frame can: datagrams may arrive together.
        for (var i = 0; i < 32; i++)
        {
            client.Send(small, NetworkDelivery.Unreliable);
            server.Send(0, small, NetworkDelivery.Unreliable);
            client.Send(small, NetworkDelivery.ReliableOrdered);
            server.Send(0, small, NetworkDelivery.ReliableOrdered);
        }
        Thread.Sleep(50);
        server.Update(Step);
        client.Update(Step);

        Frames(500);
        messages = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        Frames(500);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.True(messages > 1500, $"Only {messages} messages arrived.");
    }
}
