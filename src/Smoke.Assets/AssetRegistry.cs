using System.Collections.Frozen;
using System.Text.Json;

namespace Smoke.Assets;

/// <summary>Immutable snapshot of approved asset IDs and absolute paths. Reads only library metadata.</summary>
public sealed class AssetRegistry
{
    public static AssetRegistry Empty { get; } = new(FrozenDictionary<string, string>.Empty);

    public FrozenDictionary<string, string> Entries { get; }

    private AssetRegistry(FrozenDictionary<string, string> entries) => Entries = entries;

    public static AssetRegistry Load(string libraryPath) => new(ReadEntries(libraryPath, adjacentGlbsOnly: false));

    internal static FrozenDictionary<string, string> ReadEntries(string path, bool adjacentGlbsOnly)
    {
        var root = Path.GetDirectoryName(Path.GetFullPath(path))!;
        using var stream = File.OpenRead(path);
        using var catalog = JsonDocument.Parse(stream);
        if (catalog.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Expected an asset ID to path mapping.");

        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in catalog.RootElement.EnumerateObject())
        {
            var relative = entry.Value.ValueKind == JsonValueKind.String ? entry.Value.GetString() : null;
            if (string.IsNullOrWhiteSpace(entry.Name) || string.IsNullOrWhiteSpace(relative) ||
                relative.Contains(':') || relative.Replace('\\', '/').Split('/').Any(part => part is "" or "." or ".."))
                throw new InvalidDataException($"Invalid relative path for asset '{entry.Name}'.");

            if (adjacentGlbsOnly && (relative.AsSpan().ContainsAny('/', '\\') ||
                !Path.GetExtension(relative).Equals(".glb", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"Asset '{entry.Name}' must name a GLB beside the catalog.");

            var fullPath = Path.GetFullPath(relative.Replace('\\', '/'), root);
            if (!entries.TryAdd(entry.Name, fullPath))
                throw new InvalidDataException($"Duplicate asset ID '{entry.Name}'.");
        }
        return entries.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
