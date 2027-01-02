using Smoke.Core;
using Smoke.Graphics.Abstractions;
using System.Security.Cryptography;

namespace Smoke.Assets;

/// <summary>
/// Writes the textures of a cooked world once each, in files named by the SHA-256 of their bytes. A file never changes its
/// content, so a cook that stops halfway leaves the published world intact.
/// </summary>
internal sealed class CookedTextureStore(string worldDirectory)
{
    private const string DirectoryName = "textures";
    private readonly Dictionary<(string Source, TexturePixelFormat Format), string> _cooked = [];
    private readonly HashSet<string> _intact = new(StringComparer.Ordinal);

    public static string GetRelativePath(string hash)
    {
        if (!IsHash(hash))
            throw new InvalidDataException($"'{hash}' is not a cooked texture hash.");
        return $"{DirectoryName}/{hash}.smkt";
    }

    /// <summary>The texture of a model stored in a sibling directory of the textures.</summary>
    public static string GetPath(string modelPath, string hash) =>
        Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(modelPath))) ??
            throw new InvalidDataException($"The model '{modelPath}' has no world directory."), GetRelativePath(hash));

    public static string ComputeHash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static bool IsHash(string? hash) =>
        hash is { Length: 64 } && !hash.AsSpan().ContainsAnyExcept("0123456789abcdef");

    /// <summary>Returns the hash of the cooked texture, writing its file when it is missing or damaged.</summary>
    public async Task<string> AddAsync(RgbaTextureImage image, TexturePixelFormat format, CancellationToken cancellationToken)
    {
        var key = (StaticModelAsset.ComputeImageHash(in image), format);
        if (_cooked.TryGetValue(key, out var hash))
            return hash;

        cancellationToken.ThrowIfCancellationRequested();
        using var buffer = new MemoryStream();
        StaticModelAsset.CookImage(in image, format).Write(buffer);
        var bytes = buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
        hash = ComputeHash(bytes.Span);
        if (!await IsIntactAsync(hash, cancellationToken).ConfigureAwait(false))
        {
            await AtomicFile.ReplaceAsync(Path.Combine(worldDirectory, GetRelativePath(hash)),
                (stream, token) => stream.WriteAsync(bytes, token).AsTask(), cancellationToken: cancellationToken).ConfigureAwait(false);
            _intact.Add(hash);
        }
        _cooked.Add(key, hash);
        return hash;
    }

    /// <summary>Whether the file exists and has the content that its name promises.</summary>
    public async Task<bool> IsIntactAsync(string hash, CancellationToken cancellationToken)
    {
        if (_intact.Contains(hash))
            return true;
        var path = Path.Combine(worldDirectory, GetRelativePath(hash));
        if (!File.Exists(path) ||
            ComputeHash(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false)) != hash)
            return false;
        _intact.Add(hash);
        return true;
    }
}
