using System.Net;
using System.Net.Sockets;

namespace Smoke.Networking;

/// <summary>A non-blocking UDP socket, the transport that <see cref="NetworkServer"/> and <see cref="NetworkClient"/> use by default.</summary>
public sealed class UdpDatagramTransport : IDatagramTransport
{
    private const int SocketBufferSize = 1024 * 1024;
    // The sizes of the system's socket address structures.
    private const int IPv4AddressSize = 16;
    private const int IPv6AddressSize = 28;

    private readonly Socket _socket;
    // Reused so that neither direction allocates.
    private readonly SocketAddress _from;
    private readonly SocketAddress _to;

    /// <summary>Binds a socket. Use port 0 to let the system choose one.</summary>
    public UdpDatagramTransport(IPEndPoint localEndPoint)
    {
        ArgumentNullException.ThrowIfNull(localEndPoint);
        _from = new SocketAddress(localEndPoint.AddressFamily);
        _to = new SocketAddress(localEndPoint.AddressFamily);
        _socket = new Socket(localEndPoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            _socket.Blocking = false;
            _socket.ReceiveBufferSize = SocketBufferSize;
            _socket.SendBufferSize = SocketBufferSize;
            // Windows reports an ICMP port unreachable reply as a reset of the next receive. Turn that off.
            if (OperatingSystem.IsWindows())
                _socket.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
            _socket.Bind(localEndPoint);
            LocalEndPoint = (IPEndPoint)_socket.LocalEndPoint!;
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
    }

    /// <summary>The bound address and port.</summary>
    public IPEndPoint LocalEndPoint { get; }

    public int MaxDatagramSize => NetworkOptions.MaxDatagramSize;

    /// <summary>The address of an IP end point, to compare with or send to.</summary>
    public static NetworkAddress GetAddress(IPEndPoint endPoint)
    {
        ArgumentNullException.ThrowIfNull(endPoint);
        var address = endPoint.Serialize();
        return new NetworkAddress(address.Buffer.Span[..address.Size]);
    }

    /// <summary>The IP end point of an address made by this transport.</summary>
    /// <exception cref="ArgumentException">The address is not a UDP address.</exception>
    public static IPEndPoint GetEndPoint(in NetworkAddress address)
    {
        var (family, any) = address.Length switch
        {
            IPv4AddressSize => (AddressFamily.InterNetwork, IPAddress.Any),
            IPv6AddressSize => (AddressFamily.InterNetworkV6, IPAddress.IPv6Any),
            _ => throw new ArgumentException("Not a UDP address.", nameof(address)),
        };
        var socketAddress = new SocketAddress(family, address.Length);
        address.CopyTo(socketAddress.Buffer.Span);
        return (IPEndPoint)new IPEndPoint(any, 0).Create(socketAddress);
    }

    public bool TryReceive(Span<byte> buffer, out NetworkAddress from, out int length)
    {
        from = default;
        length = 0;
        if (!_socket.Poll(0, SelectMode.SelectRead))
            return false;
        try
        {
            length = _socket.ReceiveFrom(buffer, SocketFlags.None, _from);
            from = new NetworkAddress(_from.Buffer.Span[.._from.Size]);
            return true;
        }
        catch (SocketException error) when (error.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
        {
            // Report an empty datagram, which the caller drops, and keep reading.
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    public void Send(ReadOnlySpan<byte> datagram, in NetworkAddress to)
    {
        if (to.Length != _to.Size)
            return; // Another address family cannot be reached from this socket.
        to.CopyTo(_to.Buffer.Span);
        try
        {
            _socket.SendTo(datagram, SocketFlags.None, _to);
        }
        catch (SocketException)
        {
            // A full buffer or an unreachable network is the same as loss.
        }
    }

    public void Dispose() => _socket.Dispose();
}
