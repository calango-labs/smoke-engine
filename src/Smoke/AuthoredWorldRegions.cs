using Smoke.Assets;
using Smoke.Assets.World;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.World;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Smoke;

/// <summary>The index of a cooked GLB world, which loads one region at a time. Loaded regions that use the same model or texture share it.</summary>
/// <remarks>
/// <para>
/// Load a region in the background, then call <see cref="AuthoredWorld.Populate"/> and <see cref="AuthoredWorld.Unpopulate"/> on the thread
/// that updates the game. A <see cref="WorldRegionStreamer{TPayload}"/> does it by distance:
/// </para>
/// <code>
/// var regions = await AuthoredWorldRegions.OpenAsync(path);
/// streamer = new WorldRegionStreamer&lt;AuthoredWorld&gt;(regions.Descriptors,
///     (region, _, cancellationToken) => regions.LoadAsync(region.RegionId, cancellationToken),
///     (_, world) => world.Populate(Scene, physics),
///     (_, world) => { world.Unpopulate(); Scene.RemoveUnusedVisuals(); },
///     static _ => { },
///     new() { EnforceStrictThreadAffinity = false });
/// </code>
/// <para>The option allows creating the streamer in <c>Game.LoadAsync</c>, which can run on another thread than <c>Game.Update</c>.</para>
/// <para>Semantic IDs are only checked for duplicates inside what one call loads.</para>
/// </remarks>
public sealed class AuthoredWorldRegions
{
    /// <summary>A loaded model. Its identity makes the scene draw the objects of several regions as instances.</summary>
    private sealed record Model(MeshVisual Visual, KeyValuePair<string, RgbaTextureImage>[] Textures);

    private readonly string _indexPath;
    private readonly CookedWorldIndex _index;
    // Models live while a region or a scene uses their mesh.
    private readonly Dictionary<string, WeakReference<Model>> _models = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<MeshData, Model> _modelByMesh = [];
    private readonly Lock _modelLock = new();

    private AuthoredWorldRegions(string indexPath, CookedWorldIndex index)
    {
        _indexPath = indexPath;
        _index = index;
        Descriptors = Array.ConvertAll(index.Regions, static region => new WorldRegionDescriptor(region.RegionId,
            region.BoundsMin, region.BoundsMax, region.EstimatedCpuBytes + region.EstimatedGpuBytes, region.SharedAssetHashes));
    }

    /// <summary>The ID, world bounds and estimated memory of each region.</summary>
    public IReadOnlyList<WorldRegionDescriptor> Descriptors { get; }

    /// <summary>Reads the world index on a worker thread, without any region.</summary>
    /// <param name="indexPath">Path of the cooked <c>world.smworld.json</c>.</param>
    /// <param name="cancellationToken">Cancels the read before it starts.</param>
    /// <exception cref="FileNotFoundException">The index is missing.</exception>
    /// <exception cref="InvalidDataException">The index is invalid.</exception>
    public static Task<AuthoredWorldRegions> OpenAsync(string indexPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexPath);
        var fullPath = Path.GetFullPath(indexPath);
        return Task.Run(() => Open(fullPath, cancellationToken), cancellationToken);
    }

    /// <summary>Reads a region and the models that no loaded region has yet, on a worker thread. Several loads can run at once.</summary>
    /// <param name="regionId">The ID of one of the <see cref="Descriptors"/>.</param>
    /// <param name="cancellationToken">Checked between files.</param>
    /// <exception cref="KeyNotFoundException">No region has the ID.</exception>
    /// <exception cref="FileNotFoundException">A cooked file is missing.</exception>
    /// <exception cref="InvalidDataException">A cooked file or object is invalid.</exception>
    public Task<AuthoredWorld> LoadAsync(string regionId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(regionId);
        var region = _index.FindRegion(regionId)
            ?? throw new KeyNotFoundException($"No region '{regionId}' in cooked world '{_indexPath}'.");
        return Task.Run(() => Load([region], cancellationToken), cancellationToken);
    }

    internal static AuthoredWorldRegions Open(string indexPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return new AuthoredWorldRegions(indexPath, Read(indexPath, "index", CookedWorldIndex.Load));
    }

    internal AuthoredWorld LoadAll(CancellationToken ct) => Load(_index.Regions, ct);

    private AuthoredWorld Load(CookedWorldRegionEntry[] entries, CancellationToken ct)
    {
        var root = Path.GetDirectoryName(_indexPath)!;
        var regions = new (string Path, CookedWorldRegion Region)[entries.Length];
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < entries.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var path = _index.ResolveSafePath(root, entries[i].PayloadRelativePath);
            var region = Read(path, "region", CookedWorldRegion.Load);
            if (!string.Equals(region.RegionId, entries[i].RegionId, StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"Cooked region '{path}' has id '{region.RegionId}' but the index expects '{entries[i].RegionId}'.");
            regions[i] = (path, region);
            foreach (var data in region.Entities)
            {
                if (data.AssetHash is not null)
                    hashes.Add(data.AssetHash);
            }
        }

        var visuals = LoadModels(root, hashes, ct);
        var objects = new List<AuthoredWorld.WorldObject>();
        var indexById = new Dictionary<string, int>(StringComparer.Ordinal);
        var regionById = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, region) in regions)
        {
            foreach (var data in region.Entities)
            {
                objects.Add(AuthoredWorld.Validate(data, path, visuals));

                if (string.IsNullOrWhiteSpace(data.SemanticId))
                    continue;
                if (!indexById.TryAdd(data.SemanticId, objects.Count - 1))
                    throw new InvalidDataException(
                        $"Semantic ID '{data.SemanticId}' is duplicated in regions '{regionById[data.SemanticId]}' " +
                        $"and '{region.RegionId}' ('{path}').");
                regionById.Add(data.SemanticId, region.RegionId);
            }
        }

        ct.ThrowIfCancellationRequested();
        return new AuthoredWorld(_indexPath, objects, indexById, visuals);
    }

    /// <summary>Loads the models one call at a time, so two regions never read the same one twice.</summary>
    private Dictionary<string, MeshVisual> LoadModels(string root, HashSet<string> hashes, CancellationToken ct)
    {
        var visuals = new Dictionary<string, MeshVisual>(StringComparer.Ordinal);
        lock (_modelLock)
        {
            var textures = new Dictionary<string, RgbaTextureImage>(StringComparer.Ordinal);
            foreach (var reference in _models.Values)
            {
                if (!reference.TryGetTarget(out var loaded))
                    continue;
                foreach (var (hash, image) in loaded.Textures)
                    textures.TryAdd(hash, image);
            }

            foreach (var shared in _index.SharedAssets)
            {
                if (!hashes.Contains(shared.AssetHash))
                    continue;
                ct.ThrowIfCancellationRequested();
                if (!_models.TryGetValue(shared.AssetHash, out var reference) || !reference.TryGetTarget(out var model))
                {
                    var path = _index.ResolveSafePath(root, shared.AssetRelativePath);
                    var visual = Read(path, "asset", file => StaticModelAsset.LoadCooked(file, textures)).ToVisual();
                    var used = new List<KeyValuePair<string, RgbaTextureImage>>();
                    foreach (var hash in shared.TextureHashes ?? [])
                    {
                        if (textures.TryGetValue(hash, out var image))
                            used.Add(new(hash, image));
                    }
                    model = new Model(visual, [.. used]);
                    _modelByMesh.Add(visual.Mesh, model);
                    _models[shared.AssetHash] = new(model);
                }
                visuals.Add(shared.AssetHash, model.Visual);
            }
        }
        return visuals;
    }

    private static T Read<T>(string path, string kind, Func<string, T> load)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Cooked world {kind} file '{path}' was not found.", path);
        try
        {
            return load(path);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or EndOfStreamException
            or ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException($"Cooked world {kind} file '{path}' is invalid: {ex.Message}", ex);
        }
    }
}
