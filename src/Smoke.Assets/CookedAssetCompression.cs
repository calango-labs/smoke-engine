using System.Buffers;
using System.IO.Compression;

namespace Smoke.Assets;

/// <summary>
/// Built-in .NET 11 Zstandard compression helpers for cooked asset, mesh, and animation payloads
/// with zero third-party native dependencies and full Native AOT compatibility.
/// </summary>
public static class CookedAssetCompression
{
    public static byte[] Compress(ReadOnlySpan<byte> source, int quality = 6)
    {
        if (source.IsEmpty)
            return [];

        using var output = new MemoryStream(Math.Max(64, source.Length / 2));
        using (var zstd = new ZstandardStream(output, new ZstandardCompressionOptions { Quality = Math.Clamp(quality, 1, 22) }, leaveOpen: true))
            zstd.Write(source);
        return output.ToArray();
    }

    public static byte[] Decompress(ReadOnlySpan<byte> compressed)
    {
        if (compressed.IsEmpty)
            return [];

        var rentedInput = ArrayPool<byte>.Shared.Rent(compressed.Length);
        try
        {
            compressed.CopyTo(rentedInput);
            using var input = new MemoryStream(rentedInput, 0, compressed.Length, writable: false);
            using var zstd = new ZstandardStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream(Math.Max(64, compressed.Length * 2));
            zstd.CopyTo(output);
            return output.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedInput);
        }
    }

    public static bool TryCompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten) =>
        ZstandardEncoder.TryCompress(source, destination, out bytesWritten);

    public static bool TryDecompress(ReadOnlySpan<byte> compressed, Span<byte> destination, out int bytesWritten) =>
        ZstandardDecoder.TryDecompress(compressed, destination, out bytesWritten);
}
