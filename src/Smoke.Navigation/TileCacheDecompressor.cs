using DotRecast.Core;
using DotRecast.Core.Compression;
using DotRecast.Detour.TileCache.Io.Compress;

namespace Smoke.Navigation;

/// <summary>FastLZ for one tile cache. A tile that changes again and again decompresses into the same buffer, because the cache copies what it reads.</summary>
internal sealed class TileCacheDecompressor : IRcCompressor
{
    private byte[] _output = [];

    public byte[] Compress(byte[] data) => DtTileCacheFastLzCompressor.Shared.Compress(data);

    public byte[] Decompress(byte[] data) => DtTileCacheFastLzCompressor.Shared.Decompress(data);

    public byte[] Decompress(byte[] data, int offset, int length, int outputLength)
    {
        if (_output.Length != outputLength)
            _output = new byte[outputLength];
        FastLZ.Decompress(data, offset, length, _output, 0, outputLength);
        return _output;
    }
}
