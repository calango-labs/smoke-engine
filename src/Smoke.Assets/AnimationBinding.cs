using Smoke.Animation;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Smoke.Assets;

/// <summary>Resolves an authored clip binding during asset preparation.</summary>
public static class AnimationBinding
{
    private const int Version = 1;

    public static ResolvedAnimationBinding Resolve(string manifestPath, string expectedSlot,
        Func<string, AnimationPack>? loadPack = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedSlot);
        manifestPath = Path.GetFullPath(manifestPath);
        AnimationBindingDocument? document;
        try
        {
            using var input = File.OpenRead(manifestPath);
            document = JsonSerializer.Deserialize(input, AnimationBindingJsonContext.Default.AnimationBindingDocument);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new AnimationBindingException("manifest_missing", expectedSlot, manifestPath, error.Message, innerException: error);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new AnimationBindingException("manifest_invalid", expectedSlot, manifestPath, error.Message, innerException: error);
        }

        if (document is not { Version: Version } || document.Slot != expectedSlot ||
            string.IsNullOrWhiteSpace(document.Clip) || !IsPackFileName(document.Pack))
        {
            throw new AnimationBindingException("manifest_invalid", expectedSlot, manifestPath,
                $"Expected version {Version}, slot '{expectedSlot}', a GLB file name beside the manifest, and a clip name.",
                document?.Pack, document?.Clip);
        }

        var sourcePath = Path.Combine(Path.GetDirectoryName(manifestPath)!, document.Pack!);
        var packPath = MotionPackLocator.FindPackFile(sourcePath);
        if (packPath is null)
            throw new AnimationBindingException("pack_missing", expectedSlot, manifestPath,
                "Neither the source GLB nor its cooked sibling exists.", sourcePath, document.Clip);

        AnimationPack pack;
        try
        {
            pack = (loadPack ?? AnimationPack.Load)(packPath);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or FormatException or ArgumentException
            or InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
        {
            throw new AnimationBindingException("pack_invalid", expectedSlot, manifestPath, error.Message,
                packPath, document.Clip, error);
        }

        var clipIndex = pack.Names.IndexOf(document.Clip);
        if (clipIndex < 0)
            throw new AnimationBindingException("clip_missing", expectedSlot, manifestPath,
                "The named clip is missing from the selected pack.", packPath, document.Clip);
        if (pack.Names[(clipIndex + 1)..].Contains(document.Clip))
            throw new AnimationBindingException("clip_ambiguous", expectedSlot, manifestPath,
                "More than one clip has that name in the selected pack.", packPath, document.Clip);

        var clip = pack.Clips[clipIndex];
        if (clip.Duration <= 1e-4f)
            throw new AnimationBindingException("clip_invalid", expectedSlot, manifestPath,
                "The named clip has no playable duration.", packPath, document.Clip);

        return new ResolvedAnimationBinding(expectedSlot, manifestPath, sourcePath, packPath, pack, clip);
    }

    private static bool IsPackFileName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.IndexOfAny(['/', '\\', ':']) < 0 &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        name.EndsWith(".glb", StringComparison.Ordinal);
}

public readonly record struct ResolvedAnimationBinding(string Slot, string ManifestPath, string SourcePath,
    string PackPath, AnimationPack Pack, AnimationClip Clip);

public sealed class AnimationBindingException(string code, string slot, string manifestPath, string message,
    string? packPath = null, string? clip = null, Exception? innerException = null)
    : IOException(message, innerException)
{
    public string Code { get; } = code;
    public string Slot { get; } = slot;
    public string ManifestPath { get; } = manifestPath;
    public string? PackPath { get; } = packPath;
    public string? Clip { get; } = clip;
}

internal sealed record AnimationBindingDocument(int Version, string? Slot, string? Pack, string? Clip);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(AnimationBindingDocument))]
internal sealed partial class AnimationBindingJsonContext : JsonSerializerContext;
