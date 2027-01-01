using Smoke.Assets.Gltf;
using Smoke.Core;
using System.Security.Cryptography;

namespace Smoke.Assets;

public readonly record struct SceneCookResult(int PreparedModels, int ReusedModels);

/// <summary>Prepares static assets beside the destination document and publishes the document after all models are available.</summary>
public static class SceneAssetCooker
{
    public static async Task<SceneCookResult> CookAsync(string sourcePath, string destinationPath,
        IImageDecoder? decoder = null, bool compressTextures = false, CancellationToken cancellationToken = default)
    {
        sourcePath = Path.GetFullPath(sourcePath);
        destinationPath = Path.GetFullPath(destinationPath);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (comparer.Equals(sourcePath, destinationPath))
            throw new ArgumentException("Choose a separate output document for the cooked scene.", nameof(destinationPath));
        var source = SceneDocument.Load(sourcePath);
        var outputDirectory = Path.Combine(Path.GetDirectoryName(destinationPath)!, Path.GetFileNameWithoutExtension(destinationPath) + ".assets");
        var assets = new Dictionary<string, string>(comparer);
        var prepared = 0;
        var reused = 0;
        var entities = (ScenePlacement[])source.Entities.Clone();
        for (var index = 0; index < entities.Length; index++)
        {
            if (entities[index].Model is not { } modelPath)
                continue;
            if (!assets.TryGetValue(modelPath, out var target))
            {
                var cooked = Path.GetExtension(modelPath).Equals(StaticModelAsset.CookedExtension, StringComparison.OrdinalIgnoreCase);
                if (!cooked && !Path.GetExtension(modelPath).Equals(".glb", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Unsupported static model '{modelPath}'.");
                await using var input = File.OpenRead(modelPath);
                if (input.Length > 512 * 1024 * 1024L)
                    throw new InvalidDataException($"Model '{modelPath}' exceeds 512 MiB.");
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false));
                var prefix = cooked
                    ? "copy"
                    : compressTextures
                        ? $"v{StaticModelAsset.CookedVersion}{StaticModelAsset.CookedLayoutTag}-bcn"
                        : $"v{StaticModelAsset.CookedVersion}{StaticModelAsset.CookedLayoutTag}";
                target = Path.Combine(outputDirectory, $"{prefix}-{hash}{StaticModelAsset.CookedExtension}");
                if (File.Exists(target))
                {
                    reused++;
                }
                else
                {
                    input.Position = 0;
                    if (cooked)
                        await AtomicFile.ReplaceAsync(target, input.CopyToAsync, cancellationToken: cancellationToken).ConfigureAwait(false);
                    else
                    {
                        var bytes = new byte[input.Length];
                        await input.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
                        var imported = GlbMeshImporter.LoadScene(bytes, Path.GetFileNameWithoutExtension(modelPath));
                        var asset = StaticModelAsset.FromImportedScene(imported, decoder ?? SourceImageDecoder.Instance);
                        await asset.WriteCookedAsync(target, cancellationToken, compressTextures).ConfigureAwait(false);
                    }
                    prepared++;
                }
                assets.Add(modelPath, target);
            }
            entities[index] = entities[index] with { Model = target };
        }
        var result = source with { Entities = entities };
        await result.SaveAsync(destinationPath, cancellationToken).ConfigureAwait(false);
        return new SceneCookResult(prepared, reused);
    }
}
