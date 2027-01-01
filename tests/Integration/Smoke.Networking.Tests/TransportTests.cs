using System.Net;
using System.Numerics;
using Xunit;

namespace Smoke.Networking.Tests;

public sealed class TransportTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 30);

    [Fact]
    public void AnInProcessTransportCarriesEveryLayerWithoutAllocating()
    {
        var options = new NetworkOptions { ProtocolId = 7 };
        var hub = new Loopback();
        using var server = new NetworkServer(options, hub.Open(1));
        var replication = new ReplicationServer(server);
        var authority = new PredictionServer<Move, Body>(server, Walking.Instance);
        using var client = new NetworkClient(options, hub.Open(0xFEDCBA9876543210));
        var world = new ReplicationClient(client);
        var prediction = new PredictionClient<Move, Body>(client, Walking.Instance);
        var reliable = new byte[3000];
        new Random(1).NextBytes(reliable);
        var messages = 0;
        var intact = true;
        NetworkEntityId player = default;

        void Run(int ticks, Move input)
        {
            for (var t = 0; t < ticks; t++)
            {
                server.Update(Tick);
                while (server.TryReceive(out var e))
                {
                    if (e.Type == NetworkEventType.Connected)
                    {
                        authority.Add(e.ConnectionId, default);
                        player = replication.Spawn(0, default, Quaternion.Identity);
                    }
                    else if (e.Type == NetworkEventType.Message)
                    {
                        messages++;
                        intact &= e.Data.Span.SequenceEqual(reliable);
                    }
                }
                authority.Step();
                authority.Send();
                if (authority.TryGetState(0, out var body))
                    replication.SetPose(player, body.Position, Quaternion.Identity);
                replication.Send();

                client.Update(Tick);
                while (client.TryReceive(out _)) { }
                while (world.TryReceive(out _)) { }
                if (t % 5 == 0)
                    client.Send(reliable, NetworkDelivery.ReliableOrdered);
                for (var due = prediction.Advance(Tick); due > 0; due--)
                    prediction.Predict(input);
            }
        }

        client.Connect(NetworkAddress.FromId(1));
        Run(300, new Move { X = 1 });
        Assert.Equal(NetworkClientState.Connected, client.State);
        Assert.True(server.TryGetAddress(0, out var address));
        Assert.True(address.TryGetId(out var id));
        Assert.Equal(0xFEDCBA9876543210, id);
        Assert.Null(server.LocalEndPoint);
        Assert.True(prediction.State.Position.X > 5);

        Run(100, default);
        messages = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        Run(300, default);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.True(intact);
        Assert.True(messages >= 55, $"Only {messages} messages arrived.");
        Assert.True(authority.TryGetState(0, out var final));
        Assert.Equal(final.Position, prediction.State.Position);
        Assert.True(world.TryGetPose(player, out var seen, out _));
        Assert.InRange(Vector3.Distance(final.Position, seen), 0, .01f);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(NetworkOptions.MaxDatagramSize + 1)]
    [InlineData(int.MaxValue)]
    public void AWrongLengthFromATransportIsIgnored(int length)
    {
        var options = new NetworkOptions { ProtocolId = 7 };
        var server = new Lying(length);
        var client = new Lying(length);
        using var host = new NetworkServer(options, server);
        using var guest = new NetworkClient(options, client);
        guest.Connect(NetworkAddress.FromId(1));

        host.Update(Tick);
        guest.Update(Tick);

        Assert.Equal(0, host.ConnectionCount);
        Assert.Equal(NetworkClientState.Connecting, guest.State);
    }

    [Fact]
    public void ATransportWithSmallDatagramsIsRejectedAndStaysUndisposed()
    {
        var options = new NetworkOptions { ProtocolId = 7 };
        var small = new Lying(0) { MaxDatagramSize = NetworkOptions.MaxDatagramSize - 1 };

        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkServer(options, small));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkClient(options, small));
        Assert.Equal(0, small.Disposals);
    }

    [Fact]
    public void TheOwnerDisposesItsTransportOnce()
    {
        var options = new NetworkOptions { ProtocolId = 7 };
        var transport = new Lying(0);
        var client = new NetworkClient(options, transport);
        client.Connect(NetworkAddress.FromId(1));
        client.Disconnect();
        client.Connect(NetworkAddress.FromId(2));
        Assert.Equal(0, transport.Disposals);

        client.Dispose();
        client.Dispose();

        Assert.Equal(1, transport.Disposals);
    }

    [Fact]
    public void AddressesAreChecked()
    {
        var options = new NetworkOptions { ProtocolId = 7 };
        using var relayed = new NetworkClient(options, new Lying(0));
        using var udp = new NetworkClient(options);
        var endPoint = new IPEndPoint(IPAddress.IPv6Loopback, 27015);

        Assert.Throws<InvalidOperationException>(() => relayed.Connect(endPoint));
        Assert.Throws<ArgumentException>(() => relayed.Connect(default(NetworkAddress)));
        Assert.Throws<InvalidOperationException>(() => udp.Connect(NetworkAddress.FromId(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkAddress(new byte[NetworkAddress.MaxSize + 1]));
        Assert.Equal(endPoint, UdpDatagramTransport.GetEndPoint(UdpDatagramTransport.GetAddress(endPoint)));
        Assert.NotEqual(default, NetworkAddress.FromId(0));
    }

    /// <summary>Reports a pending datagram once, with a length it did not write.</summary>
    private sealed class Lying(int length) : IDatagramTransport
    {
        private bool _pending = true;

        public int MaxDatagramSize { get; init; } = NetworkOptions.MaxDatagramSize;
        public int Disposals { get; private set; }

        public bool TryReceive(Span<byte> buffer, out NetworkAddress from, out int received)
        {
            from = NetworkAddress.FromId(1);
            received = length;
            var pending = _pending;
            _pending = false;
            return pending;
        }

        public void Send(ReadOnlySpan<byte> datagram, in NetworkAddress to) { }

        public void Dispose() => Disposals++;
    }

    /// <summary>A lossless link inside the process, with preallocated queues.</summary>
    private sealed class Loopback
    {
        private readonly Dictionary<ulong, Port> _ports = [];

        public Port Open(ulong id) => _ports[id] = new Port(this, id);

        public sealed class Port(Loopback hub, ulong id) : IDatagramTransport
        {
            private const int Capacity = 256;
            private readonly byte[] _data = new byte[Capacity * NetworkOptions.MaxDatagramSize];
            private readonly (NetworkAddress From, int Length)[] _queue = new (NetworkAddress, int)[Capacity];
            private readonly NetworkAddress _address = NetworkAddress.FromId(id);
            private int _head;
            private int _count;

            public int MaxDatagramSize => NetworkOptions.MaxDatagramSize;

            public bool TryReceive(Span<byte> buffer, out NetworkAddress from, out int length)
            {
                from = default;
                length = 0;
                if (_count == 0)
                    return false;
                (from, length) = _queue[_head];
                _data.AsSpan(_head * NetworkOptions.MaxDatagramSize, length).CopyTo(buffer);
                _head = (_head + 1) % Capacity;
                _count--;
                return true;
            }

            public void Send(ReadOnlySpan<byte> datagram, in NetworkAddress to)
            {
                if (!to.TryGetId(out var target) || !hub._ports.TryGetValue(target, out var port) || port._count == Capacity)
                    return;
                var slot = (port._head + port._count++) % Capacity;
                datagram.CopyTo(port._data.AsSpan(slot * NetworkOptions.MaxDatagramSize));
                port._queue[slot] = (_address, datagram.Length);
            }

            public void Dispose() => hub._ports.Remove(id);
        }
    }
}
