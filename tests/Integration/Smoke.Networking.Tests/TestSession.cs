using Xunit;

namespace Smoke.Networking.Tests;

internal sealed record Received(NetworkEventType Type, int ConnectionId, NetworkDelivery Delivery,
    NetworkDisconnectReason Reason, byte[] Data);

/// <summary>A server and its clients on a simulated link, stepped together.</summary>
internal sealed class TestSession : IDisposable
{
    public static readonly TimeSpan Step = TimeSpan.FromMilliseconds(10);

    public TestSession(NetworkOptions? options = null, int seed = 1, INetworkAuthenticator? authenticator = null,
        NetworkServerKey? key = null)
    {
        Options = options ?? new NetworkOptions { ProtocolId = 0x534D4F4B };
        Network = new SimulatedNetwork(seed);
        var transport = Network.Open();
        ServerAddress = transport.Address;
        Server = new NetworkServer(Options, transport, authenticator, key);
    }

    public NetworkOptions Options { get; }
    public SimulatedNetwork Network { get; }
    public NetworkServer Server { get; }
    public NetworkAddress ServerAddress { get; }
    public List<NetworkClient> Clients { get; } = [];
    public List<Received> ServerEvents { get; } = [];
    public List<List<Received>> ClientEvents { get; } = [];

    public NetworkClient AddClient(NetworkOptions? options = null, Action<NetworkClient>? beforeConnect = null,
        ConnectCredentials? credentials = null)
    {
        var client = new NetworkClient(options ?? Options, Network.Open());
        Clients.Add(client);
        ClientEvents.Add([]);
        beforeConnect?.Invoke(client);
        client.Connect(ServerAddress, credentials);
        return client;
    }

    public NetworkClient Connect()
    {
        var client = AddClient();
        RunUntil(() => client.State == NetworkClientState.Connected && Server.ConnectionCount == Clients.Count);
        return client;
    }

    public void Run(int steps = 1)
    {
        for (var i = 0; i < steps; i++)
        {
            Network.Advance(Step);
            Server.Update(Step);
            while (Server.TryReceive(out var e))
                ServerEvents.Add(Copy(e));
            for (var c = 0; c < Clients.Count; c++)
            {
                Clients[c].Update(Step);
                while (Clients[c].TryReceive(out var e))
                    ClientEvents[c].Add(Copy(e));
            }
        }
    }

    public void RunUntil(Func<bool> done, int maxSteps = 20_000)
    {
        for (var i = 0; i < maxSteps && !done(); i++)
            Run();
        Assert.True(done(), "The condition was not met in time.");
    }

    public static List<byte[]> Messages(List<Received> events, NetworkDelivery delivery) =>
        [.. events.Where(e => e.Type == NetworkEventType.Message && e.Delivery == delivery).Select(e => e.Data)];

    public void Dispose()
    {
        foreach (var client in Clients)
            client.Dispose();
        Server.Dispose();
    }

    private static Received Copy(NetworkEvent e) => new(e.Type, e.ConnectionId, e.Delivery, e.Reason, e.Data.ToArray());
}
