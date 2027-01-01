using System.Net;
using System.Net.Sockets;

namespace Smoke.Networking;

/// <summary>A non-blocking datagram socket. Tests replace it to simulate a poor link.</summary>
internal interface IDatagramSocket : IDisposable
{
    IPEndPoint LocalEndPoint { get; }

    /// <summary>Returns false when no datagram is pending.</summary>
    bool TryReceive(Span<byte> buffer, SocketAddress from, out int length);

    /// <summary>Sends or silently loses the datagram.</summary>
    void Send(ReadOnlySpan<byte> datagram, SocketAddress to);
}

internal sealed class UdpDatagramSocket : IDatagramSocket
{
    private const int SocketBufferSize = 1024 * 1024;
    private readonly Socket _socket;

    public UdpDatagramSocket(IPEndPoint endPoint)
    {
        _socket = new Socket(endPoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            _socket.Blocking = false;
            _socket.ReceiveBufferSize = SocketBufferSize;
            _socket.SendBufferSize = SocketBufferSize;
            // Windows reports an ICMP port unreachable reply as a reset of the next receive. Turn that off.
            if (OperatingSystem.IsWindows())
                _socket.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
            _socket.Bind(endPoint);
            LocalEndPoint = (IPEndPoint)_socket.LocalEndPoint!;
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
    }

    public IPEndPoint LocalEndPoint { get; }

    public bool TryReceive(Span<byte> buffer, SocketAddress from, out int length)
    {
        length = 0;
        if (!_socket.Poll(0, SelectMode.SelectRead))
            return false;
        try
        {
            length = _socket.ReceiveFrom(buffer, SocketFlags.None, from);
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

    public void Send(ReadOnlySpan<byte> datagram, SocketAddress to)
    {
        try
        {
            _socket.SendTo(datagram, SocketFlags.None, to);
        }
        catch (SocketException)
        {
            // A full buffer or an unreachable network is the same as loss.
        }
    }

    public void Dispose() => _socket.Dispose();
}
