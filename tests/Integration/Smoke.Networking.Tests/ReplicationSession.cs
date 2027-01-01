using System.Numerics;
using Xunit;

namespace Smoke.Networking.Tests;

/// <summary>A replicating server and its clients. The server ticks every third network step.</summary>
internal sealed class ReplicationSession : IDisposable
{
    public const int StepsPerTick = 3;

    private int _steps;

    public ReplicationSession(ReplicationOptions? options = null, int seed = 1)
    {
        Options = options ?? Defaults();
        Network = new TestSession(seed: seed);
        Server = new ReplicationServer(Network.Server, Options);
    }

    public static ReplicationOptions Defaults(int maxEntities = 1024, int bytesPerTick = 4800, int delay = 100) => new()
    {
        MaxEntities = maxEntities,
        BytesPerTick = bytesPerTick,
        InterpolationDelay = TimeSpan.FromMilliseconds(delay),
        TickInterval = TestSession.Step * StepsPerTick,
    };

    public ReplicationOptions Options { get; }
    public TestSession Network { get; }
    public ReplicationServer Server { get; }
    public List<ReplicationClient> Clients { get; } = [];

    public ReplicationClient Connect()
    {
        ReplicationClient? replication = null;
        var client = Network.AddClient(beforeConnect: c => replication = new ReplicationClient(c, Options));
        Network.RunUntil(() => client.State == NetworkClientState.Connected &&
            Network.Server.ConnectionCount == Network.Clients.Count);
        Clients.Add(replication!);
        return replication!;
    }

    public void Run(int steps, Action<uint>? beforeTick = null, Action? afterStep = null)
    {
        for (var i = 0; i < steps; i++)
        {
            Network.Run();
            if (++_steps % StepsPerTick == 0)
            {
                beforeTick?.Invoke(Server.Tick + 1);
                Server.Send();
            }
            afterStep?.Invoke();
        }
    }

    public static void Degrade(SimulatedNetwork network)
    {
        network.Loss = .25;
        network.Duplication = .15;
        network.Latency = TimeSpan.FromMilliseconds(40);
        network.Jitter = TimeSpan.FromMilliseconds(80);
    }

    public void Dispose() => Network.Dispose();
}

/// <summary>What the server was told about its entities, to compare a client against.</summary>
internal sealed class World(ReplicationServer server, int seed = 3)
{
    private readonly Random _random = new(seed);

    public Dictionary<NetworkEntityId, (Vector3 Position, Quaternion Orientation, byte[] Data)> Entities { get; } = [];
    public HashSet<NetworkEntityId> Despawned { get; } = [];

    public NetworkEntityId Spawn()
    {
        var position = Point();
        var orientation = Turn();
        var data = new byte[_random.Next(0, 9)];
        _random.NextBytes(data);
        var id = server.Spawn((ushort)_random.Next(5), position, orientation, data);
        Assert.True(Entities.TryAdd(id, (position, orientation, data)));
        return id;
    }

    public void Churn(int moves, int changes, int despawns, int spawns)
    {
        for (var i = 0; i < moves && Entities.Count > 0; i++)
            Move(Pick(), Point(), Turn());
        for (var i = 0; i < changes && Entities.Count > 0; i++)
        {
            var id = Pick();
            var data = new byte[_random.Next(0, 9)];
            _random.NextBytes(data);
            Assert.True(server.SetData(id, data));
            Entities[id] = Entities[id] with { Data = data };
        }
        for (var i = 0; i < despawns && Entities.Count > 0; i++)
        {
            var id = Pick();
            Assert.True(server.Despawn(id));
            Entities.Remove(id);
            Despawned.Add(id);
        }
        for (var i = 0; i < spawns; i++)
            Spawn();
    }

    public void Move(NetworkEntityId id, Vector3 position, Quaternion orientation)
    {
        Assert.True(server.SetPose(id, position, orientation));
        Entities[id] = Entities[id] with { Position = position, Orientation = orientation };
    }

    public void AssertSame(ReplicationClient client)
    {
        Assert.Equal(Entities.Count, client.Count);
        foreach (var (id, expected) in Entities)
        {
            Assert.True(client.TryGetLatest(id, out var state), $"Missing {id}.");
            Assert.InRange(Vector3.Distance(expected.Position, state.Position), 0, .004f);
            Assert.InRange(MathF.Abs(Quaternion.Dot(expected.Orientation, state.Orientation)), .99999f, 1.0001f);
            Assert.Equal(expected.Data, client.GetData(id).ToArray());
        }
    }

    private NetworkEntityId Pick() => Entities.Keys.ElementAt(_random.Next(Entities.Count));

    private Vector3 Point() => new(_random.Next(-2000, 2000) * .25f, _random.Next(-200, 200) * .1f, _random.Next(-2000, 2000) * .25f);

    private Quaternion Turn() => Quaternion.Normalize(new(_random.NextSingle() - .5f, _random.NextSingle() - .5f,
        _random.NextSingle() - .5f, _random.NextSingle() - .5f));
}
