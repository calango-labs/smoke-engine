namespace Smoke.Networking.Tests;

/// <summary>An in-memory link with seeded loss, duplication, latency and jitter, which reorders datagrams.</summary>
internal sealed class SimulatedNetwork(int seed = 1)
{
    private readonly Random _random = new(seed);
    private readonly Dictionary<NetworkAddress, Transport> _transports = [];
    private ulong _nextId = 1;

    public double Loss { get; set; }
    public double Duplication { get; set; }
    public TimeSpan Latency { get; set; }
    public TimeSpan Jitter { get; set; }
    public TimeSpan Now { get; private set; }

    /// <summary>Alters a datagram on the link, as an attacker who sits on the path would.</summary>
    public Func<byte[], byte[]>? Tamper { get; set; }
    public List<(NetworkAddress From, NetworkAddress To, byte[] Data)> Sent { get; } = [];

    public void Advance(TimeSpan elapsed) => Now += elapsed;

    public Transport Open()
    {
        var transport = new Transport(this, NetworkAddress.FromId(_nextId++));
        _transports.Add(transport.Address, transport);
        return transport;
    }

    public void Inject(NetworkAddress from, NetworkAddress to, ReadOnlySpan<byte> data)
    {
        if (_transports.TryGetValue(to, out var transport))
            transport.Inbox.Add((Now, from, data.ToArray()));
    }

    private void Send(NetworkAddress from, NetworkAddress to, ReadOnlySpan<byte> data)
    {
        Sent.Add((from, to, data.ToArray()));
        if (Tamper is not null)
            data = Tamper(data.ToArray());
        var copies = _random.NextDouble() < Duplication ? 2 : 1;
        for (var i = 0; i < copies; i++)
        {
            if (_random.NextDouble() < Loss || !_transports.TryGetValue(to, out var transport))
                continue;
            transport.Inbox.Add((Now + Latency + Jitter * _random.NextDouble(), from, data.ToArray()));
        }
    }

    internal sealed class Transport(SimulatedNetwork network, NetworkAddress address) : IDatagramTransport
    {
        public List<(TimeSpan At, NetworkAddress From, byte[] Data)> Inbox { get; } = [];
        public NetworkAddress Address => address;
        public int MaxDatagramSize => NetworkOptions.MaxDatagramSize;

        public bool TryReceive(Span<byte> buffer, out NetworkAddress from, out int length)
        {
            var next = -1;
            for (var i = 0; i < Inbox.Count; i++)
                if (Inbox[i].At <= network.Now && (next < 0 || Inbox[i].At < Inbox[next].At))
                    next = i;
            from = default;
            length = 0;
            if (next < 0)
                return false;
            var (_, sender, data) = Inbox[next];
            Inbox.RemoveAt(next);
            from = sender;
            data.CopyTo(buffer);
            length = data.Length;
            return true;
        }

        public void Send(ReadOnlySpan<byte> datagram, in NetworkAddress to) => network.Send(address, to, datagram);

        public void Dispose() => network._transports.Remove(address);
    }
}
