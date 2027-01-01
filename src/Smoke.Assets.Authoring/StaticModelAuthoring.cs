using Smoke.Assets.Gltf;

namespace Smoke.Assets;

/// <summary>Authoring-time GLB import entry points kept out of the runtime <c>Smoke.Assets</c> assembly.</summary>
public static partial class StaticModelAuthoring
{
    /// <summary>Loads a source GLB or a cooked model for scene projection.</summary>
    public static StaticModelAsset Load(string path) =>
        Path.GetExtension(path).Equals(".glb", StringComparison.OrdinalIgnoreCase)
            ? LoadGlb(path)
            : StaticModelAsset.Load(path);

    /// <summary>Imports and compresses a GLB on cache miss, or reads a cooked model directly.</summary>
    public static StaticModelAsset LoadStaticModelCompressed(string path, string? cacheDirectory = null)
    {
        if (!Path.GetExtension(path).Equals(".glb", StringComparison.OrdinalIgnoreCase))
            return StaticModelAsset.Load(path);

        return CookedAssetCache.LoadOrBuildStaticModel(
            Path.GetFileNameWithoutExtension(path),
            $"smasset-v{StaticModelAsset.CookedVersion}-{StaticModelAsset.CookedLayoutTag}-bc-colliders-sockets",
            [path], () => LoadGlb(path).CompressTexturesForGpu(), cacheDirectory);
    }

    public static StaticModelAsset LoadGlb(string path, IImageDecoder? decoder = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var scene = GlbMeshImporter.LoadScene(path);
        return StaticModelAsset.FromImportedScene(scene, decoder ?? SourceImageDecoder.Instance);
    }
}
