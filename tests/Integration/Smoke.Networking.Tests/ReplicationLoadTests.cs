using System.Diagnostics;
using System.Net;
using System.Numerics;
using Xunit;

namespace Smoke.Networking.Tests;

/// <summary>Replication over loopback sockets, which allocate nothing, unlike the simulated network.</summary>
public sealed class ReplicationLoadTests
{
    private const int TickRate = 30;

    private sealed class CountingTransport(IDatagramTransport inner) : IDatagramTransport
    {
        public long Bytes;
        public int MaxDatagramSize => inner.MaxDatagramSize;

        public bool TryReceive(Span<byte> buffer, out NetworkAddress from, out int length) =>
            inner.TryReceive(buffer, out from, out length);

        public void Send(ReadOnlySpan<byte> datagram, in NetworkAddress to)
        {
            Bytes += datagram.Length;
            inner.Send(datagram, to);
        }

        public void Dispose() => inner.Dispose();
    }

    private sealed class Load : IDisposable
    {
        private readonly NetworkOptions _options = new() { ProtocolId = 5, Timeout = TimeSpan.FromSeconds(30) };
        private static readonly TimeSpan Step = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / TickRate);
        private readonly List<NetworkClient> _clients = [];
        private readonly NetworkEntityId[] _ids;
        private uint _frame;

        public Load(int clients, int entities, int bytesPerTick)
        {
            var options = new ReplicationOptions { BytesPerTick = bytesPerTick };
            var udp = new UdpDatagramTransport(new IPEndPoint(IPAddress.Loopback, 0));
            Socket = new CountingTransport(udp);
            Server = new NetworkServer(_options, Socket);
            Replication = new ReplicationServer(Server, options);
            for (var i = 0; i < clients; i++)
            {
                var client = new NetworkClient(_options);
                Clients.Add(new ReplicationClient(client, options));
                _clients.Add(client);
                client.Connect(udp.LocalEndPoint);
            }
            _ids = new NetworkEntityId[entities];
            for (var i = 0; i < entities; i++)
                _ids[i] = Replication.Spawn(0, new(i, 0, 0), Quaternion.Identity);
        }

        public CountingTransport Socket { get; }
        public NetworkServer Server { get; }
        public ReplicationServer Replication { get; }
        public List<ReplicationClient> Clients { get; } = [];
        public long SendTime { get; private set; }

        public void Run(int ticks)
        {
            for (var t = 0; t < ticks; t++)
            {
                _frame++;
                var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, _frame * .05f);
                for (var i = 0; i < _ids.Length; i++)
                    Replication.SetPose(_ids[i], new(i, MathF.Sin(_frame * .1f + i), _frame * .1f), turn);
                Server.Update(Step);
                while (Server.TryReceive(out _)) { }
                var started = Stopwatch.GetTimestamp();
                Replication.Send();
                SendTime += Stopwatch.GetTimestamp() - started;
                for (var c = 0; c < _clients.Count; c++)
                {
                    _clients[c].Update(Step);
                    while (_clients[c].TryReceive(out _)) { }
                    while (Clients[c].TryReceive(out _)) { }
                    for (var i = 0; i < _ids.Length; i += 16)
                        Clients[c].TryGetPose(_ids[i], out _, out _);
                }
            }
        }

        public void ResetCounters()
        {
            SendTime = 0;
            Socket.Bytes = 0;
        }

        public void Dispose()
        {
            foreach (var client in _clients)
                client.Dispose();
            Server.Dispose();
        }
    }

    [Fact]
    public void SteadyStateReplicationDoesNotAllocate()
    {
        using var load = new Load(clients: 2, entities: 200, bytesPerTick: 4800);
        load.Run(300);
        Assert.All(load.Clients, client => Assert.Equal(200, client.Count));

        var before = GC.GetAllocatedBytesForCurrentThread();
        load.Run(300);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    [Theory]
    [InlineData(4800)]
    [InlineData(16 * 1024)]
    public void BandwidthAndCpuForSixteenClientsAndFiveHundredMovingEntities(int bytesPerTick)
    {
        using var load = new Load(clients: 16, entities: 500, bytesPerTick);
        load.Run(90);
        load.ResetCounters();
        const int ticks = 150;
        load.Run(ticks);

        var perClient = load.Socket.Bytes * TickRate / ticks / 16;
        var milliseconds = load.SendTime * 1000.0 / Stopwatch.Frequency / ticks;
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"{bytesPerTick} B/tick: {perClient} B/s per client at {TickRate} Hz, " +
            $"{milliseconds:F3} ms per server tick in Send, socket sends included.");
        Assert.All(load.Clients, client => Assert.Equal(500, client.Count));
        Assert.InRange(perClient, 1000, bytesPerTick * TickRate + 2000);
    }
}
