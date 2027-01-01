using System.Numerics;
using Xunit;

namespace Smoke.Networking.Tests;

public sealed class ReplicationTests
{
    [Theory]
    [InlineData(4800)]
    [InlineData(1200)]
    public void ClientsConvergeOverALossyLink(int bytesPerTick)
    {
        using var session = new ReplicationSession(ReplicationSession.Defaults(bytesPerTick: bytesPerTick), seed: 11);
        var client = session.Connect();
        var world = new World(session.Server);
        ReplicationSession.Degrade(session.Network.Network);

        for (var i = 0; i < 200; i++)
            world.Spawn();
        session.Run(900, _ => world.Churn(moves: 40, changes: 5, despawns: 1, spawns: 1));
        session.Run(900);

        world.AssertSame(client);
    }

    [Fact]
    public void ALateJoinerGetsEveryLiveEntity()
    {
        using var session = new ReplicationSession();
        var early = session.Connect();
        var world = new World(session.Server);
        for (var i = 0; i < 1000; i++)
            world.Spawn();
        session.Run(90, _ => world.Churn(20, 5, 2, 2));

        session.Network.Network.Loss = .1;
        var late = session.Connect();
        session.Run(600);

        world.AssertSame(early);
        world.AssertSame(late);
    }

    [Fact]
    public void DespawnedEntitiesStayDespawnedWhileSlotsAreReused()
    {
        using var session = new ReplicationSession(ReplicationSession.Defaults(maxEntities: 8), seed: 5);
        var client = session.Connect();
        ReplicationSession.Degrade(session.Network.Network);
        session.Network.Network.Jitter = TimeSpan.FromMilliseconds(400);

        var live = new List<NetworkEntityId>();
        var gone = new HashSet<NetworkEntityId>();
        var spawned = 0;
        var random = new Random(9);
        // Data and position name the entity, so state applied to the wrong generation shows.
        byte[] Name(NetworkEntityId id) => BitConverter.GetBytes(id.Value);

        session.Run(3000, tick =>
        {
            if (live.Count > 0 && random.Next(4) == 0)
            {
                var index = random.Next(live.Count);
                Assert.True(session.Server.Despawn(live[index]));
                Assert.False(session.Server.SetPose(live[index], default, Quaternion.Identity));
                live.RemoveAt(index);
            }
            if (live.Count < 8 && random.Next(3) == 0)
            {
                var id = session.Server.Spawn(1, default, Quaternion.Identity);
                session.Server.SetData(id, Name(id));
                live.Add(id);
            }
            foreach (var id in live)
                session.Server.SetPose(id, new(id.Value >> 16, tick % 7, 0), Quaternion.Identity);
        }, Watch);
        session.Run(900, afterStep: Watch);

        void Watch()
        {
            while (client.TryReceive(out var e))
            {
                if (e.Type == ReplicationEventType.Spawned)
                {
                    spawned++;
                    Assert.DoesNotContain(e.Id, gone);
                }
                else
                {
                    Assert.True(gone.Add(e.Id));
                }
            }
            for (var value = 0u; value < 8; value++)
                foreach (var id in gone)
                    Assert.False(client.Exists(id));
            foreach (var id in live)
                if (client.TryGetLatest(id, out var state) && client.GetData(id).Length > 0)
                {
                    Assert.Equal(Name(id), client.GetData(id).ToArray());
                    if (state.Position != default)
                        Assert.Equal(id.Value >> 16, state.Position.X, .01f);
                }
        }

        Assert.True(spawned > 50, $"Only {spawned} spawns.");
        Assert.Equal(live.Count, client.Count);
        Assert.All(live, id => Assert.True(client.Exists(id)));
    }

    [Fact]
    public void TheBytesPerTickAreBoundedAndNoEntityStarves()
    {
        using var session = new ReplicationSession(ReplicationSession.Defaults(bytesPerTick: 1200));
        var client = session.Connect();
        var world = new World(session.Server);
        var ids = Enumerable.Range(0, 500).Select(_ => world.Spawn()).ToList();
        session.Run(300);
        world.AssertSame(client);

        var network = session.Network.Network;
        var server = session.Network.Server.LocalEndPoint;
        var largest = 0;
        var from = network.Sent.Count;
        var start = session.Server.Tick;
        session.Run(600, _ =>
        {
            largest = Math.Max(largest, network.Sent.Skip(from).Where(p => p.From.Equals(server) && p.Data[0] == Wire.Snapshot)
                .Sum(p => p.Data.Length));
            from = network.Sent.Count;
            world.Churn(moves: 2000, changes: 0, despawns: 0, spawns: 0);
        });

        Assert.InRange(largest, 600, 1200);
        Assert.All(ids, id =>
        {
            Assert.True(client.TryGetLatest(id, out var state));
            Assert.True(state.Tick > start + 150, $"{id} was last updated at tick {state.Tick}.");
        });
        session.Run(300);
        world.AssertSame(client);
    }

    [Fact]
    public void UnchangedEntitiesCostOnlyAClockDatagram()
    {
        using var session = new ReplicationSession();
        session.Connect();
        var world = new World(session.Server);
        for (var i = 0; i < 300; i++)
            world.Spawn();
        session.Run(300);

        var network = session.Network.Network;
        var from = network.Sent.Count;
        var id = world.Entities.Keys.First();
        session.Run(300, _ => session.Server.SetPose(id, world.Entities[id].Position, world.Entities[id].Orientation));

        var replication = network.Sent.Skip(from)
            .Where(p => p.Data[0] is Wire.Snapshot or Wire.SnapshotAck or Wire.Reliable).ToList();
        Assert.InRange(replication.Count, 1, 11);
        Assert.All(replication, p => Assert.Equal(Wire.TokenHeaderSize + ReplicationWire.SnapshotHeaderSize, p.Data.Length));
    }

    [Fact]
    public void SpawnsKeepTheirOrderWithTheGamesMessagesWhichStaySeparate()
    {
        using var session = new ReplicationSession();
        var client = session.Connect();
        var network = session.Network;
        var transport = network.Clients[0];

        var id = session.Server.Spawn(7, new(1, 2, 3), Quaternion.Identity);
        session.Server.Send();
        Assert.True(network.Server.Send(0, [42], NetworkDelivery.ReliableOrdered));
        var spawnedFirst = false;
        for (var i = 0; i < 20; i++)
        {
            network.Network.Advance(TestSession.Step);
            network.Server.Update(TestSession.Step);
            transport.Update(TestSession.Step);
            while (transport.TryReceive(out var e))
            {
                Assert.Equal(NetworkEventType.Message, e.Type);
                Assert.Equal([42], e.Data.ToArray());
                spawnedFirst = client.Exists(id);
            }
        }

        Assert.True(spawnedFirst);
        Assert.True(client.TryReceive(out var spawned));
        Assert.Equal(new ReplicationEvent(ReplicationEventType.Spawned, id, 7), spawned);

        transport.Disconnect();
        Assert.True(client.TryReceive(out var despawned));
        Assert.Equal(new ReplicationEvent(ReplicationEventType.Despawned, id, 7), despawned);
        Assert.Equal(0, client.Count);
    }

    [Fact]
    public void ReplicationMustBeCreatedBeforeConnecting()
    {
        using var session = new ReplicationSession();
        var client = session.Network.AddClient();

        Assert.Throws<InvalidOperationException>(() => new ReplicationClient(client));
        Assert.Throws<InvalidOperationException>(() => new ReplicationServer(session.Network.Server));
    }

    [Fact]
    public void PosesBlendSmoothlyOverAJitteryLink()
    {
        using var session = new ReplicationSession(ReplicationSession.Defaults(delay: 150));
        var client = session.Connect();
        var network = session.Network.Network;
        network.Latency = TimeSpan.FromMilliseconds(50);
        network.Jitter = TimeSpan.FromMilliseconds(50);
        network.Loss = .05;

        var id = session.Server.Spawn(0, default, Quaternion.Identity);
        var time = 0f;
        void Move(uint tick) => session.Server.SetPose(id, new(time = tick, 0, 0), Quaternion.Identity);
        session.Run(300, Move);

        var previous = 0f;
        Assert.True(client.TryGetPose(id, out var position, out _));
        previous = position.X;
        var steps = new List<float>();
        session.Run(600, Move, () =>
        {
            Assert.True(client.TryGetPose(id, out var now, out _));
            steps.Add(now.X - previous);
            previous = now.X;
        });

        // One unit per tick, a third of a unit per step.
        Assert.All(steps, step => Assert.InRange(step, -.001f, 1f));
        Assert.InRange(steps.Average(), .32f, .35f);
        Assert.InRange(steps.Count(step => step is > .2f and < .5f), steps.Count * 9 / 10, steps.Count);
        Assert.InRange(time - previous, 4, 12); // The delay and the latency, in ticks.
    }

    [Fact]
    public void AnEntityThatRestedDoesNotCreepAndATeleportDoesNotBlend()
    {
        using var session = new ReplicationSession();
        var client = session.Connect();
        var id = session.Server.Spawn(0, default, Quaternion.Identity);
        session.Run(600);

        var seen = new List<float>();
        void Watch()
        {
            if (client.TryGetPose(id, out var position, out _))
                seen.Add(position.X);
        }
        session.Server.SetPose(id, new(1, 0, 0), Quaternion.Identity);
        session.Run(90, afterStep: Watch);
        // A move after two hundred idle ticks blends over one tick, not over all of them.
        Assert.Equal(1, seen[^1]);
        Assert.InRange(seen.Count(x => x is > 0 and < 1), 0, ReplicationSession.StepsPerTick);

        seen.Clear();
        session.Server.Teleport(id, new(500, 0, 0), Quaternion.Identity);
        session.Run(90, afterStep: Watch);
        Assert.Equal(500, seen[^1]);
        Assert.All(seen, x => Assert.True(x is 1 or 500, $"Blended to {x}."));
    }

    [Fact]
    public void MalformedReplicationDataIsIgnored()
    {
        using var session = new ReplicationSession(ReplicationSession.Defaults(maxEntities: 32));
        var client = session.Connect();
        var world = new World(session.Server);
        for (var i = 0; i < 32; i++)
            world.Spawn();
        session.Run(60, _ => world.Churn(10, 5, 1, 1));
        var network = session.Network.Network;
        var valid = network.Sent.Where(p => p.Data[0] is Wire.Snapshot or Wire.Reliable or Wire.SnapshotAck).ToList();

        var random = new Random(1);
        IReplicationSink receiver = client;
        IReplicationSink sender = session.Server;
        for (var i = 0; i < 50_000; i++)
        {
            var source = valid[random.Next(valid.Count)].Data;
            var header = source[0] == Wire.Reliable ? Wire.ReliableHeaderSize : Wire.TokenHeaderSize;
            var payload = source.AsSpan(header).ToArray();
            if (random.Next(5) == 0)
                random.NextBytes(payload = new byte[random.Next(0, 1200)]);
            else
                for (var change = random.Next(1, 8); change > 0 && payload.Length > 0; change--)
                    payload[random.Next(payload.Length)] = (byte)random.Next(256);
            payload = payload[..random.Next(payload.Length + 1)];

            receiver.ReceiveReliable(0, payload);
            receiver.ReceiveDatagram(0, Wire.Snapshot, payload);
            sender.ReceiveDatagram(0, Wire.SnapshotAck, payload);
            Assert.InRange(client.Count, 0, 32);
            while (client.TryReceive(out _)) { }
        }

        // Acknowledgements of the right length with any content.
        var ack = new byte[ReplicationWire.AckSize];
        for (var i = 0; i < 2000; i++)
        {
            random.NextBytes(ack);
            sender.ReceiveDatagram(0, Wire.SnapshotAck, ack);
        }
        session.Run(60);
    }

    [Fact]
    public void OrientationsAndPositionsSurviveQuantization()
    {
        var random = new Random(2);
        for (var i = 0; i < 10_000; i++)
        {
            var turn = Quaternion.Normalize(new(random.NextSingle() - .5f, random.NextSingle() - .5f,
                random.NextSingle() - .5f, random.NextSingle() - .5f));
            var result = ReplicationWire.Unpack(ReplicationWire.Pack(turn));
            Assert.InRange(MathF.Abs(Quaternion.Dot(turn, result)), .999995f, 1.000005f);
        }
        Assert.Equal(Quaternion.Identity, ReplicationWire.Unpack(ReplicationWire.Pack(Quaternion.Identity)));
        Assert.Equal(Quaternion.Identity, ReplicationWire.Unpack(ReplicationWire.Pack(default)));
        Assert.Throws<ArgumentOutOfRangeException>(() => ReplicationWire.Quantize(float.NaN, 1));
        Span<byte> bytes = stackalloc byte[9];
        ReplicationWire.WriteCoordinate(bytes, ReplicationWire.Quantize(-123.5f, 1f / 512));
        Assert.Equal(-123.5f, ReplicationWire.ReadPosition(bytes, 1f / 512).X);
    }
}
