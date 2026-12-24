using System.Collections.Frozen;

namespace Smoke.Assets.Gltf;

/// <summary>Reads stable IDs for GLB files stored beside a JSON catalog.</summary>
public static class GlbCatalog
{
    public static FrozenDictionary<string, string> Load(string path) =>
        AssetRegistry.ReadEntries(path, adjacentGlbsOnly: true);
}
