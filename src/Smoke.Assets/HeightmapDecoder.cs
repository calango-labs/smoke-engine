using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Smoke.Assets;

/// <summary>Decodes Zstandard-compressed unsigned 16-bit terrain samples into an exact-size buffer.</summary>
public static class HeightmapDecoder
{
    public static void Decode(ReadOnlySpan<byte> source, Span<ushort> destination)
    {
        var bytes = MemoryMarshal.AsBytes(destination);
        if (!ZstandardDecoder.TryDecompress(source, bytes, out var written) || written != bytes.Length)
            throw new InvalidDataException("Expected exactly one height per terrain sample.");
    }

    public static void Decode(Stream source, Span<ushort> destination)
    {
        using var compressed = new ZstandardStream(source, CompressionMode.Decompress, leaveOpen: true);
        compressed.ReadExactly(MemoryMarshal.AsBytes(destination));
        if (compressed.ReadByte() != -1)
            throw new InvalidDataException("The baked heightfield contains excess data.");
    }
}
