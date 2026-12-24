using Smoke.Core;

namespace Smoke.Assets;

/// <summary>
/// Layered virtual asset store resolving loose override files first, followed by mounted
/// <see cref="PackArchiveReader"/> layers in reverse mount order (last mounted wins).
/// </summary>
public sealed class VirtualAssetStore : IDisposable
{
    private readonly List<PackArchiveReader> _packs = [];
    private readonly Dictionary<string, string> _overrideFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _ownsPacks;
    private string? _overrideDirectory;
    private bool _disposed;

    public VirtualAssetStore(bool ownsPacks = true)
    {
        _ownsPacks = ownsPacks;
    }

    public int PackCount => _packs.Count;
    public string? OverrideDirectory => _overrideDirectory;

    /// <summary>Sets or clears a loose filesystem directory checked before any mounted pack.</summary>
    public void SetOverrideDirectory(string? directoryPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _overrideDirectory = string.IsNullOrWhiteSpace(directoryPath) ? null : Path.GetFullPath(directoryPath);
        RefreshOverrides();
    }

    /// <summary>Re-indexes files in <see cref="OverrideDirectory"/> for zero-allocation virtual path lookups.</summary>
    public void RefreshOverrides()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _overrideFiles.Clear();
        if (_overrideDirectory is null || !Directory.Exists(_overrideDirectory))
            return;

        foreach (var file in Directory.EnumerateFiles(_overrideDirectory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(_overrideDirectory, file).Replace('\\', '/');
            _overrideFiles[relative] = file;
        }
    }

    /// <summary>Mounts a pack archive at the highest pack priority.</summary>
    public void MountPack(PackArchiveReader archive)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(archive);
        _packs.Add(archive);
    }

    public bool Exists(string virtualPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var normalized = PackArchive.NormalizeVirtualPath(virtualPath);

        if (TryResolveOverrideFile(normalized, out _))
            return true;

        for (var i = _packs.Count - 1; i >= 0; i--)
        {
            if (_packs[i].Contains(normalized))
                return true;
        }
        return false;
    }

    public bool TryGetSize(string virtualPath, out int size)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var normalized = PackArchive.NormalizeVirtualPath(virtualPath);

        if (TryResolveOverrideFile(normalized, out var filePath))
        {
            size = checked((int)new FileInfo(filePath).Length);
            return true;
        }

        for (var i = _packs.Count - 1; i >= 0; i--)
        {
            if (_packs[i].TryGetUncompressedSize(normalized, out size))
                return true;
        }

        size = 0;
        return false;
    }

    public bool TryReadInto(
        string virtualPath,
        Span<byte> destination,
        out int bytesRead,
        ZstandardCodecBuffer? codec = null,
        Span<byte> scratchCompressed = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var normalized = PackArchive.NormalizeVirtualPath(virtualPath);

        if (TryResolveOverrideFile(normalized, out var filePath))
        {
            using var handle = File.OpenHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var len = checked((int)RandomAccess.GetLength(handle));
            if (destination.Length < len)
            {
                bytesRead = 0;
                return false;
            }
            var total = 0;
            while (total < len)
            {
                var n = RandomAccess.Read(handle, destination[total..len], total);
                if (n <= 0)
                    break;
                total += n;
            }
            bytesRead = total;
            return total == len;
        }

        for (var i = _packs.Count - 1; i >= 0; i--)
        {
            if (_packs[i].Contains(normalized))
                return _packs[i].TryReadInto(normalized, destination, out bytesRead, codec, scratchCompressed);
        }

        bytesRead = 0;
        return false;
    }

    public byte[] ReadAllBytes(string virtualPath, ZstandardCodecBuffer? codec = null)
    {
        if (!TryGetSize(virtualPath, out var size))
            throw new FileNotFoundException($"Virtual asset '{virtualPath}' not found in VirtualAssetStore.", virtualPath);
        if (size == 0)
            return [];

        var buffer = new byte[size];
        if (!TryReadInto(virtualPath, buffer, out _, codec))
            throw new InvalidDataException($"Failed to read virtual asset '{virtualPath}'.");
        return buffer;
    }

    private bool TryResolveOverrideFile(string normalizedVirtualPath, out string fullPath)
    {
        if (_overrideFiles.Count == 0)
        {
            fullPath = string.Empty;
            return false;
        }

        return _overrideFiles.TryGetValue(normalizedVirtualPath, out fullPath!);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_ownsPacks)
        {
            for (var i = 0; i < _packs.Count; i++)
                _packs[i].Dispose();
        }
        _packs.Clear();
    }
}
