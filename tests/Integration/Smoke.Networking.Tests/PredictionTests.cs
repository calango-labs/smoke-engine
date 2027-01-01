using System.Net;
using System.Numerics;
using Xunit;

namespace Smoke.Networking.Tests;

public sealed class PredictionTests
{
    private static void Wander(PredictionSession session, Player player, int rounds, int seed = 7)
    {
        var random = new Random(seed);
        for (var i = 0; i < rounds; i++)
        {
            player.Input = new Move
            {
                X = random.Next(-1, 2),
                Z = random.Next(-1, 2),
                Jump = (byte)(random.Next(8) == 0 ? 1 : 0),
            };
            session.Run(15);
        }
    }

    [Fact]
    public void InputMovesThePlayerBeforeTheServerSeesIt()
    {
        using var session = new PredictionSession();
        session.Network.Network.Latency = TimeSpan.FromMilliseconds(150);
        var player = session.Connect();
        var start = player.Prediction.State.Position;

        player.Input = new Move { X = 1 };
        session.Run(9);

        Assert.True(player.Prediction.State.Position.X > start.X);
        Assert.Equal(start, session.ServerBody(player).Position);
        Assert.True(player.Prediction.TryGetPose(out var shown, out _));
        Assert.InRange(shown.X, start.X, player.Prediction.State.Position.X);
    }

    [Fact]
    public void AGoodLinkNeedsNoCorrections()
    {
        using var session = new PredictionSession();
        session.Network.Network.Latency = TimeSpan.FromMilliseconds(80);
        var player = session.Connect();

        Wander(session, player, 100);

        Assert.Equal(0, player.Prediction.Corrections);
        session.AssertConverges(player);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void PredictionConvergesOverALossyLink(int seed)
    {
        using var session = new PredictionSession(seed: seed);
        var player = session.Connect();
        ReplicationSession.Degrade(session.Network.Network);

        Wander(session, player, 150, seed);

        session.AssertConverges(player);
        Assert.InRange(player.Prediction.Corrections, 0, 60);
        Assert.Empty(session.Dropped);
    }

    [Fact]
    public void ASmallServerCorrectionFadesIn()
    {
        using var session = new PredictionSession();
        session.Network.Network.Latency = TimeSpan.FromMilliseconds(50);
        var player = session.Connect();
        var body = session.ServerBody(player);
        body.Position.X += 1;
        Assert.True(session.Server.SetState(player.ConnectionId, body));

        player.Prediction.TryGetPose(out var last, out _);
        var largest = 0f;
        session.Run(200, () =>
        {
            player.Prediction.TryGetPose(out var shown, out _);
            largest = Math.Max(largest, Vector3.Distance(shown, last));
            last = shown;
        });

        Assert.Equal(1, player.Prediction.Corrections);
        Assert.InRange(largest, .01f, .3f);
        Assert.InRange(Vector3.Distance(body.Position, last), 0, .01f);
    }

    [Fact]
    public void AFarServerCorrectionSnapsAndReplaysUnprocessedInputs()
    {
        using var session = new PredictionSession();
        session.Network.Network.Latency = TimeSpan.FromMilliseconds(100);
        var player = session.Connect();
        player.Input = new Move { Z = 1 };
        session.Run(90);
        var body = session.ServerBody(player);
        body.Position.X += 50;
        session.Server.SetState(player.ConnectionId, body);

        session.Run(30);

        Assert.True(player.Prediction.TryGetPose(out var shown, out _));
        Assert.InRange(shown.X, 49.9f, 50.1f);
        // Still ahead of the server by the inputs on their way to it.
        Assert.True(player.Prediction.State.Position.Z > session.ServerBody(player).Position.Z);
        session.AssertConverges(player);
    }

    [Fact]
    public void AClientRunningFasterThanRealTimeIsDisconnected()
    {
        using var session = new PredictionSession();
        var player = session.Connect();
        var start = session.ServerBody(player).Position;
        player.Input = new Move { X = 1 };
        player.Clock = 2;
        var ticks = 0;
        var travelled = 0f;

        for (; ticks < 2000 && session.Dropped.Count == 0; ticks++)
        {
            session.Run(PredictionSession.StepsPerTick);
            if (session.Server.TryGetState(player.ConnectionId, out var body))
            {
                travelled = body.Position.X - start.X;
                Assert.InRange(travelled, 0, (ticks + 2) * .1f + .01f); // Never faster than the server's clock.
            }
        }

        Assert.Equal((player.ConnectionId, NetworkDisconnectReason.ProtocolError), Assert.Single(session.Dropped));
        Assert.True(travelled > 0);
        Assert.Equal(NetworkClientState.Disconnected, player.Client.State);
    }

    [Fact]
    public void ABurstAfterASilentLinkIsNotTakenForCheating()
    {
        using var session = new PredictionSession();
        var player = session.Connect();
        player.Input = new Move { X = 1 };
        session.Run(90);

        session.Network.Network.Loss = 1;
        session.Run(400);
        session.Network.Network.Loss = 0;
        session.Run(300);

        Assert.Empty(session.Dropped);
        session.AssertConverges(player);
    }

    [Fact]
    public void AStarvedPlayerMovesBrieflyAndThenWaits()
    {
        using var session = new PredictionSession();
        var player = session.Connect();
        player.Input = new Move { X = 1 };
        session.Run(90);
        player.Producing = false;
        session.Run(15); // Lets the buffered inputs run out.
        var before = session.ServerBody(player).Position.X;

        session.Run(300);
        var after = session.ServerBody(player).Position.X;

        Assert.InRange(after - before, 0, (session.Options.MaxSubstitutedTicks + 1) * .1f + .01f);
        session.Run(90);
        Assert.Equal(after, session.ServerBody(player).Position.X);

        player.Producing = true;
        session.Run(150);
        Assert.True(session.ServerBody(player).Position.X > after + 2);
        session.AssertConverges(player);
    }

    [Theory]
    [InlineData(1.01)]
    [InlineData(0.99)]
    public void ClockDriftIsAbsorbed(double clock)
    {
        using var session = new PredictionSession();
        session.Network.Network.Latency = TimeSpan.FromMilliseconds(60);
        var player = session.Connect();
        player.Clock = clock;
        player.Input = new Move { X = 1 };
        session.Run(3000);
        var corrections = player.Prediction.Corrections;

        session.Run(30_000);

        Assert.Empty(session.Dropped);
        Assert.InRange(player.Prediction.Corrections - corrections, 0, 3);
        var behind = player.Prediction.Sequence - session.Server.GetLastProcessedInput(player.ConnectionId);
        Assert.InRange(behind, 1u, 10u);
    }

    [Fact]
    public void MalformedInputIsDroppedAndHostileValuesReachTheSimulationOnly()
    {
        using var session = new PredictionSession();
        var player = session.Connect();
        var connection = player.Client.Connection!;
        player.Producing = false;
        var start = session.ServerBody(player).Position;
        var random = new Random(4);

        for (var i = 0; i < 500; i++)
        {
            var junk = new byte[random.Next(0, 60)];
            random.NextBytes(junk);
            connection.SendDatagram(Wire.Input, junk);
            connection.SendDatagram(Wire.PredictionState, junk);
            session.Run(1);
        }

        Assert.Equal(start, session.ServerBody(player).Position);
        var hostile = new byte[5 + 12];
        hostile[0] = 1;
        hostile[4] = 1;
        BitConverter.TryWriteBytes(hostile.AsSpan(5), float.NaN);
        BitConverter.TryWriteBytes(hostile.AsSpan(9), float.MaxValue);
        connection.SendDatagram(Wire.Input, hostile);
        session.Run(60);
        Assert.True(float.IsFinite(session.ServerBody(player).Position.Z));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DifferentSettingsFailTheConnection(bool predicting)
    {
        using var session = new TestSession();
        NetworkClient client;
        if (predicting)
        {
            _ = new PredictionServer<Move, Body>(session.Server, Walking.Instance);
            client = session.AddClient(beforeConnect: c => _ = new PredictionClient<Move, Body>(c, Walking.Instance,
                new PredictionOptions { TickInterval = TimeSpan.FromMilliseconds(20) }));
        }
        else
        {
            _ = new ReplicationServer(session.Server);
            client = session.AddClient(beforeConnect: c =>
                _ = new ReplicationClient(c, new ReplicationOptions { MaxEntities = 8 }));
        }

        session.Run(20);

        Assert.Equal(NetworkClientState.Disconnected, client.State);
        Assert.Equal(NetworkDisconnectReason.ConfigurationMismatch, Assert.Single(session.ClientEvents[0]).Reason);
        Assert.Equal(0, session.Server.ConnectionCount);
    }

    [Fact]
    public void TwoClientsPredictThemselvesAndSeeEachOther()
    {
        var replicationOptions = ReplicationSession.Defaults(maxEntities: 8);
        using var session = new PredictionSession(seed: 6);
        session.Replication = new ReplicationServer(session.Network.Server, replicationOptions);
        var seen = new List<ReplicationClient>();
        var players = new List<Player>();
        for (var i = 0; i < 2; i++)
            players.Add(session.Connect(c => seen.Add(new ReplicationClient(c, replicationOptions))));
        session.Network.Network.Latency = TimeSpan.FromMilliseconds(40);
        session.Network.Network.Jitter = TimeSpan.FromMilliseconds(30);
        session.Network.Network.Loss = .1;

        players[0].Input = new Move { X = 1 };
        players[1].Input = new Move { Z = -1 };
        session.Run(600);
        players[0].Input = players[1].Input = default;
        session.Run(600);

        for (var i = 0; i < 2; i++)
        {
            var other = players[1 - i];
            var body = session.ServerBody(other);
            Assert.Equal(body.Position, other.Prediction.State.Position);
            Assert.True(body.Position.Length() > 5);
            Assert.True(seen[i].TryGetPose(session.Entities[other.ConnectionId], out var shown, out _));
            Assert.InRange(Vector3.Distance(body.Position, shown), 0, .01f);
        }
    }

    [Fact]
    public void SteadyStatePredictionDoesNotAllocate()
    {
        var options = new NetworkOptions { ProtocolId = 9, Timeout = TimeSpan.FromSeconds(30) };
        var tick = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 30);
        using var server = new NetworkServer(options, new IPEndPoint(IPAddress.Loopback, 0));
        var authority = new PredictionServer<Move, Body>(server, Walking.Instance);
        using var first = new NetworkClient(options);
        using var second = new NetworkClient(options);
        NetworkClient[] clients = [first, second];
        var predictions = new PredictionClient<Move, Body>[2];
        for (var i = 0; i < 2; i++)
        {
            predictions[i] = new PredictionClient<Move, Body>(clients[i], Walking.Instance);
            clients[i].Connect(server.LocalEndPoint!);
        }

        void Run(int ticks)
        {
            for (var t = 0; t < ticks; t++)
            {
                server.Update(tick);
                while (server.TryReceive(out var e))
                    if (e.Type == NetworkEventType.Connected)
                        authority.Add(e.ConnectionId, default);
                authority.Step();
                authority.Send();
                // A forced correction now and then keeps the replay path warm.
                if (t % 20 == 0 && authority.TryGetState(0, out var body))
                {
                    body.Position.X += .5f;
                    authority.SetState(0, body);
                }
                for (var c = 0; c < clients.Length; c++)
                {
                    clients[c].Update(tick);
                    while (clients[c].TryReceive(out _)) { }
                    for (var n = predictions[c].Advance(tick); n > 0; n--)
                        predictions[c].Predict(new Move { X = 1 });
                    predictions[c].TryGetPose(out _, out _);
                }
            }
        }

        Run(300);
        Assert.All(predictions, prediction => Assert.True(prediction.IsActive));
        var corrections = predictions[0].Corrections + predictions[1].Corrections;

        var before = GC.GetAllocatedBytesForCurrentThread();
        Run(300);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(predictions[0].Corrections + predictions[1].Corrections > corrections);
        Assert.Equal(0, allocated);
    }
}
