namespace Smoke.Networking;

/// <summary>
/// Carries datagrams for a <see cref="NetworkServer"/> or a <see cref="NetworkClient"/>. Implement it to replace UDP,
/// for example with a relay or an in-process link.
/// </summary>
/// <remarks>
/// <para>
/// Delivery is unreliable. A datagram may be lost, duplicated, delayed or reordered, and the caller recovers from all of
/// these. A datagram that arrives should arrive whole and unchanged. A damaged one can break the connection.
/// </para>
/// <para>
/// No method may block or wait for the network. The server or client calls them on the thread that calls it, one at a
/// time, so an implementation needs no locks of its own unless it shares state with another thread. Do not call the
/// server or client from inside them. A network failure is reported as loss, not as an exception. An exception reaches
/// whoever called the server or client.
/// </para>
/// <para>
/// The server or client that receives a transport owns it and disposes it once, after its last call. One transport
/// serves one server or client.
/// </para>
/// <para>
/// A peer must have the same <see cref="NetworkAddress"/> in every datagram, and a client must see the server under the
/// address it connected to. A server keeps no state for an address until a datagram it sent there is answered.
/// </para>
/// </remarks>
public interface IDatagramTransport : IDisposable
{
    /// <summary>
    /// The largest datagram the transport carries. It must be at least <see cref="NetworkOptions.MaxDatagramSize"/>,
    /// or the server or client rejects the transport. A link with a smaller limit has to split datagrams itself.
    /// </summary>
    int MaxDatagramSize { get; }

    /// <summary>Takes one pending datagram.</summary>
    /// <param name="buffer">
    /// Receives the datagram. It holds at least <see cref="NetworkOptions.MaxDatagramSize"/> bytes. Drop a datagram
    /// that does not fit.
    /// </param>
    /// <param name="from">The sender.</param>
    /// <param name="length">The number of bytes written. The caller ignores an empty or oversized datagram.</param>
    /// <returns>False when nothing is pending.</returns>
    bool TryReceive(Span<byte> buffer, out NetworkAddress from, out int length);

    /// <summary>Sends or silently loses a datagram of at most <see cref="NetworkOptions.MaxDatagramSize"/> bytes.</summary>
    /// <param name="datagram">The caller reuses this memory, so copy whatever is sent later.</param>
    /// <param name="to">The receiver.</param>
    void Send(ReadOnlySpan<byte> datagram, in NetworkAddress to);
}
