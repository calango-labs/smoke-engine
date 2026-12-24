using Smoke.Graphics.Abstractions;
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Smoke.Assets;

/// <summary>
/// Local disk cache for runtime-cooked GPU assets (BCn-compressed <see cref="StaticModelAsset"/> models and
/// layered terrain splat texture arrays). Avoids re-decoding PNGs and re-running CPU block compression on every boot.
/// </summary>
public static class CookedAssetCache
{
    private const uint LayeredMagic = 0x4C4B4D53u; // "SMKL"
    private const uint BlobMagic = 0x424B4D53u; // "SMKB"
    private const ushort LayeredVersion = 1;
    private static readonly Lazy<string?> DefaultCacheDirectory = new(ResolveDefaultCacheDirectory);

    public static bool IsEnabled =>
        !string.Equals(Environment.GetEnvironmentVariable("SMOKE_ASSET_CACHE"), "0", StringComparison.Ordinal);

    /// <summary>
    /// Loads a <see cref="StaticModelAsset"/> with GPU-compressed textures, reusing a cached <c>.smasset</c> on disk
    /// keyed by source path, file length, and last-write timestamp when available.
    /// </summary>
    public static StaticModelAsset LoadStaticModelCompressed(string path, string? cacheDirectory = null)
    {
        if (Path.GetExtension(path).Equals(StaticModelAsset.CookedExtension, StringComparison.OrdinalIgnoreCase))
            return StaticModelAsset.Load(path);

        var root = IsEnabled ? (cacheDirectory ?? DefaultCacheDirectory.Value) : null;
        string? cachePath = null;
        if (root is not null)
        {
            var info = new FileInfo(path);
            if (info.Exists)
            {
                // Include CookedLayoutTag so schema/data additions (colliders, sockets) never reuse stale cache entries.
                var key = ComputeFileKey($"smasset-v{StaticModelAsset.CookedVersion}-{StaticModelAsset.CookedLayoutTag}-bc-colliders-sockets", info.FullName, info.Length, info.LastWriteTimeUtc.Ticks);
                var safeName = SanitizeFileStem(Path.GetFileNameWithoutExtension(info.Name));
                cachePath = Path.Combine(root, "models", $"{safeName}_{key}{StaticModelAsset.CookedExtension}");
                if (File.Exists(cachePath))
                {
                    try
                    {
                        return StaticModelAsset.Load(cachePath);
                    }
                    catch
                    {
                        try { File.Delete(cachePath); } catch { }
                    }
                }
            }
        }

        var asset = StaticModelAsset.Load(path).CompressTexturesForGpu();
        if (cachePath is not null && CanCacheImages(asset.Images))
        {
            try
            {
                asset.WriteCookedPrecompressed(cachePath);
            }
            catch
            {
                // Best-effort cache write; ignore races or read-only filesystems.
            }
        }
        return asset;
    }

    /// <summary>
    /// Loads a cached precompressed <see cref="StaticModelAsset"/> keyed by <paramref name="sourcePaths"/>, or invokes
    /// <paramref name="buildCompressed"/> on a cache miss and persists the result to disk.
    /// </summary>
    public static StaticModelAsset LoadOrBuildStaticModel(
        string namePrefix,
        string tag,
        ReadOnlySpan<string?> sourcePaths,
        Func<StaticModelAsset> buildCompressed,
        string? cacheDirectory = null)
    {
        var root = IsEnabled ? (cacheDirectory ?? DefaultCacheDirectory.Value) : null;
        string? cachePath = null;
        if (root is not null)
        {
            var key = ComputeMultiFileKey(tag, sourcePaths);
            cachePath = Path.Combine(root, "models", $"{SanitizeFileStem(namePrefix)}_{key}{StaticModelAsset.CookedExtension}");
            if (File.Exists(cachePath))
            {
                try
                {
                    return StaticModelAsset.Load(cachePath);
                }
                catch
                {
                    try { File.Delete(cachePath); } catch { }
                }
            }
        }

        var asset = buildCompressed();
        if (cachePath is not null && CanCacheImages(asset.Images))
        {
            try
            {
                asset.WriteCookedPrecompressed(cachePath);
            }
            catch
            {
                // Best-effort cache write.
            }
        }
        return asset;
    }

    /// <summary>Computes a stable 16-hex-char cache key from an arbitrary list of source files and extra discriminator tokens.</summary>
    public static string ComputeMultiFileKey(string tag, ReadOnlySpan<string?> filePaths, ReadOnlySpan<int> extraInts = default)
    {
        var sb = new StringBuilder(256);
        sb.Append(tag).Append('|');
        foreach (var path in filePaths)
        {
            if (string.IsNullOrEmpty(path))
            {
                sb.Append("null|");
                continue;
            }
            var info = new FileInfo(path);
            sb.Append(info.FullName.ToLowerInvariant()).Append(':')
              .Append(info.Exists ? info.Length : -1).Append(':')
              .Append(info.Exists ? info.LastWriteTimeUtc.Ticks : 0).Append('|');
        }
        foreach (var value in extraInts)
            sb.Append(value).Append(',');
        return HashHex16(sb.ToString());
    }

    /// <summary>Attempts to read a cached byte blob (Zstandard-framed) previously stored with <see cref="WriteBlob"/>.</summary>
    public static bool TryReadBlob(string name, string cacheKey, int expectedLength, out byte[] data, string? cacheDirectory = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expectedLength);
        data = [];
        var root = IsEnabled ? (cacheDirectory ?? DefaultCacheDirectory.Value) : null;
        if (root is null)
            return false;
        var path = Path.Combine(root, "blobs", $"{SanitizeFileStem(name)}_{cacheKey}.smkb");
        if (!File.Exists(path))
            return false;
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[9];
            stream.ReadExactly(header);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != BlobMagic ||
                BinaryPrimitives.ReadInt32LittleEndian(header[5..]) != expectedLength)
                throw new InvalidDataException("Invalid blob cache header.");
            var payloadLength = stream.Length - header.Length;
            var flag = header[4];
            if ((flag == 0 && payloadLength != expectedLength) ||
                (flag == 1 && (payloadLength <= 0 || payloadLength >= expectedLength)) || flag > 1)
                throw new InvalidDataException("Invalid blob payload.");

            var result = GC.AllocateUninitializedArray<byte>(expectedLength);
            if (flag == 0)
            {
                stream.ReadExactly(result);
            }
            else
            {
                var rented = ArrayPool<byte>.Shared.Rent((int)payloadLength);
                try
                {
                    var compressed = rented.AsSpan(0, (int)payloadLength);
                    stream.ReadExactly(compressed);
                    if (!ZstandardDecoder.TryDecompress(compressed, result, out var written) || written != expectedLength)
                        throw new InvalidDataException("Blob Zstandard payload is corrupt.");
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
            data = result;
            return true;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // A concurrent writer may already have replaced the file. The next successful build overwrites it atomically.
            return false;
        }
    }

    /// <summary>Atomically stores a byte blob in the local disk cache (Zstandard-compressed when that helps).</summary>
    public static void WriteBlob(string name, string cacheKey, ReadOnlySpan<byte> data, string? cacheDirectory = null)
    {
        var root = IsEnabled ? (cacheDirectory ?? DefaultCacheDirectory.Value) : null;
        if (root is null)
            return;
        var dir = Path.Combine(root, "blobs");
        var path = Path.Combine(dir, $"{SanitizeFileStem(name)}_{cacheKey}.smkb");
        var temp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(dir);
            var rented = ArrayPool<byte>.Shared.Rent(checked((int)ZstandardEncoder.GetMaxCompressedLength(Math.Max(data.Length, 1))));
            try
            {
                var written = 0;
                var compressed = data.Length > 0 && ZstandardEncoder.TryCompress(data, rented, out written) && written < data.Length;
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                {
                    Span<byte> header = stackalloc byte[9];
                    BinaryPrimitives.WriteUInt32LittleEndian(header, BlobMagic);
                    header[4] = compressed ? (byte)1 : (byte)0;
                    BinaryPrimitives.WriteInt32LittleEndian(header[5..], data.Length);
                    stream.Write(header);
                    if (compressed)
                        stream.Write(rented.AsSpan(0, written));
                    else
                        stream.Write(data);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch { }
        }
    }

    /// <summary>Attempts to read a pair of cached layered GPU texture arrays (e.g. terrain albedo + normal BC3 arrays).</summary>
    public static bool TryReadLayeredTexturePair(string namePrefix, string cacheKey,
        out RgbaTextureImage first, out RgbaTextureImage second, string? cacheDirectory = null)
    {
        first = default;
        second = default;
        var root = IsEnabled ? (cacheDirectory ?? DefaultCacheDirectory.Value) : null;
        if (root is null)
            return false;

        var cachePath = Path.Combine(root, "textures", $"{SanitizeFileStem(namePrefix)}_{cacheKey}.smkl");
        if (!File.Exists(cachePath))
            return false;

        try
        {
            using var stream = new FileStream(cachePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            Span<byte> header = stackalloc byte[8];
            stream.ReadExactly(header);
            var magic = BinaryPrimitives.ReadUInt32LittleEndian(header[0..]);
            var version = BinaryPrimitives.ReadUInt16LittleEndian(header[4..]);
            var count = BinaryPrimitives.ReadUInt16LittleEndian(header[6..]);
            if (magic != LayeredMagic || version != LayeredVersion || count != 2)
                throw new InvalidDataException("Invalid layered texture cache header.");

            first = ReadLayeredImage(stream);
            second = ReadLayeredImage(stream);
            return true;
        }
        catch
        {
            try { File.Delete(cachePath); } catch { }
            first = default;
            second = default;
            return false;
        }
    }

    /// <summary>Atomically writes a pair of cooked layered GPU texture arrays to the local disk cache.</summary>
    public static void WriteLayeredTexturePair(string namePrefix, string cacheKey,
        in RgbaTextureImage first, in RgbaTextureImage second, string? cacheDirectory = null)
    {
        var root = IsEnabled ? (cacheDirectory ?? DefaultCacheDirectory.Value) : null;
        if (root is null)
            return;

        var dir = Path.Combine(root, "textures");
        var cachePath = Path.Combine(dir, $"{SanitizeFileStem(namePrefix)}_{cacheKey}.smkl");
        var tempPath = $"{cachePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(dir);
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            {
                Span<byte> header = stackalloc byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(header[0..], LayeredMagic);
                BinaryPrimitives.WriteUInt16LittleEndian(header[4..], LayeredVersion);
                BinaryPrimitives.WriteUInt16LittleEndian(header[6..], 2);
                stream.Write(header);
                WriteLayeredImage(stream, in first);
                WriteLayeredImage(stream, in second);
            }
            File.Move(tempPath, cachePath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tempPath); } catch { }
        }
    }

    private static void WriteLayeredImage(Stream stream, in RgbaTextureImage image)
    {
        var pixels = image.Pixels.Span;
        Span<byte> header = stackalloc byte[28];
        BinaryPrimitives.WriteInt32LittleEndian(header[0..], image.Width);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], image.Height);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], image.MipCount);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..], image.LayerCount);
        header[16] = (byte)image.ColorSpace;
        header[17] = (byte)image.PixelFormat;
        header[18] = 0; // compression flag (filled below)
        header[19] = 0;
        BinaryPrimitives.WriteInt32LittleEndian(header[20..], pixels.Length);

        if (pixels.Length > 0)
        {
            var maxLen = checked((int)ZstandardEncoder.GetMaxCompressedLength(pixels.Length));
            var rented = ArrayPool<byte>.Shared.Rent(maxLen);
            try
            {
                if (ZstandardEncoder.TryCompress(pixels, rented, out var written) && written < pixels.Length)
                {
                    header[18] = 1;
                    BinaryPrimitives.WriteInt32LittleEndian(header[24..], written);
                    stream.Write(header);
                    stream.Write(rented.AsSpan(0, written));
                    return;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        BinaryPrimitives.WriteInt32LittleEndian(header[24..], pixels.Length);
        stream.Write(header);
        stream.Write(pixels);
    }

    private static RgbaTextureImage ReadLayeredImage(Stream stream)
    {
        Span<byte> header = stackalloc byte[28];
        stream.ReadExactly(header);
        var width = BinaryPrimitives.ReadInt32LittleEndian(header[0..]);
        var height = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        var mipCount = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
        var layerCount = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
        var colorSpace = (TextureColorSpace)header[16];
        var pixelFormat = (TexturePixelFormat)header[17];
        var compressionFlag = header[18];
        var uncompressedBytes = BinaryPrimitives.ReadInt32LittleEndian(header[20..]);
        var storedBytes = BinaryPrimitives.ReadInt32LittleEndian(header[24..]);

        if (width <= 0 || height <= 0 || mipCount <= 0 || mipCount > 16 || layerCount <= 0 || layerCount > 64 ||
            !Enum.IsDefined(colorSpace) || !Enum.IsDefined(pixelFormat) || uncompressedBytes < 0 || storedBytes < 0)
            throw new InvalidDataException("Invalid layered image cache entry.");

        var pixels = GC.AllocateUninitializedArray<byte>(uncompressedBytes);
        if (compressionFlag == 0)
        {
            if (storedBytes != uncompressedBytes)
                throw new InvalidDataException("Layered image length mismatch.");
            stream.ReadExactly(pixels);
        }
        else if (compressionFlag == 1)
        {
            var rented = ArrayPool<byte>.Shared.Rent(storedBytes);
            try
            {
                var compressed = rented.AsSpan(0, storedBytes);
                stream.ReadExactly(compressed);
                if (!ZstandardDecoder.TryDecompress(compressed, pixels, out var written) || written != uncompressedBytes)
                    throw new InvalidDataException("Layered image Zstandard payload is corrupt.");
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
        else
        {
            throw new InvalidDataException($"Unsupported layered image compression flag {compressionFlag}.");
        }

        return new RgbaTextureImage(width, height, pixels, colorSpace)
        {
            PixelFormat = pixelFormat,
            MipCount = mipCount,
            LayerCount = layerCount
        };
    }

    private static bool CanCacheImages(RgbaTextureImage[] images)
    {
        for (var i = 0; i < images.Length; i++)
        {
            if (images[i].LayerCount != 1)
                return false;
        }
        return true;
    }

    private static string ComputeFileKey(string tag, string fullPath, long length, long lastWriteTicks) =>
        HashHex16($"{tag}|{fullPath.ToLowerInvariant()}|{length}|{lastWriteTicks}");

    private static string HashHex16(string input)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(input), hash);
        return Convert.ToHexString(hash[..8]).ToLowerInvariant();
    }

    private static string SanitizeFileStem(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0)
                chars[i] = '_';
        }
        return new string(chars);
    }

    private static string? ResolveDefaultCacheDirectory()
    {
        var overrideDir = Environment.GetEnvironmentVariable("SMOKE_ASSET_CACHE_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDir))
            return overrideDir;

        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (DirectoryInfo? dir = new(start); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "smoke.slnx")))
                    return Path.Combine(dir.FullName, "work", "asset-cache");
            }
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData) ? null : Path.Combine(localAppData, "Smoke", "asset-cache");
    }
}
