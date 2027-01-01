using System.Numerics;

namespace Smoke.Networking.Tests;

internal struct Move
{
    public float X;
    public float Z;
    public byte Jump;
}

internal struct Body
{
    public Vector3 Position;
    public float Fall;
}

/// <summary>Walking and jumping on a flat floor, one metre per tick at full speed on an axis.</summary>
internal sealed class Walking : IPredictionSimulation<Move, Body>
{
    public static readonly Walking Instance = new();

    public void Step(ref Body state, in Move input)
    {
        state.Position.X += Axis(input.X) * .1f;
        state.Position.Z += Axis(input.Z) * .1f;
        if (input.Jump == 1 && state.Position.Y == 0)
            state.Fall = .3f;
        state.Position.Y = Math.Max(0, state.Position.Y + state.Fall);
        state.Fall = state.Position.Y == 0 ? 0 : state.Fall - .05f;
    }

    public bool Matches(in Body predicted, in Body authoritative) =>
        predicted.Position == authoritative.Position && predicted.Fall == authoritative.Fall;

    public PredictedPose GetPose(in Body state) => new(state.Position, Quaternion.Identity);

    public Move Substitute(in Move last) => last with { Jump = 0 };

    private static float Axis(float value) => float.IsFinite(value) ? Math.Clamp(value, -1, 1) : 0;
}

internal sealed class Player(NetworkClient client, PredictionClient<Move, Body> prediction)
{
    public NetworkClient Client => client;
    public PredictionClient<Move, Body> Prediction => prediction;
    public Move Input;
    public double Clock = 1; // The speed of this machine's clock.
    public bool Producing = true;
    public int ConnectionId;
}

/// <summary>A predicting server and its clients. The server ticks every third network step.</summary>
internal sealed class PredictionSession : IDisposable
{
    public const int StepsPerTick = 3;

    private int _steps;

    public PredictionSession(PredictionOptions? options = null, int seed = 1)
    {
        Options = options ?? Defaults();
        Network = new TestSession(seed: seed);
        Server = new PredictionServer<Move, Body>(Network.Server, Walking.Instance, Options);
    }

    public static PredictionOptions Defaults() => new() { TickInterval = TestSession.Step * StepsPerTick };

    public PredictionOptions Options { get; }
    public TestSession Network { get; }
    public PredictionServer<Move, Body> Server { get; }
    public List<Player> Players { get; } = [];
    public List<(int ConnectionId, NetworkDisconnectReason Reason)> Dropped { get; } = [];
    public ReplicationServer? Replication { get; set; }
    public Dictionary<int, NetworkEntityId> Entities { get; } = [];

    public Player Connect(Action<NetworkClient>? beforeConnect = null)
    {
        PredictionClient<Move, Body>? prediction = null;
        var client = Network.AddClient(beforeConnect: c =>
        {
            prediction = new PredictionClient<Move, Body>(c, Walking.Instance, Options);
            beforeConnect?.Invoke(c);
        });
        var player = new Player(client, prediction!) { ConnectionId = Players.Count };
        Players.Add(player);
        for (var i = 0; i < 1000 && !prediction!.IsActive; i++)
            Run(1);
        Xunit.Assert.True(prediction!.IsActive, "The player did not start.");
        return player;
    }

    public void Run(int steps, Action? afterStep = null)
    {
        for (var i = 0; i < steps; i++)
        {
            Network.Network.Advance(TestSession.Step);
            Network.Server.Update(TestSession.Step);
            while (Network.Server.TryReceive(out var e))
            {
                if (e.Type == NetworkEventType.Connected)
                {
                    Server.Add(e.ConnectionId, new Body { Position = new(e.ConnectionId * 10, 0, 0) });
                    if (Replication is not null)
                        Entities[e.ConnectionId] = Replication.Spawn(1, default, Quaternion.Identity);
                }
                else if (e.Type == NetworkEventType.Disconnected)
                {
                    Dropped.Add((e.ConnectionId, e.Reason));
                }
            }
            if (++_steps % StepsPerTick == 0)
            {
                Server.Step();
                Server.Send();
                if (Replication is not null)
                {
                    foreach (var (id, entity) in Entities)
                        if (Server.TryGetState(id, out var state))
                            Replication.SetPose(entity, state.Position, Quaternion.Identity);
                    Replication.Send();
                }
            }
            foreach (var player in Players)
            {
                var elapsed = TestSession.Step * player.Clock;
                player.Client.Update(elapsed);
                while (player.Client.TryReceive(out _)) { }
                if (!player.Producing)
                    continue;
                for (var ticks = player.Prediction.Advance(elapsed); ticks > 0; ticks--)
                    player.Prediction.Predict(player.Input);
            }
            afterStep?.Invoke();
        }
    }

    public Body ServerBody(Player player)
    {
        Xunit.Assert.True(Server.TryGetState(player.ConnectionId, out var state));
        return state;
    }

    /// <summary>Stands still until nothing is in flight, then compares both sides exactly.</summary>
    public void AssertConverges(Player player)
    {
        player.Input = default;
        player.Producing = true;
        Run(600);
        Xunit.Assert.Equal(ServerBody(player).Position, player.Prediction.State.Position);
    }

    public void Dispose() => Network.Dispose();
}
