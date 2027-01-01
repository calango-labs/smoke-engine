using System.Net;
using System.Net.Sockets;

namespace Smoke.Networking.Tests;

/// <summary>An in-memory link with seeded loss, duplication, latency and jitter, which reorders datagrams.</summary>
internal sealed class SimulatedNetwork(int seed = 1)
{
    private readonly Random _random = new(seed);
    private readonly Dictionary<IPEndPoint, Socket_> _sockets = [];
    private int _port = 1000;

    public double Loss { get; set; }
    public double Duplication { get; set; }
    public TimeSpan Latency { get; set; }
    public TimeSpan Jitter { get; set; }
    public TimeSpan Now { get; private set; }
    public List<(IPEndPoint From, IPEndPoint To, byte[] Data)> Sent { get; } = [];

    public void Advance(TimeSpan elapsed) => Now += elapsed;

    public IDatagramSocket Open()
    {
        var socket = new Socket_(this, new IPEndPoint(IPAddress.Loopback, _port++));
        _sockets.Add(socket.LocalEndPoint, socket);
        return socket;
    }

    public void Inject(IPEndPoint from, IPEndPoint to, ReadOnlySpan<byte> data)
    {
        if (_sockets.TryGetValue(to, out var socket))
            socket.Inbox.Add((Now, from, data.ToArray()));
    }

    private void Send(IPEndPoint from, IPEndPoint to, ReadOnlySpan<byte> data)
    {
        Sent.Add((from, to, data.ToArray()));
        var copies = _random.NextDouble() < Duplication ? 2 : 1;
        for (var i = 0; i < copies; i++)
        {
            if (_random.NextDouble() < Loss || !_sockets.TryGetValue(to, out var socket))
                continue;
            socket.Inbox.Add((Now + Latency + Jitter * _random.NextDouble(), from, data.ToArray()));
        }
    }

    private sealed class Socket_(SimulatedNetwork network, IPEndPoint endPoint) : IDatagramSocket
    {
        public List<(TimeSpan At, IPEndPoint From, byte[] Data)> Inbox { get; } = [];
        public IPEndPoint LocalEndPoint => endPoint;

        public bool TryReceive(Span<byte> buffer, SocketAddress from, out int length)
        {
            var next = -1;
            for (var i = 0; i < Inbox.Count; i++)
                if (Inbox[i].At <= network.Now && (next < 0 || Inbox[i].At < Inbox[next].At))
                    next = i;
            length = 0;
            if (next < 0)
                return false;
            var (_, sender, data) = Inbox[next];
            Inbox.RemoveAt(next);
            var address = sender.Serialize();
            from.Size = address.Size;
            address.Buffer[..address.Size].CopyTo(from.Buffer);
            data.CopyTo(buffer);
            length = data.Length;
            return true;
        }

        public void Send(ReadOnlySpan<byte> datagram, SocketAddress to) =>
            network.Send(endPoint, (IPEndPoint)new IPEndPoint(IPAddress.Any, 0).Create(to), datagram);

        public void Dispose() => network._sockets.Remove(endPoint);
    }
}
