using Smoke.Core;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Smoke.Assets.World;

/// <summary>Serializable quaternion for cooked world documents.</summary>
public readonly record struct SceneQuaternion(float X, float Y, float Z, float W)
{
    public static SceneQuaternion Identity => new(0f, 0f, 0f, 1f);

    public Quaternion Value => new(X, Y, Z, W);

    public static SceneQuaternion From(Quaternion q) => new(q.X, q.Y, q.Z, q.W);
}

/// <summary>Serializable typed metadata property stored on a cooked region entity without JsonElement.</summary>
public sealed record CookedExtraProperty(
    string Key,
    string Kind,
    string? StringValue = null,
    double? NumberValue = null,
    bool? BooleanValue = null,
    SceneVector? Vector3Value = null);

/// <summary>Serializable world-space collider box on a cooked region entity.</summary>
public sealed record CookedColliderBox(
    SceneVector Center,
    SceneVector Size,
    SceneQuaternion Orientation);

/// <summary>Summary of a region portal or key marker stored in the world index for streaming decisions.</summary>
public sealed record CookedWorldMarkerSummary(
    string SemanticId,
    string Role,
    SceneVector WorldPosition,
    string? TargetRegion = null,
    string? TargetPortal = null);

/// <summary>Metadata for a deduplicated shared cooked model asset referenced by one or more regions.</summary>
/// <remarks>
/// <c>ContentSha256</c> is the SHA-256 of the <c>.smasset</c> file; it is absent in indexes cooked before it existed.
/// <c>TextureHashes</c> names the textures of the model, which the models of a world share. <c>CompressedBytes</c> excludes them.
/// </remarks>
public sealed record CookedSharedAssetEntry(
    string AssetHash,
    string AssetRelativePath,
    string MeshName,
    int VertexCount,
    int TriangleCount,
    int PrimitiveCount,
    int MaterialCount,
    int TextureCount,
    long CompressedBytes,
    long EstimatedCpuBytes,
    long EstimatedGpuBytes,
    string? ContentSha256 = null,
    string[]? TextureHashes = null)
{
    /// <summary>Path of a texture of <see cref="TextureHashes"/>, relative to the world directory.</summary>
    public static string GetTextureRelativePath(string hash) => CookedTextureStore.GetRelativePath(hash);
}

/// <summary>Index entry describing one streamable world region without loading its meshes.</summary>
public sealed record CookedWorldRegionEntry(
    string RegionId,
    string RegionHash,
    string PayloadRelativePath,
    SceneVector BoundsMin,
    SceneVector BoundsMax,
    string[] SharedAssetHashes,
    int EntityCount,
    int MeshInstanceCount,
    int UniqueMeshCount,
    long CompressedBytes,
    long EstimatedCpuBytes,
    long EstimatedGpuBytes,
    CookedWorldMarkerSummary[] Portals);

/// <summary>
/// Versioned runtime index for a multi-region cooked GLB world (<c>.smworld.json</c>).
/// Consumed at runtime without any dependency on glTF importers or authoring tools.
/// </summary>
public sealed record CookedWorldIndex(
    int Version,
    string WorldId,
    string WorldHash,
    string OptionsHash,
    string Generator,
    CookedWorldRegionEntry[] Regions,
    CookedSharedAssetEntry[] SharedAssets)
{
    public const string FileName = "world.smworld.json";
    public const int CurrentVersion = 1;
    private const int MaximumDocumentBytes = 16 * 1024 * 1024;

    public static CookedWorldIndex Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = File.OpenRead(path);
        if (stream.Length > MaximumDocumentBytes)
            throw new InvalidDataException("Cooked world index exceeds 16 MiB.");
        var index = JsonSerializer.Deserialize(stream, AssetJsonContext.Default.CookedWorldIndex)
            ?? throw new InvalidDataException("Cooked world index is empty.");
        index.Validate();
        return index;
    }

    public Task SaveAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Validate();
        return AtomicFile.ReplaceAsync(
            path,
            (stream, token) => JsonSerializer.SerializeAsync(stream, this, AssetJsonContext.Default.CookedWorldIndex, token),
            cancellationToken: cancellationToken);
    }

    public string ResolveSafePath(string rootDirectory, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ValidateRelativePath(relativePath);
        var fullRoot = Path.GetFullPath(rootDirectory);
        var combined = Path.GetFullPath(Path.Combine(fullRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!combined.StartsWith(rootWithSep, comparison))
            throw new InvalidDataException($"Cooked asset path '{relativePath}' escapes the world directory.");
        return combined;
    }

    public CookedWorldRegionEntry? FindRegion(string regionId)
    {
        for (var i = 0; i < Regions.Length; i++)
        {
            if (string.Equals(Regions[i].RegionId, regionId, StringComparison.Ordinal))
                return Regions[i];
        }
        return null;
    }

    public CookedSharedAssetEntry? FindSharedAsset(string assetHash)
    {
        for (var i = 0; i < SharedAssets.Length; i++)
        {
            if (string.Equals(SharedAssets[i].AssetHash, assetHash, StringComparison.Ordinal))
                return SharedAssets[i];
        }
        return null;
    }

    public void Validate()
    {
        if (Version != CurrentVersion)
            throw new InvalidDataException($"Unsupported cooked world index version {Version} (expected {CurrentVersion}).");
        if (string.IsNullOrWhiteSpace(WorldId) || string.IsNullOrWhiteSpace(WorldHash))
            throw new InvalidDataException("Cooked world index requires non-empty WorldId and WorldHash.");
        if (Regions is null || SharedAssets is null)
            throw new InvalidDataException("Cooked world index requires Regions and SharedAssets arrays.");

        var regionIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var region in Regions)
        {
            if (region is null || string.IsNullOrWhiteSpace(region.RegionId) || !regionIds.Add(region.RegionId))
                throw new InvalidDataException("Cooked world index contains a missing or duplicate RegionId.");
            ValidateRelativePath(region.PayloadRelativePath);
            if (!IsFinite(region.BoundsMin.Value) || !IsFinite(region.BoundsMax.Value))
                throw new InvalidDataException($"Region '{region.RegionId}' has non-finite bounds.");
        }

        var assetHashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var asset in SharedAssets)
        {
            if (asset is null || string.IsNullOrWhiteSpace(asset.AssetHash) || !assetHashes.Add(asset.AssetHash))
                throw new InvalidDataException("Cooked world index contains a missing or duplicate SharedAsset hash.");
            ValidateRelativePath(asset.AssetRelativePath);
            if (asset.TextureHashes?.All(CookedTextureStore.IsHash) == false)
                throw new InvalidDataException($"Cooked asset '{asset.AssetHash}' has an invalid texture hash.");
        }
    }

    internal static void ValidateRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath) || relativePath.Contains(':'))
            throw new InvalidDataException($"Invalid relative cooked path '{relativePath}'.");
        var normalized = relativePath.Replace('\\', '/');
        foreach (var segment in normalized.Split('/'))
        {
            if (segment is "" or "." or "..")
                throw new InvalidDataException($"Unsafe relative cooked path '{relativePath}'.");
        }
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}

/// <summary>One prepared entity inside a cooked world region.</summary>
public sealed record CookedRegionEntity(
    string? SemanticId,
    string LocalKey,
    string Name,
    int? ParentIndex,
    int SourceNodeIndex,
    SceneVector LocalPosition,
    SceneQuaternion LocalRotation,
    SceneVector LocalScale,
    SceneVector WorldPosition,
    SceneQuaternion WorldRotation,
    SceneVector WorldScale,
    SceneVector WorldBoundsMin,
    SceneVector WorldBoundsMax,
    string? AssetHash,
    string? MeshName,
    string[] MaterialNames,
    CookedColliderBox? Collider,
    bool IsWalkable,
    bool HasCollision,
    string? Role,
    string? Interaction,
    string? TargetRegion,
    string? TargetPortal,
    CookedExtraProperty[] Extras,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HasMeshCollider = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] uint SurfaceTag = 0)
{
    public string EffectiveId => !string.IsNullOrWhiteSpace(SemanticId) ? SemanticId : LocalKey;
}

/// <summary>Versioned runtime payload for one prepared region (<c>.smregion.json</c>).</summary>
public sealed record CookedWorldRegion(
    int Version,
    string RegionId,
    string RegionHash,
    SceneVector BoundsMin,
    SceneVector BoundsMax,
    CookedRegionEntity[] Entities)
{
    public const int CurrentVersion = 1;
    private const int MaximumDocumentBytes = 32 * 1024 * 1024;

    public static CookedWorldRegion Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = File.OpenRead(path);
        if (stream.Length > MaximumDocumentBytes)
            throw new InvalidDataException("Cooked region document exceeds 32 MiB.");
        var region = JsonSerializer.Deserialize(stream, AssetJsonContext.Default.CookedWorldRegion)
            ?? throw new InvalidDataException("Cooked region document is empty.");
        region.Validate();
        return region;
    }

    public Task SaveAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Validate();
        var bytes = ToUtf8Bytes();
        return AtomicFile.ReplaceAsync(
            path,
            (stream, token) => stream.WriteAsync(bytes, token).AsTask(),
            cancellationToken: cancellationToken);
    }

    /// <summary>The exact bytes <see cref="SaveAsync"/> writes.</summary>
    internal byte[] ToUtf8Bytes() => JsonSerializer.SerializeToUtf8Bytes(this, AssetJsonContext.Default.CookedWorldRegion);

    public CookedRegionEntity? FindBySemanticId(string semanticId)
    {
        for (var i = 0; i < Entities.Length; i++)
        {
            if (string.Equals(Entities[i].SemanticId, semanticId, StringComparison.Ordinal))
                return Entities[i];
        }
        return null;
    }

    public void Validate()
    {
        if (Version != CurrentVersion)
            throw new InvalidDataException($"Unsupported cooked region version {Version} (expected {CurrentVersion}).");
        if (string.IsNullOrWhiteSpace(RegionId) || string.IsNullOrWhiteSpace(RegionHash) || Entities is null)
            throw new InvalidDataException("Cooked region document is missing required header fields.");

        for (var i = 0; i < Entities.Length; i++)
        {
            var e = Entities[i];
            if (e is null || string.IsNullOrWhiteSpace(e.LocalKey))
                throw new InvalidDataException($"Cooked region '{RegionId}' entity {i} is invalid.");
            if (e.ParentIndex is int p && (uint)p >= (uint)i)
                throw new InvalidDataException($"Cooked region '{RegionId}' entity {i} has invalid parent index {p}.");
        }
    }
}
