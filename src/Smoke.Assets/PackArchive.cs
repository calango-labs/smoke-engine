using Microsoft.Win32.SafeHandles;
using Smoke.Core;
using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Smoke.Assets;

/// <summary>
/// Indexed, Zstandard-compressed binary asset pack (<c>.smpak</c>, format <c>SMPK</c> v1)
/// supporting zero-allocation random-access reads and FNV-1a 64-bit integrity verification.
/// </summary>
public static class PackArchive
{
    internal const uint Magic = 0x4B504D53; // "SMPK"
    internal const uint FormatVersion = 1;
    internal const int HeaderSize = 28; // Magic(4) + Version(4) + EntryCount(4) + TableOffset(8) + TableHash(8)

    internal const byte FlagRaw = 0;
    internal const byte FlagZstandard = 1;

    internal static string NormalizeVirtualPath(string virtualPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        if (!char.IsWhiteSpace(virtualPath[0]) &&
            !char.IsWhiteSpace(virtualPath[^1]) &&
            virtualPath[0] != '/' &&
            virtualPath[0] != '\\' &&
            !virtualPath.Contains('\\') &&
            !virtualPath.Contains("..", StringComparison.Ordinal))
        {
            return virtualPath;
        }

        var normalized = virtualPath.Trim().Replace('\\', '/').TrimStart('/');
        if (normalized.Length == 0 || normalized.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException($"Invalid virtual asset path '{virtualPath}'.", nameof(virtualPath));
        return normalized;
    }

    internal static ulong ComputeFnv1a64(ReadOnlySpan<byte> data)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;

        var hash = offsetBasis;
        for (var i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= prime;
        }
        return hash;
    }
}

/// <summary>Builds <c>.smpak</c> archives with optional per-entry Zstandard compression.</summary>
public sealed class PackArchiveWriter : IDisposable
{
    private readonly record struct BufferedEntry(
        string Path,
        byte[] Data,
        int UncompressedSize,
        byte Flags,
        ulong ContentHash);

    private readonly List<BufferedEntry> _entries = [];
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ZstandardCodecBuffer _codec;
    private bool _disposed;

    public PackArchiveWriter(int compressionQuality = 3)
    {
        _codec = new ZstandardCodecBuffer(compressionQuality);
    }

    public int EntryCount => _entries.Count;

    /// <summary>Adds an entry to the pack archive, rejecting duplicate normalized paths.</summary>
    public void AddEntry(string virtualPath, ReadOnlySpan<byte> data, bool compress = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var normalized = PackArchive.NormalizeVirtualPath(virtualPath);
        if (!_paths.Add(normalized))
            throw new ArgumentException($"Duplicate pack entry path '{normalized}'.", nameof(virtualPath));

        var contentHash = PackArchive.ComputeFnv1a64(data);
        var uncompressedSize = data.Length;

        if (compress && uncompressedSize > 64)
        {
            var maxBound = uncompressedSize + (uncompressedSize >> 4) + 128;
            var rented = ArrayPool<byte>.Shared.Rent(maxBound);
            try
            {
                if (_codec.TryCompress(data, rented, out var compressedSize) && compressedSize < uncompressedSize)
                {
                    var payload = new byte[compressedSize];
                    rented.AsSpan(0, compressedSize).CopyTo(payload);
                    _entries.Add(new BufferedEntry(normalized, payload, uncompressedSize, PackArchive.FlagZstandard, contentHash));
                    return;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        _entries.Add(new BufferedEntry(normalized, data.ToArray(), uncompressedSize, PackArchive.FlagRaw, contentHash));
    }

    /// <summary>Writes the archive atomically to <paramref name="filePath"/>.</summary>
    public void WriteToFile(string filePath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var fullPath = Path.GetFullPath(filePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                WriteToStream(stream);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
            throw;
        }
    }

    /// <summary>Writes the complete <c>SMPK</c> binary archive into a seekable <paramref name="output"/> stream.</summary>
    public void WriteToStream(Stream output)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanSeek)
            throw new ArgumentException("Pack output stream must be seekable.", nameof(output));

        var startPos = output.Position;
        Span<byte> header = stackalloc byte[PackArchive.HeaderSize];
        header.Clear();
        output.Write(header);

        var offsets = new long[_entries.Count];
        for (var i = 0; i < _entries.Count; i++)
        {
            offsets[i] = output.Position - startPos;
            output.Write(_entries[i].Data);
        }

        var tableOffset = output.Position - startPos;
        using var tableBuffer = new MemoryStream();
        using (var tableWriter = new BinaryWriter(tableBuffer, Encoding.UTF8, leaveOpen: true))
        {
            for (var i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                var pathBytes = Encoding.UTF8.GetBytes(entry.Path);
                if (pathBytes.Length > ushort.MaxValue)
                    throw new InvalidDataException($"Entry path '{entry.Path}' exceeds maximum length.");

                tableWriter.Write((ushort)pathBytes.Length);
                tableWriter.Write(pathBytes);
                tableWriter.Write(offsets[i]);
                tableWriter.Write(entry.Data.Length);
                tableWriter.Write(entry.UncompressedSize);
                tableWriter.Write(entry.Flags);
                tableWriter.Write(entry.ContentHash);
            }
        }

        var tableSpan = tableBuffer.GetBuffer().AsSpan(0, (int)tableBuffer.Length);
        var tableHash = PackArchive.ComputeFnv1a64(tableSpan);
        output.Write(tableSpan);

        var endPos = output.Position;
        output.Position = startPos;
        BinaryPrimitives.WriteUInt32LittleEndian(header[0..4], PackArchive.Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], PackArchive.FormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..12], _entries.Count);
        BinaryPrimitives.WriteInt64LittleEndian(header[12..20], tableOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(header[20..28], tableHash);
        output.Write(header);
        output.Position = endPos;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _codec.Dispose();
    }
}

/// <summary>
/// Thread-safe random-access reader for <c>.smpak</c> archives using OS file handles without allocating during steady-state reads.
/// </summary>
public sealed class PackArchiveReader : IDisposable
{
    private readonly record struct PackEntry(
        long DataOffset,
        int CompressedSize,
        int UncompressedSize,
        byte Flags,
        ulong ContentHash);

    private readonly SafeFileHandle _handle;
    private readonly Dictionary<string, PackEntry> _entries;
    private bool _disposed;

    private PackArchiveReader(SafeFileHandle handle, Dictionary<string, PackEntry> entries)
    {
        _handle = handle;
        _entries = entries;
    }

    public int EntryCount => _entries.Count;

    /// <summary>Opens and validates a <c>.smpak</c> archive file, verifying its table integrity hash.</summary>
    public static PackArchiveReader Open(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var handle = File.OpenHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        try
        {
            var fileLength = RandomAccess.GetLength(handle);
            if (fileLength < PackArchive.HeaderSize)
                throw new InvalidDataException("Pack archive is smaller than the minimum header size.");

            Span<byte> header = stackalloc byte[PackArchive.HeaderSize];
            ReadExact(handle, header, 0);

            var magic = BinaryPrimitives.ReadUInt32LittleEndian(header[0..4]);
            if (magic != PackArchive.Magic)
                throw new InvalidDataException($"Invalid pack magic 0x{magic:X8}.");

            var version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
            if (version != PackArchive.FormatVersion)
                throw new InvalidDataException($"Unsupported pack format version {version}.");

            var entryCount = BinaryPrimitives.ReadInt32LittleEndian(header[8..12]);
            var tableOffset = BinaryPrimitives.ReadInt64LittleEndian(header[12..20]);
            var expectedTableHash = BinaryPrimitives.ReadUInt64LittleEndian(header[20..28]);

            if (entryCount < 0 || tableOffset < PackArchive.HeaderSize || tableOffset > fileLength)
                throw new InvalidDataException("Corrupt pack archive header offsets.");

            var tableLength = checked((int)(fileLength - tableOffset));
            var tableBytes = tableLength == 0 ? [] : new byte[tableLength];
            if (tableLength > 0)
                ReadExact(handle, tableBytes, tableOffset);

            if (PackArchive.ComputeFnv1a64(tableBytes) != expectedTableHash)
                throw new InvalidDataException("Pack entry table checksum mismatch.");

            var entries = new Dictionary<string, PackEntry>(entryCount, StringComparer.OrdinalIgnoreCase);
            var cursor = 0;
            for (var i = 0; i < entryCount; i++)
            {
                if (cursor + 2 > tableBytes.Length)
                    throw new InvalidDataException("Truncated pack table entry.");
                var pathLen = BinaryPrimitives.ReadUInt16LittleEndian(tableBytes.AsSpan(cursor, 2));
                cursor += 2;

                const int fixedFieldsSize = 8 + 4 + 4 + 1 + 8;
                if (cursor + pathLen + fixedFieldsSize > tableBytes.Length)
                    throw new InvalidDataException("Truncated pack table metadata.");

                var path = Encoding.UTF8.GetString(tableBytes, cursor, pathLen);
                cursor += pathLen;

                var dataOffset = BinaryPrimitives.ReadInt64LittleEndian(tableBytes.AsSpan(cursor, 8));
                cursor += 8;
                var compressedSize = BinaryPrimitives.ReadInt32LittleEndian(tableBytes.AsSpan(cursor, 4));
                cursor += 4;
                var uncompressedSize = BinaryPrimitives.ReadInt32LittleEndian(tableBytes.AsSpan(cursor, 4));
                cursor += 4;
                var flags = tableBytes[cursor++];
                var contentHash = BinaryPrimitives.ReadUInt64LittleEndian(tableBytes.AsSpan(cursor, 8));
                cursor += 8;

                if (dataOffset < PackArchive.HeaderSize ||
                    compressedSize < 0 ||
                    uncompressedSize < 0 ||
                    dataOffset + compressedSize > tableOffset)
                {
                    throw new InvalidDataException($"Corrupt entry bounds for '{path}'.");
                }

                entries[path] = new PackEntry(dataOffset, compressedSize, uncompressedSize, flags, contentHash);
            }

            return new PackArchiveReader(handle, entries);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public bool Contains(string virtualPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _entries.ContainsKey(PackArchive.NormalizeVirtualPath(virtualPath));
    }

    public bool TryGetUncompressedSize(string virtualPath, out int size)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_entries.TryGetValue(PackArchive.NormalizeVirtualPath(virtualPath), out var entry))
        {
            size = entry.UncompressedSize;
            return true;
        }
        size = 0;
        return false;
    }

    /// <summary>
    /// Reads and verifies an entry into <paramref name="destination"/>.
    /// Supply a reusable <paramref name="codec"/> and <paramref name="scratchCompressed"/> buffer for zero-allocation reads.
    /// </summary>
    public bool TryReadInto(
        string virtualPath,
        Span<byte> destination,
        out int bytesRead,
        ZstandardCodecBuffer? codec = null,
        Span<byte> scratchCompressed = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_entries.TryGetValue(PackArchive.NormalizeVirtualPath(virtualPath), out var entry) ||
            destination.Length < entry.UncompressedSize)
        {
            bytesRead = 0;
            return false;
        }

        var outputSlice = destination[..entry.UncompressedSize];
        if (entry.Flags == PackArchive.FlagRaw)
        {
            if (entry.UncompressedSize > 0)
                ReadExact(_handle, outputSlice, entry.DataOffset);
        }
        else if (entry.Flags == PackArchive.FlagZstandard)
        {
            ReadCompressed(entry, outputSlice, codec, scratchCompressed);
        }
        else
        {
            throw new InvalidDataException($"Unsupported pack entry compression flag {entry.Flags}.");
        }

        if (PackArchive.ComputeFnv1a64(outputSlice) != entry.ContentHash)
            throw new InvalidDataException($"Content checksum mismatch for pack entry '{virtualPath}'.");

        bytesRead = entry.UncompressedSize;
        return true;
    }

    /// <summary>Reads an entire entry into a newly allocated array.</summary>
    public byte[] ReadAllBytes(string virtualPath, ZstandardCodecBuffer? codec = null)
    {
        if (!TryGetUncompressedSize(virtualPath, out var size))
            throw new FileNotFoundException($"Virtual asset '{virtualPath}' not found in pack archive.", virtualPath);

        if (size == 0)
            return [];

        var buffer = new byte[size];
        if (!TryReadInto(virtualPath, buffer, out _, codec))
            throw new InvalidDataException($"Failed to read pack entry '{virtualPath}'.");
        return buffer;
    }

    private void ReadCompressed(
        in PackEntry entry,
        Span<byte> outputSlice,
        ZstandardCodecBuffer? codec,
        Span<byte> scratchCompressed)
    {
        byte[]? rented = null;
        ZstandardCodecBuffer? ownedCodec = null;
        try
        {
            var compressedSpan = scratchCompressed.Length >= entry.CompressedSize
                ? scratchCompressed[..entry.CompressedSize]
                : (rented = ArrayPool<byte>.Shared.Rent(entry.CompressedSize)).AsSpan(0, entry.CompressedSize);

            ReadExact(_handle, compressedSpan, entry.DataOffset);

            var activeCodec = codec ?? (ownedCodec = new ZstandardCodecBuffer());
            if (!activeCodec.TryDecompress(compressedSpan, outputSlice, out var written) ||
                written != entry.UncompressedSize)
            {
                throw new InvalidDataException($"Zstandard decompression failed for pack entry (expected {entry.UncompressedSize} bytes, got {written}).");
            }
        }
        finally
        {
            ownedCodec?.Dispose();
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void ReadExact(SafeFileHandle handle, Span<byte> destination, long fileOffset)
    {
        var totalRead = 0;
        while (totalRead < destination.Length)
        {
            var n = RandomAccess.Read(handle, destination[totalRead..], fileOffset + totalRead);
            if (n <= 0)
                throw new EndOfStreamException("Unexpected end of pack archive.");
            totalRead += n;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _handle.Dispose();
    }
}
