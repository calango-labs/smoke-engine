using System.Runtime.CompilerServices;

namespace Smoke.Networking;

/// <summary>
/// Identifies a peer of an <see cref="IDatagramTransport"/>. Only the transport that made it knows what the bytes
/// mean: a socket address, a relay's player identifier or a slot in memory. It is a value, so creating, copying and
/// comparing it does not allocate.
/// </summary>
public readonly struct NetworkAddress : IEquatable<NetworkAddress>
{
    /// <summary>The most bytes an address holds.</summary>
    public const int MaxSize = 32;

    private readonly Storage _bytes;
    private readonly byte _length;

    /// <summary>Copies the bytes that identify a peer. Addresses are equal when their bytes are equal.</summary>
    /// <exception cref="ArgumentOutOfRangeException">There are more than <see cref="MaxSize"/> bytes.</exception>
    public NetworkAddress(ReadOnlySpan<byte> bytes)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bytes.Length, MaxSize, nameof(bytes));
        bytes.CopyTo(_bytes);
        _length = (byte)bytes.Length;
    }

    /// <summary>An address made of a 64-bit identifier, little endian.</summary>
    public static NetworkAddress FromId(ulong id)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        Wire.WriteU64(bytes, 0, id);
        return new NetworkAddress(bytes);
    }

    /// <summary>The number of bytes. Zero only for the default value, which identifies no peer.</summary>
    public int Length => _length;

    /// <summary>Reads the identifier of an address of eight bytes, as <see cref="FromId"/> makes.</summary>
    public bool TryGetId(out ulong id)
    {
        id = _length == sizeof(ulong) ? Wire.ReadU64(_bytes, 0) : 0;
        return _length == sizeof(ulong);
    }

    /// <summary>Copies the <see cref="Length"/> bytes.</summary>
    /// <exception cref="ArgumentException">The destination is too small.</exception>
    public void CopyTo(Span<byte> destination) => ((ReadOnlySpan<byte>)_bytes)[.._length].CopyTo(destination);

    public bool Equals(NetworkAddress other) =>
        ((ReadOnlySpan<byte>)_bytes)[.._length].SequenceEqual(((ReadOnlySpan<byte>)other._bytes)[..other._length]);

    public override bool Equals(object? obj) => obj is NetworkAddress other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.AddBytes(((ReadOnlySpan<byte>)_bytes)[.._length]);
        return hash.ToHashCode();
    }

    /// <summary>The bytes in hexadecimal.</summary>
    public override string ToString() => Convert.ToHexString(((ReadOnlySpan<byte>)_bytes)[.._length]);

    public static bool operator ==(NetworkAddress left, NetworkAddress right) => left.Equals(right);

    public static bool operator !=(NetworkAddress left, NetworkAddress right) => !left.Equals(right);

    [InlineArray(MaxSize)]
    private struct Storage
    {
        private byte _first;
    }
}
