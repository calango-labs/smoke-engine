using Smoke.Assets.World;
using System.Text.RegularExpressions;

namespace Smoke.Assets.Authoring.World;

/// <summary>Removes the files that earlier cooks left in a cooked world directory.</summary>
internal static partial class CookedWorldPruner
{
    // Another cook writing to the same directory has a staging folder. An older one was left by a cook that was killed.
    private static readonly TimeSpan ActiveCookAge = TimeSpan.FromHours(1);

    /// <summary>
    /// Deletes the cooked files that neither <paramref name="published"/> nor <paramref name="previous"/> names, and returns
    /// how many. Call it only once <paramref name="published"/> is on disk. Files that cannot be deleted stay for a later cook.
    /// </summary>
    /// <remarks>
    /// A game that is running may still load the regions of <paramref name="previous"/>, so its files stay until the world changes again.
    /// Only names that the cook gives are candidates: a content hash, in the folder of its kind.
    /// </remarks>
    public static int Prune(string directory, CookedWorldIndex published, CookedWorldIndex previous, string stagingDirectory)
    {
        // Cooking the same world again must not age the previous one out.
        if (string.Equals(published.WorldHash, previous.WorldHash, StringComparison.Ordinal))
            return 0;

        var removed = 0;
        try
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddFiles(published, used);
            AddFiles(previous, used);
            // A copy of an index kept beside the published one, for example to compare them, still needs its files.
            foreach (var path in Directory.EnumerateFiles(directory, "*.smworld.json"))
            {
                if (!string.Equals(Path.GetFileName(path), CookedWorldIndex.FileName, StringComparison.OrdinalIgnoreCase))
                    AddFiles(CookedWorldIndex.Load(path), used);
            }
            foreach (var other in new DirectoryInfo(directory).EnumerateDirectories(".staging-*"))
            {
                if (!string.Equals(other.Name, Path.GetFileName(stagingDirectory), StringComparison.Ordinal) &&
                    DateTime.UtcNow - other.LastWriteTimeUtc < ActiveCookAge)
                    return 0;
            }

            removed += PruneFolder(directory, "regions", RegionName(), used);
            removed += PruneFolder(directory, "assets", AssetName(), used);
            removed += PruneFolder(directory, "textures", TextureName(), used);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The world is already published. What another index needs is unknown, or the folder cannot be read, so the rest stays.
        }
        return removed;
    }

    private static void AddFiles(CookedWorldIndex index, HashSet<string> used)
    {
        foreach (var region in index.Regions)
            used.Add(region.PayloadRelativePath.Replace('\\', '/'));
        foreach (var asset in index.SharedAssets)
        {
            used.Add(asset.AssetRelativePath.Replace('\\', '/'));
            foreach (var hash in asset.TextureHashes ?? [])
                used.Add(CookedSharedAssetEntry.GetTextureRelativePath(hash).Replace('\\', '/'));
        }
    }

    private static int PruneFolder(string directory, string name, Regex cookedName, HashSet<string> used)
    {
        var folder = new DirectoryInfo(Path.Combine(directory, name));
        // Through a link the files may belong to another world.
        if (!folder.Exists || folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return 0;
        var removed = 0;
        foreach (var file in folder.GetFiles())
        {
            if (!cookedName.IsMatch(file.Name) || used.Contains($"{name}/{file.Name}"))
                continue;
            try
            {
                file.Delete();
                removed++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // In use or protected.
            }
        }
        return removed;
    }

    [GeneratedRegex(@"-[0-9a-f]{16}\.smregion\.json\z", RegexOptions.CultureInvariant)]
    private static partial Regex RegionName();

    [GeneratedRegex(@"\A[0-9a-f]{16}\.smasset\z", RegexOptions.CultureInvariant)]
    private static partial Regex AssetName();

    [GeneratedRegex(@"\A[0-9a-f]{64}\.smkt\z", RegexOptions.CultureInvariant)]
    private static partial Regex TextureName();
}
