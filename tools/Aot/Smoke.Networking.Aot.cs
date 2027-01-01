#!/usr/bin/env dotnet
#:property PublishAot=true
#:property IsAotCompatible=true
#:project ../../src/Smoke.Networking/Smoke.Networking.csproj

// A server and two clients over loopback UDP with transport, replication and prediction. The clients join with connect
// tokens and pin the server's key.
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using Smoke.Networking;

var options = new NetworkOptions { ProtocolId = 0x414F5431, Timeout = TimeSpan.FromSeconds(30) };
var tick = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 30);
var walking = new Walking();

var backendKey = RandomNumberGenerator.GetBytes(ConnectToken.KeySize);
using var tokens = new ConnectTokenAuthenticator(backendKey, options.ProtocolId);
using var created = NetworkServerKey.Create();
using var serverKey = NetworkServerKey.ImportPkcs8(created.ExportPkcs8());
using var server = new NetworkServer(options, new IPEndPoint(IPAddress.Loopback, 0), tokens, serverKey);
var replication = new ReplicationServer(server);
var authority = new PredictionServer<Move, Body>(server, walking);
var players = new NetworkEntityId[2];
var connected = 0;

using var first = new NetworkClient(options);
using var second = new NetworkClient(options);
NetworkClient[] clients = [first, second];
var worlds = new ReplicationClient[2];
var predictions = new PredictionClient<Move, Body>[2];
for (var i = 0; i < clients.Length; i++)
{
    worlds[i] = new ReplicationClient(clients[i]);
    predictions[i] = new PredictionClient<Move, Body>(clients[i], walking);
    var credentials = ConnectToken.Issue(backendKey, options.ProtocolId, (ulong)(100 + i), DateTimeOffset.UtcNow.AddMinutes(1),
        serverPublicKey: serverKey.PublicKey);
    clients[i].Connect(server.LocalEndPoint!, credentials);
}

Run(300, new Move { X = 1, Z = .5f });
Require(server.TryGetPlayer(0, out var player) && player.Id is 100 or 101, "The token identifies the player.");
Require(connected == 2 && predictions[0].IsActive && predictions[1].IsActive, "Both players start.");
Require(predictions[0].State.Position.X > 5, "Predicted players move.");

authority.TryGetState(0, out var pushed);
pushed.Position.Z += 1;
authority.SetState(0, pushed);
Run(60, default);

var before = GC.GetAllocatedBytesForCurrentThread();
Run(300, default);
var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
Require(allocated == 0, $"Steady state allocated {allocated} bytes.");

for (var i = 0; i < 2; i++)
{
    authority.TryGetState(i, out var body);
    Require(predictions[i].State.Position == body.Position, "Prediction matches the server.");
    Require(worlds[1 - i].TryGetPose(players[i], out var seen, out _) &&
        Vector3.Distance(seen, body.Position) < .01f, "The other client sees the player.");
}
Require(predictions[0].Corrections + predictions[1].Corrections > 0, "The server correction reached its client.");

Console.WriteLine("Native AOT encryption, tokens, server key, transport, replication, prediction, reconciliation and zero allocations: PASS");

void Run(int ticks, Move input)
{
    for (var t = 0; t < ticks; t++)
    {
        server.Update(tick);
        while (server.TryReceive(out var e))
        {
            if (e.Type != NetworkEventType.Connected)
                continue;
            connected++;
            authority.Add(e.ConnectionId, default);
            players[e.ConnectionId] = replication.Spawn(0, default, Quaternion.Identity);
        }
        authority.Step();
        authority.Send();
        for (var i = 0; i < players.Length; i++)
            if (authority.TryGetState(i, out var body))
                replication.SetPose(players[i], body.Position, Quaternion.Identity);
        replication.Send();

        for (var i = 0; i < clients.Length; i++)
        {
            clients[i].Update(tick);
            while (clients[i].TryReceive(out _)) { }
            while (worlds[i].TryReceive(out _)) { }
            for (var due = predictions[i].Advance(tick); due > 0; due--)
                predictions[i].Predict(input);
            predictions[i].TryGetPose(out _, out _);
        }
    }
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

struct Move
{
    public float X;
    public float Z;
}

struct Body
{
    public Vector3 Position;
}

sealed class Walking : IPredictionSimulation<Move, Body>
{
    public void Step(ref Body state, in Move input)
    {
        state.Position.X += Axis(input.X) * .1f;
        state.Position.Z += Axis(input.Z) * .1f;
    }

    public bool Matches(in Body predicted, in Body authoritative) => predicted.Position == authoritative.Position;

    public PredictedPose GetPose(in Body state) => new(state.Position, Quaternion.Identity);

    private static float Axis(float value) => float.IsFinite(value) ? Math.Clamp(value, -1, 1) : 0;
}
