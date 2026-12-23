using System.Buffers;
using System.IO.Compression;

namespace Smoke.Core;

/// <summary>
/// Reusable Zstandard encoder/decoder wrapper that resets native contexts across streaming calls
/// to avoid per-chunk native context allocations.
/// </summary>
public sealed class ZstandardCodecBuffer : IDisposable
{
    private ZstandardEncoder _encoder;
    private ZstandardDecoder _decoder;
    private bool _disposed;

    public ZstandardCodecBuffer(int quality = 3)
    {
        _encoder = new ZstandardEncoder(quality);
        _decoder = new ZstandardDecoder();
    }

    /// <summary>Creates a reusable Zstandard codec bound to a pre-trained <see cref="ZstandardDictionary"/>.</summary>
    public ZstandardCodecBuffer(ZstandardDictionary dictionary, int quality = 3)
    {
        ArgumentNullException.ThrowIfNull(dictionary);
        _encoder = new ZstandardEncoder(new ZstandardCompressionOptions
        {
            Quality = quality,
            Dictionary = dictionary
        });
        _decoder = new ZstandardDecoder(dictionary);
    }

    /// <summary>Compresses <paramref name="source"/> into <paramref name="destination"/>, resetting the encoder for reuse.</summary>
    public bool TryCompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _encoder.Reset();
        var status = _encoder.Compress(source, destination, out var consumed, out bytesWritten, isFinalBlock: true);
        return status == OperationStatus.Done && consumed == source.Length;
    }

    /// <summary>Decompresses <paramref name="source"/> into <paramref name="destination"/>, resetting the decoder for reuse.</summary>
    public bool TryDecompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _decoder.Reset();
        var status = _decoder.Decompress(source, destination, out var consumed, out bytesWritten);
        return status == OperationStatus.Done && consumed == source.Length;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _encoder.Dispose();
        _decoder.Dispose();
    }
}
