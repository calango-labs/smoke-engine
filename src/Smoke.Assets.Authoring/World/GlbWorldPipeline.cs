using Smoke.Assets.Gltf;
using Smoke.Assets.World;
using Smoke.Core;
using Smoke.Graphics.Abstractions;
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Smoke.Assets.Authoring.World;

/// <summary>
/// Offline GLB world pipeline: imports single or multi-region GLB worlds, runs structured validation,
/// prepares deduplicated incremental cooked outputs with atomic commit, and computes semantic diffs by ID.
/// </summary>
public static class GlbWorldPipeline
{
    private const uint GlbMagic = 0x46546C67;
    private const uint JsonChunk = 0x4E4F534A;
    private const uint BinaryChunk = 0x004E4942;
    private const int VertexStrideBytes = 60; // MeshVertex layout: pos(12)+color(12)+norm(12)+uv(8)+tan(16)
    private const string RegionHashPlaceholder = "0000000000000000";
    private const string EstimationFormulaDoc =
        "CPU bytes = sum(uniqueVertices*60 + uniqueIndices*4 + decodedRgba8Pixels); " +
        "GPU bytes = sum(uniqueVertices*60 + uniqueIndices*4 + textureBaseBytes * (1.333 when mipmaps enabled else 1.0)); " +
        "shared meshes/images deduplicated by SHA-256 content hash across regions. Estimates are not measured VRAM.";

    private sealed record RegionSource(
        string RegionId,
        string FullPath,
        string RelativePath,
        Vector3? IndexBoundsMin,
        Vector3? IndexBoundsMax);

    private sealed record PreparedAssetWork(
        string AssetHash,
        string RelativePath,
        string MeshName,
        StaticModelAsset Asset,
        int VertexCount,
        int TriangleCount,
        int PrimitiveCount,
        int MaterialCount,
        int TextureCount,
        long EstimatedCpuBytes,
        long EstimatedGpuBytes,
        IReadOnlyList<(string Hash, long CpuBytes, long GpuBytes)> Images);

    private sealed record AnalyzedRegion(
        RegionSource Source,
        long FileBytes,
        CookedWorldRegion Region,
        WorldRegionStats Stats,
        CookedWorldMarkerSummary[] Portals,
        string[] SharedAssetHashes,
        Dictionary<string, PreparedAssetWork> AssetsByHash);

    /// <summary>Inspects and validates a single GLB or a multi-region GLB world index without writing output.</summary>
    public static WorldValidationReport InspectAndValidate(
        string inputPath,
        WorldCookOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new WorldCookOptions();
        var (report, _, _) = AnalyzeWorld(inputPath, options, cancellationToken);
        return report;
    }

    /// <summary>
    /// Validates and incrementally cooks a GLB world into <paramref name="outputDirectory"/>.
    /// Never overwrites the last valid published index when validation fails, an error occurs, or cancellation is requested.
    /// Once a changed world is published, removes the files of older cooks; see <see cref="WorldCookOptions.RemoveUnusedFiles"/>.
    /// </summary>
    public static async Task<WorldCookResult> CookWorldAsync(
        string inputPath,
        string outputDirectory,
        WorldCookOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        options ??= new WorldCookOptions();
        if (options.LodTriangleRatios.Length != 0)
            StaticModelAuthoring.ValidateLodRatios(options.LodTriangleRatios);

        var fullInput = Path.GetFullPath(inputPath);
        var fullOutput = Path.GetFullPath(outputDirectory);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (comparer.Equals(Path.GetDirectoryName(fullInput), fullOutput) &&
            File.Exists(fullInput))
        {
            throw new ArgumentException("Cook output directory must be separate from the source GLB directory.", nameof(outputDirectory));
        }

        var (report, worldId, analyzedRegions) = AnalyzeWorld(fullInput, options, cancellationToken);
        var decisions = new List<WorldCookAssetDecision>();

        if (report.HasErrors)
        {
            return new WorldCookResult(
                Published: false,
                IndexPath: null,
                WorldIndex: null,
                ValidationReport: report,
                Decisions: [],
                PreparedRegions: 0,
                ReusedRegions: 0,
                PreparedAssets: 0,
                ReusedAssets: 0,
                RemovedFiles: 0);
        }

        cancellationToken.ThrowIfCancellationRequested();

        var optionsHash = ComputeOptionsHash(options);
        var indexPath = Path.Combine(fullOutput, CookedWorldIndex.FileName);
        CookedWorldIndex? previousIndex = null;
        if (File.Exists(indexPath))
        {
            try
            {
                previousIndex = CookedWorldIndex.Load(indexPath);
            }
            catch
            {
                previousIndex = null;
            }
        }

        Directory.CreateDirectory(fullOutput);
        var assetsDir = Path.Combine(fullOutput, "assets");
        var regionsDir = Path.Combine(fullOutput, "regions");
        Directory.CreateDirectory(assetsDir);
        Directory.CreateDirectory(regionsDir);

        var stagingDir = Path.Combine(fullOutput, $".staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        var preparedAssets = 0;
        var reusedAssets = 0;
        var preparedRegions = 0;
        var reusedRegions = 0;

        try
        {
            // Collect all unique shared assets across regions
            var allAssets = new Dictionary<string, PreparedAssetWork>(StringComparer.Ordinal);
            foreach (var region in analyzedRegions)
            {
                foreach (var (hash, work) in region.AssetsByHash)
                    allAssets.TryAdd(hash, work);
            }

            var textures = new CookedTextureStore(fullOutput);
            var sharedEntries = new List<CookedSharedAssetEntry>(allAssets.Count);
            foreach (var assetWork in allAssets.Values.OrderBy(static a => a.AssetHash, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var targetPath = Path.Combine(fullOutput, assetWork.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                var existed = File.Exists(targetPath);
                var previousAsset = previousIndex?.FindSharedAsset(assetWork.AssetHash);
                var recordedSha256 = previousAsset?.ContentSha256;
                var contentSha256 = existed && recordedSha256 is not null
                    ? await ComputeFileSha256Async(targetPath, cancellationToken).ConfigureAwait(false)
                    : null;
                var textureHashes = previousAsset?.TextureHashes;
                var intact = contentSha256 is not null && textureHashes is not null &&
                    string.Equals(contentSha256, recordedSha256, StringComparison.Ordinal);
                for (var i = 0; intact && i < textureHashes!.Length; i++)
                    intact = await textures.IsIntactAsync(textureHashes[i], cancellationToken).ConfigureAwait(false);

                if (intact)
                {
                    reusedAssets++;
                    decisions.Add(new WorldCookAssetDecision(
                        "asset", assetWork.MeshName, assetWork.AssetHash, WorldCookAction.Reused,
                        "Content, options, and format version hash matched and the existing .smasset and its textures are intact."));
                }
                else
                {
                    var stagedAsset = Path.Combine(stagingDir, $"{assetWork.AssetHash}{StaticModelAsset.CookedExtension}");
                    // Simplified only now, so that a reused model costs nothing. The ratios are part of the asset hash.
                    var model = options.LodTriangleRatios.Length == 0
                        ? assetWork.Asset
                        : StaticModelAuthoring.AddLods(assetWork.Asset, options.LodTriangleRatios);
                    textureHashes = await model.WriteCookedAsync(stagedAsset, options.CompressTextures, textures, cancellationToken)
                        .ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();

                    contentSha256 = await ComputeFileSha256Async(stagedAsset, cancellationToken).ConfigureAwait(false);
                    File.Move(stagedAsset, targetPath, overwrite: true);

                    preparedAssets++;
                    var reason = existed || previousAsset is not null
                        ? "Existing .smasset or one of its textures is missing, damaged or has no recorded content hash; rebuilt."
                        : previousIndex is not null && previousIndex.OptionsHash != optionsHash
                            ? "Cook options changed; invalidated and rebuilt .smasset."
                            : "New or modified mesh/material/texture content hash.";
                    decisions.Add(new WorldCookAssetDecision(
                        "asset", assetWork.MeshName, assetWork.AssetHash, WorldCookAction.Prepared, reason));
                }

                var compressedBytes = new FileInfo(targetPath).Length;
                sharedEntries.Add(new CookedSharedAssetEntry(
                    assetWork.AssetHash,
                    assetWork.RelativePath,
                    assetWork.MeshName,
                    assetWork.VertexCount,
                    assetWork.TriangleCount,
                    assetWork.PrimitiveCount,
                    assetWork.MaterialCount,
                    assetWork.TextureCount,
                    compressedBytes,
                    assetWork.EstimatedCpuBytes,
                    assetWork.EstimatedGpuBytes,
                    contentSha256,
                    textureHashes));
            }

            var regionEntries = new List<CookedWorldRegionEntry>(analyzedRegions.Count);
            var worldHashBuilder = new StringBuilder();
            worldHashBuilder.Append(optionsHash).Append('|');

            foreach (var region in analyzedRegions.OrderBy(static r => r.Source.RegionId, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Hashed here because only a world without errors is sure to be serializable.
                var regionHash = ComputeSha256Hex16(region.Region.ToUtf8Bytes());
                var payload = region.Region with { RegionHash = regionHash };
                var payloadRelPath = $"regions/{SanitizeFileToken(region.Source.RegionId)}-{regionHash}.smregion.json";
                var targetRegionPath = Path.Combine(fullOutput, payloadRelPath.Replace('/', Path.DirectorySeparatorChar));
                var prevRegion = previousIndex?.FindRegion(region.Source.RegionId);

                var existed = File.Exists(targetRegionPath);
                var unchanged = prevRegion is not null &&
                    string.Equals(prevRegion.RegionHash, regionHash, StringComparison.Ordinal) &&
                    string.Equals(previousIndex?.OptionsHash, optionsHash, StringComparison.Ordinal);

                if (unchanged && existed &&
                    (await File.ReadAllBytesAsync(targetRegionPath, cancellationToken).ConfigureAwait(false))
                        .AsSpan().SequenceEqual(payload.ToUtf8Bytes()))
                {
                    reusedRegions++;
                    decisions.Add(new WorldCookAssetDecision(
                        "region", region.Source.RegionId, regionHash, WorldCookAction.Reused,
                        "Region content, shared asset hashes, and cook options unchanged."));
                }
                else
                {
                    var stagedRegion = Path.Combine(stagingDir, $"{SanitizeFileToken(region.Source.RegionId)}-{regionHash}.smregion.json");
                    await payload.SaveAsync(stagedRegion, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(stagedRegion, targetRegionPath, overwrite: true);

                    preparedRegions++;
                    var reason = unchanged
                        ? "Existing region payload is missing or damaged; rebuilt."
                        : prevRegion is null
                            ? "Region prepared for the first time."
                            : previousIndex?.OptionsHash != optionsHash
                                ? "Cook options changed; region invalidated and rebuilt."
                                : "Localized entity/transform/resource change detected in region.";
                    decisions.Add(new WorldCookAssetDecision(
                        "region", region.Source.RegionId, regionHash, WorldCookAction.Prepared, reason));
                }

                var regionPayloadBytes = new FileInfo(targetRegionPath).Length;
                regionEntries.Add(new CookedWorldRegionEntry(
                    region.Source.RegionId,
                    regionHash,
                    payloadRelPath,
                    region.Region.BoundsMin,
                    region.Region.BoundsMax,
                    region.SharedAssetHashes,
                    region.Stats.EntityCount,
                    region.Stats.MeshInstanceCount,
                    region.Stats.UniqueMeshCount,
                    regionPayloadBytes,
                    region.Stats.EstimatedCpuBytes,
                    region.Stats.EstimatedGpuBytes,
                    region.Portals));

                worldHashBuilder.Append(region.Source.RegionId).Append(':').Append(regionHash).Append('|');
            }

            var worldHash = ComputeSha256Hex16(worldHashBuilder.ToString());
            var cookedIndex = new CookedWorldIndex(
                CookedWorldIndex.CurrentVersion,
                worldId,
                worldHash,
                optionsHash,
                "Smoke.Assets.Authoring.GlbWorldPipeline",
                [.. regionEntries],
                [.. sharedEntries]);
            cookedIndex.Validate();

            // Verify every referenced file exists before publishing the index
            foreach (var r in cookedIndex.Regions)
            {
                if (!File.Exists(cookedIndex.ResolveSafePath(fullOutput, r.PayloadRelativePath)))
                    throw new IOException($"Staged region payload missing before commit: '{r.PayloadRelativePath}'.");
            }
            foreach (var a in cookedIndex.SharedAssets)
            {
                if (!File.Exists(cookedIndex.ResolveSafePath(fullOutput, a.AssetRelativePath)))
                    throw new IOException($"Staged shared asset missing before commit: '{a.AssetRelativePath}'.");
                foreach (var hash in a.TextureHashes ?? [])
                {
                    if (!File.Exists(Path.Combine(fullOutput, CookedSharedAssetEntry.GetTextureRelativePath(hash))))
                        throw new IOException($"Cooked texture '{hash}' missing before commit.");
                }
            }

            if (options.BeforeCommitAsync is not null)
                await options.BeforeCommitAsync(stagingDir, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            await cookedIndex.SaveAsync(indexPath, cancellationToken).ConfigureAwait(false);

            // Without a readable previous index, nothing says which files a running game may still load.
            var removedFiles = options.RemoveUnusedFiles && previousIndex is not null
                ? CookedWorldPruner.Prune(fullOutput, cookedIndex, previousIndex, stagingDir)
                : 0;

            return new WorldCookResult(
                Published: true,
                IndexPath: indexPath,
                WorldIndex: cookedIndex,
                ValidationReport: report,
                Decisions: [.. decisions],
                PreparedRegions: preparedRegions,
                ReusedRegions: reusedRegions,
                PreparedAssets: preparedAssets,
                ReusedAssets: reusedAssets,
                RemovedFiles: removedFiles);
        }
        finally
        {
            try
            {
                if (Directory.Exists(stagingDir))
                    Directory.Delete(stagingDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup of staging directory.
            }
        }
    }

    /// <summary>Computes a semantic diff by <c>semanticId</c> between two cooked worlds, independent of node order or JSON formatting.</summary>
    public static WorldSemanticDiffReport DiffCookedWorlds(string beforeIndexPath, string afterIndexPath)
    {
        var beforeDir = Path.GetDirectoryName(Path.GetFullPath(beforeIndexPath))!;
        var afterDir = Path.GetDirectoryName(Path.GetFullPath(afterIndexPath))!;
        var beforeIndex = CookedWorldIndex.Load(beforeIndexPath);
        var afterIndex = CookedWorldIndex.Load(afterIndexPath);

        var beforeMap = LoadEntityMap(beforeIndex, beforeDir);
        var afterMap = LoadEntityMap(afterIndex, afterDir);

        var changes = new List<WorldEntityDiff>();
        var added = 0;
        var removed = 0;
        var modified = 0;

        foreach (var (key, afterItem) in afterMap.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            if (!beforeMap.TryGetValue(key, out var beforeItem))
            {
                added++;
                changes.Add(new WorldEntityDiff(afterItem.RegionId, afterItem.Entity.EffectiveId, WorldDiffChangeKind.Added, ["entity"], "Entity added."));
                continue;
            }

            var diffFields = CompareEntities(beforeItem.Entity, beforeItem.ParentId, afterItem.Entity, afterItem.ParentId);
            if (diffFields.Count > 0)
            {
                modified++;
                changes.Add(new WorldEntityDiff(
                    afterItem.RegionId,
                    afterItem.Entity.EffectiveId,
                    WorldDiffChangeKind.Modified,
                    [.. diffFields],
                    $"Modified: {string.Join(", ", diffFields)}"));
            }
        }

        foreach (var (key, beforeItem) in beforeMap.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            if (!afterMap.ContainsKey(key))
            {
                removed++;
                changes.Add(new WorldEntityDiff(beforeItem.RegionId, beforeItem.Entity.EffectiveId, WorldDiffChangeKind.Removed, ["entity"], "Entity removed."));
            }
        }

        return new WorldSemanticDiffReport(
            WorldSemanticDiffReport.CurrentVersion,
            beforeIndex.WorldHash,
            afterIndex.WorldHash,
            changes.Count > 0,
            added,
            removed,
            modified,
            [.. changes]);
    }

    private static Dictionary<string, (string RegionId, CookedRegionEntity Entity, string? ParentId)> LoadEntityMap(
        CookedWorldIndex index,
        string rootDir)
    {
        var map = new Dictionary<string, (string, CookedRegionEntity, string?)>(StringComparer.Ordinal);
        foreach (var regionEntry in index.Regions)
        {
            var region = CookedWorldRegion.Load(index.ResolveSafePath(rootDir, regionEntry.PayloadRelativePath));
            foreach (var entity in region.Entities)
            {
                var parentId = entity.ParentIndex is int p ? region.Entities[p].EffectiveId : null;
                var key = $"{regionEntry.RegionId}::{entity.EffectiveId}";
                map[key] = (regionEntry.RegionId, entity, parentId);
            }
        }
        return map;
    }

    private static List<string> CompareEntities(
        CookedRegionEntity a,
        string? parentA,
        CookedRegionEntity b,
        string? parentB)
    {
        var fields = new List<string>();
        if (!string.Equals(parentA, parentB, StringComparison.Ordinal))
            fields.Add("parent");
        if (!VecEqual(a.WorldPosition.Value, b.WorldPosition.Value, 1e-4f) ||
            !QuatEqual(a.WorldRotation.Value, b.WorldRotation.Value, 1e-4f) ||
            !VecEqual(a.WorldScale.Value, b.WorldScale.Value, 1e-4f))
            fields.Add("transform");
        if (!string.Equals(a.AssetHash, b.AssetHash, StringComparison.Ordinal))
            fields.Add("meshAsset");
        if (!a.MaterialNames.SequenceEqual(b.MaterialNames, StringComparer.Ordinal))
            fields.Add("materials");
        if (a.HasCollision != b.HasCollision || !ColliderEqual(a.Collider, b.Collider) ||
            a.HasMeshCollider != b.HasMeshCollider || a.SurfaceTag != b.SurfaceTag)
            fields.Add("collision");
        if (a.IsWalkable != b.IsWalkable ||
            !string.Equals(a.Role, b.Role, StringComparison.Ordinal) ||
            !string.Equals(a.Interaction, b.Interaction, StringComparison.Ordinal) ||
            !string.Equals(a.TargetRegion, b.TargetRegion, StringComparison.Ordinal) ||
            !string.Equals(a.TargetPortal, b.TargetPortal, StringComparison.Ordinal) ||
            !ExtrasEqual(a.Extras, b.Extras))
            fields.Add("metadata");
        return fields;
    }

    private static bool VecEqual(Vector3 a, Vector3 b, float eps) => Vector3.DistanceSquared(a, b) <= eps * eps;

    private static bool QuatEqual(Quaternion a, Quaternion b, float eps) =>
        MathF.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))) >= 1f - eps;

    private static bool ColliderEqual(CookedColliderBox? a, CookedColliderBox? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        return VecEqual(a.Center.Value, b.Center.Value, 1e-4f) &&
               VecEqual(a.Size.Value, b.Size.Value, 1e-4f) &&
               QuatEqual(a.Orientation.Value, b.Orientation.Value, 1e-4f);
    }

    private static bool ExtrasEqual(CookedExtraProperty[] a, CookedExtraProperty[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    private static (WorldValidationReport Report, string WorldId, List<AnalyzedRegion> Regions) AnalyzeWorld(
        string inputPath,
        WorldCookOptions options,
        CancellationToken cancellationToken)
    {
        var findings = new List<WorldDiagnostic>();
        var fullInput = Path.GetFullPath(inputPath);
        var rootDir = Path.GetDirectoryName(fullInput)!;
        var worldId = Path.GetFileNameWithoutExtension(fullInput);
        var mapping = options.MappingProfile;

        var sources = new List<RegionSource>();
        if (!File.Exists(fullInput))
        {
            findings.Add(new WorldDiagnostic(
                "GLB_FILE_NOT_FOUND", WorldValidationSeverity.Error, WorldValidationCategory.InputFailure,
                $"Input GLB file does not exist: '{Path.GetFileName(fullInput)}'.",
                RelativeFile: Path.GetFileName(fullInput),
                Suggestion: "Provide an existing .glb file or world index GLB."));
            return (BuildReport(worldId, options, [], findings, 0, 0, 0, 0, 0, 0, 0, 0, 0), worldId, []);
        }

        // Inspect entry GLB to see if it is a world_index GLB or a single-region GLB
        var entryBytes = File.ReadAllBytes(fullInput);
        var entryRel = Path.GetFileName(fullInput);
        if (!ValidateGlbContainer(entryBytes, entryRel, null, options, findings))
        {
            return (BuildReport(worldId, options, [], findings, entryBytes.Length, 0, 0, 0, 0, 0, 0, 0, 0), worldId, []);
        }

        ImportedScene entryScene;
        try
        {
            entryScene = GlbMeshImporter.LoadSceneCore(entryBytes, worldId, requestedSceneIndex: null, allowEmptyMeshes: true);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            findings.Add(new WorldDiagnostic(
                ex is NotSupportedException ? "GLB_UNSUPPORTED_FEATURE" : "GLB_PARSE_ERROR",
                WorldValidationSeverity.Error,
                ex is NotSupportedException ? WorldValidationCategory.UnsupportedFeature : WorldValidationCategory.InputFailure,
                ex.Message,
                RelativeFile: entryRel));
            return (BuildReport(worldId, options, [], findings, entryBytes.Length, 0, 0, 0, 0, 0, 0, 0, 0), worldId, []);
        }

        var regionRefNodes = new List<ImportedSceneNode>();
        foreach (var node in entryScene.Nodes.Span)
        {
            if (node.TryGetExtraString(mapping.RoleKey, out var role) &&
                string.Equals(role, mapping.RegionRefRole, StringComparison.Ordinal))
            {
                regionRefNodes.Add(node);
            }
        }

        if (regionRefNodes.Count > 0)
        {
            var seenRegions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rNode in regionRefNodes)
            {
                rNode.TryGetExtraString(mapping.RegionIdKey, out var regionId);
                rNode.TryGetExtraString(mapping.SourceFileKey, out var sourceFile);
                if (string.IsNullOrWhiteSpace(regionId) || string.IsNullOrWhiteSpace(sourceFile))
                {
                    findings.Add(new WorldDiagnostic(
                        "WORLD_INDEX_INVALID_REGION_REF", WorldValidationSeverity.Error, WorldValidationCategory.ContentIssue,
                        $"Region reference node '{rNode.Name}' is missing '{mapping.RegionIdKey}' or '{mapping.SourceFileKey}'.",
                        RelativeFile: entryRel, NodeIndex: rNode.SourceNodeIndex));
                    continue;
                }
                if (!seenRegions.Add(regionId))
                {
                    findings.Add(new WorldDiagnostic(
                        "WORLD_DUPLICATE_REGION_ID", WorldValidationSeverity.Error, WorldValidationCategory.ContentIssue,
                        $"Duplicate regionId '{regionId}' in world index.",
                        RelativeFile: entryRel, RegionId: regionId, NodeIndex: rNode.SourceNodeIndex));
                    continue;
                }

                if (!TryResolveAuthorizedRegionFile(rootDir, sourceFile, out var resolvedPath, out var reason))
                {
                    findings.Add(new WorldDiagnostic(
                        "WORLD_UNSAFE_REGION_PATH", WorldValidationSeverity.Error, WorldValidationCategory.InputFailure,
                        $"Region '{regionId}' references unauthorized path '{sourceFile}': {reason}",
                        RelativeFile: entryRel, RegionId: regionId, Field: mapping.SourceFileKey, ObservedValue: sourceFile));
                    continue;
                }

                Vector3? idxMin = rNode.TryGetExtraVector3("boundsMin", out var bMin) ? bMin : null;
                Vector3? idxMax = rNode.TryGetExtraVector3("boundsMax", out var bMax) ? bMax : null;
                sources.Add(new RegionSource(regionId, resolvedPath, sourceFile.Replace('\\', '/'), idxMin, idxMax));
            }
        }
        else
        {
            sources.Add(new RegionSource(worldId, fullInput, entryRel, null, null));
        }

        var analyzed = new List<AnalyzedRegion>(sources.Count);
        var globalAssetsByHash = new Dictionary<string, PreparedAssetWork>(StringComparer.Ordinal);
        var globalTextureHashes = new HashSet<string>(StringComparer.Ordinal);
        var globalMaterialSignatures = new HashSet<string>(StringComparer.Ordinal);
        var allPortalsById = new Dictionary<string, (string RegionId, CookedWorldMarkerSummary Marker)>(StringComparer.Ordinal);
        var totalSourceBytes = regionRefNodes.Count > 0 ? (long)entryBytes.Length : 0L;
        var duplicatedAssetBytes = 0L;

        foreach (var src in sources.OrderBy(static s => s.RegionId, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(src.FullPath))
            {
                findings.Add(new WorldDiagnostic(
                    "REGION_FILE_NOT_FOUND", WorldValidationSeverity.Error, WorldValidationCategory.InputFailure,
                    $"Region '{src.RegionId}' file '{src.RelativePath}' does not exist.",
                    RelativeFile: src.RelativePath, RegionId: src.RegionId));
                continue;
            }

            var bytes = File.ReadAllBytes(src.FullPath);
            totalSourceBytes += bytes.Length;

            if (!ValidateGlbContainer(bytes, src.RelativePath, src.RegionId, options, findings))
                continue;

            var regionResult = AnalyzeSingleRegion(src, bytes, options, findings, globalTextureHashes, globalMaterialSignatures);
            if (regionResult is null)
                continue;

            foreach (var (hash, assetWork) in regionResult.AssetsByHash)
            {
                if (!globalAssetsByHash.TryAdd(hash, assetWork))
                    duplicatedAssetBytes += assetWork.EstimatedCpuBytes;
            }

            foreach (var portal in regionResult.Portals)
            {
                if (!allPortalsById.TryAdd(portal.SemanticId, (src.RegionId, portal)))
                {
                    findings.Add(new WorldDiagnostic(
                        "WORLD_DUPLICATE_PORTAL_ID", WorldValidationSeverity.Error, WorldValidationCategory.ContentIssue,
                        $"Portal semanticId '{portal.SemanticId}' is duplicated across regions.",
                        RelativeFile: src.RelativePath, RegionId: src.RegionId, SemanticId: portal.SemanticId));
                }
            }

            analyzed.Add(regionResult);
        }

        // Cross-region portal reference verification
        foreach (var region in analyzed)
        {
            foreach (var portal in region.Portals)
            {
                if (!string.IsNullOrWhiteSpace(portal.TargetPortal) &&
                    !allPortalsById.ContainsKey(portal.TargetPortal))
                {
                    findings.Add(new WorldDiagnostic(
                        "WORLD_UNRESOLVED_PORTAL_TARGET", WorldValidationSeverity.Error, WorldValidationCategory.ContentIssue,
                        $"Portal '{portal.SemanticId}' in region '{region.Source.RegionId}' references missing targetPortal '{portal.TargetPortal}'.",
                        RelativeFile: region.Source.RelativePath,
                        RegionId: region.Source.RegionId,
                        SemanticId: portal.SemanticId,
                        Field: mapping.TargetPortalKey,
                        ObservedValue: portal.TargetPortal,
                        Suggestion: "Author a matching portal marker in the target region."));
                }
            }
        }

        var uniqueVertices = globalAssetsByHash.Values.Sum(static a => a.VertexCount);
        var uniqueTriangles = globalAssetsByHash.Values.Sum(static a => a.TriangleCount);
        var globalCpu = 0L;
        var globalGpu = 0L;
        var globalImages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var asset in globalAssetsByHash.Values)
            AddEstimates(asset, globalImages, ref globalCpu, ref globalGpu);
        var globalMips = options.GenerateMipmaps ? globalGpu / 4 : 0;

        var report = BuildReport(
            worldId,
            options,
            analyzed.Select(static r => r.Stats).ToArray(),
            findings,
            totalSourceBytes,
            globalAssetsByHash.Count,
            uniqueVertices,
            uniqueTriangles,
            globalMaterialSignatures.Count,
            globalTextureHashes.Count,
            globalCpu,
            globalGpu,
            duplicatedAssetBytes);

        return (report, worldId, analyzed);
    }

    private static AnalyzedRegion? AnalyzeSingleRegion(
        RegionSource source,
        byte[] bytes,
        WorldCookOptions options,
        List<WorldDiagnostic> findings,
        HashSet<string> globalTextureHashes,
        HashSet<string> globalMaterialSignatures)
    {
        ImportedScene scene;
        try
        {
            scene = GlbMeshImporter.LoadSceneCore(bytes, source.RegionId, requestedSceneIndex: null, allowEmptyMeshes: false);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            findings.Add(new WorldDiagnostic(
                ex is NotSupportedException ? "GLB_UNSUPPORTED_FEATURE" : "GLB_IMPORT_ERROR",
                WorldValidationSeverity.Error,
                ex is NotSupportedException ? WorldValidationCategory.UnsupportedFeature : WorldValidationCategory.InputFailure,
                ex.Message,
                RelativeFile: source.RelativePath,
                RegionId: source.RegionId));
            return null;
        }

        var mapping = options.MappingProfile;
        var nodes = scene.Nodes.Span;
        var meshes = scene.Meshes.Span;
        var materials = scene.Materials.Span;
        var images = scene.Images.Span;
        var textures = scene.Textures.Span;
        var worldMatrices = AssetExtractionHelpers.ComputeWorldMatrices(nodes);

        // Decode images once per region and detect duplicate embedded images by SHA-256
        RgbaTextureImage[] decodedImages;
        try
        {
            decodedImages = PngImageDecoder.Instance.DecodeAll(images);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            findings.Add(new WorldDiagnostic(
                ex is NotSupportedException ? "GLB_UNSUPPORTED_FEATURE" : "GLB_IMPORT_ERROR",
                WorldValidationSeverity.Error,
                ex is NotSupportedException ? WorldValidationCategory.UnsupportedFeature : WorldValidationCategory.InputFailure,
                ex.Message,
                RelativeFile: source.RelativePath,
                RegionId: source.RegionId,
                Field: "images"));
            return null;
        }
        var seenImageHashes = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < images.Length; i++)
        {
            var imgHash = ComputeSha256Hex16(images[i].Bytes.Span);
            globalTextureHashes.Add(imgHash);
            if (seenImageHashes.TryGetValue(imgHash, out var firstIndex))
            {
                findings.Add(new WorldDiagnostic(
                    "GLB_DUPLICATE_IMAGE_DATA", WorldValidationSeverity.Warning, WorldValidationCategory.Warning,
                    $"Image {i} ('{images[i].Name}') has identical pixel bytes to image {firstIndex} ('{images[firstIndex].Name}').",
                    RelativeFile: source.RelativePath, RegionId: source.RegionId,
                    Field: "images", ObservedValue: imgHash,
                    Suggestion: "Run lossless optimization to deduplicate identical embedded images."));
            }
            else
            {
                seenImageHashes.Add(imgHash, i);
            }
        }

        // Track texture usage to flag unused textures
        var usedTextureIndices = new HashSet<int>();
        foreach (var mat in materials)
        {
            if (mat.BaseColorTextureIndex is int b) usedTextureIndices.Add(b);
            if (mat.NormalTextureIndex is int n) usedTextureIndices.Add(n);
            if (mat.MetallicRoughnessTextureIndex is int mr) usedTextureIndices.Add(mr);
            if (mat.OcclusionTextureIndex is int o) usedTextureIndices.Add(o);
            if (mat.EmissiveTextureIndex is int e) usedTextureIndices.Add(e);
            globalMaterialSignatures.Add($"{mat.Name}|{mat.Red:F3},{mat.Green:F3},{mat.Blue:F3},{mat.Metallic:F3},{mat.Roughness:F3}|{mat.AlphaMode}");
        }
        for (var t = 0; t < textures.Length; t++)
        {
            if (!usedTextureIndices.Contains(t))
            {
                findings.Add(new WorldDiagnostic(
                    "GLB_UNUSED_TEXTURE", WorldValidationSeverity.Warning, WorldValidationCategory.Warning,
                    $"Texture index {t} is not referenced by any material in region '{source.RegionId}'.",
                    RelativeFile: source.RelativePath, RegionId: source.RegionId, Field: "textures", ObservedValue: t.ToString(CultureInfo.InvariantCulture)));
            }
        }

        var decodedImageHashes = new string[decodedImages.Length];
        for (var i = 0; i < decodedImages.Length; i++)
            decodedImageHashes[i] = StaticModelAsset.ComputeImageHash(in decodedImages[i]);

        // Validate each unique mesh once (never duplicate shared mesh diagnostics per instance)
        var meshAssetWork = new PreparedAssetWork[meshes.Length];
        var meshLocalBounds = new (Vector3 Min, Vector3 Max)[meshes.Length];
        var uniqueVertices = 0;
        var uniqueTriangles = 0;
        var totalPrimitives = 0;
        var regionCpuBytes = 0L;
        var regionGpuBytes = 0L;
        var regionImages = new HashSet<string>(StringComparer.Ordinal);

        for (var m = 0; m < meshes.Length; m++)
        {
            var mesh = meshes[m];
            var verts = mesh.Vertices.Span;
            var idxs = mesh.Indices.Span;
            if (verts.Length == 0 || idxs.Length == 0)
            {
                findings.Add(new WorldDiagnostic(
                    "MESH_EMPTY", WorldValidationSeverity.Error, WorldValidationCategory.ContentIssue,
                    $"Mesh '{mesh.Name}' has no vertices or indices.",
                    RelativeFile: source.RelativePath, RegionId: source.RegionId, Field: "mesh"));
                meshLocalBounds[m] = (Vector3.Zero, Vector3.Zero);
                continue;
            }

            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            var zeroNormals = 0;
            for (var v = 0; v < verts.Length; v++)
            {
                var p = new Vector3(verts[v].X, verts[v].Y, verts[v].Z);
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
                if (verts[v].NX == 0f && verts[v].NY == 0f && verts[v].NZ == 0f)
                    zeroNormals++;
            }
            meshLocalBounds[m] = (min, max);

            if (zeroNormals == verts.Length)
            {
                findings.Add(new WorldDiagnostic(
                    "MESH_MISSING_NORMALS", WorldValidationSeverity.Warning, WorldValidationCategory.Warning,
                    $"Mesh '{mesh.Name}' has no authored vertex normals.",
                    RelativeFile: source.RelativePath, RegionId: source.RegionId, Field: "NORMAL",
                    Suggestion: "Export smooth or flat normals from the authoring tool."));
            }

            var degenerateTris = 0;
            for (var i = 0; i + 2 < idxs.Length; i += 3)
            {
                var p0 = new Vector3(verts[(int)idxs[i]].X, verts[(int)idxs[i]].Y, verts[(int)idxs[i]].Z);
                var p1 = new Vector3(verts[(int)idxs[i + 1]].X, verts[(int)idxs[i + 1]].Y, verts[(int)idxs[i + 1]].Z);
                var p2 = new Vector3(verts[(int)idxs[i + 2]].X, verts[(int)idxs[i + 2]].Y, verts[(int)idxs[i + 2]].Z);
                if (Vector3.Cross(p1 - p0, p2 - p0).LengthSquared() < 1e-12f)
                    degenerateTris++;
            }
            if (degenerateTris > 0)
            {
                findings.Add(new WorldDiagnostic(
                    "MESH_DEGENERATE_TRIANGLES", WorldValidationSeverity.Warning, WorldValidationCategory.Warning,
                    $"Mesh '{mesh.Name}' contains {degenerateTris} degenerate triangle(s).",
                    RelativeFile: source.RelativePath, RegionId: source.RegionId, Field: "indices",
                    ObservedValue: degenerateTris.ToString(CultureInfo.InvariantCulture)));
            }

            // Build self-contained StaticModelAsset for this unique mesh so shared assets deduplicate across regions!
            var assetWork = BuildStandaloneMeshAsset(mesh, materials, textures, decodedImages, decodedImageHashes, options);
            meshAssetWork[m] = assetWork;
            uniqueVertices += assetWork.VertexCount;
            uniqueTriangles += assetWork.TriangleCount;
            totalPrimitives += assetWork.PrimitiveCount;
            AddEstimates(assetWork, regionImages, ref regionCpuBytes, ref regionGpuBytes);
        }
        var regionMipBytes = options.GenerateMipmaps ? regionGpuBytes / 4 : 0;

        // Process all scene nodes
        var entities = new CookedRegionEntity[nodes.Length];
        var semanticIdsSeen = new HashSet<string>(StringComparer.Ordinal);
        var portals = new List<CookedWorldMarkerSummary>();
        var regionSharedHashes = new HashSet<string>(StringComparer.Ordinal);
        var assetsByHash = new Dictionary<string, PreparedAssetWork>(StringComparer.Ordinal);
        var regionMin = new Vector3(float.PositiveInfinity);
        var regionMax = new Vector3(float.NegativeInfinity);
        var meshInstanceCount = 0;
        var instancedVertices = 0;
        var instancedTriangles = 0;
        var colliderCount = 0;
        var spawnEntities = new List<(string Id, Vector3 Pos)>();
        var solidColliders = new List<(string Id, Vector3 Min, Vector3 Max, bool IsWalkable)>();

        for (var i = 0; i < nodes.Length; i++)
        {
            var node = nodes[i];
            var world = worldMatrices[i];
            var nodePath = BuildNodePath(nodes, i);

            node.TryGetExtraString(mapping.SemanticIdKey, out var semanticId);
            if (string.IsNullOrWhiteSpace(semanticId))
            {
                semanticId = null;
                if (options.RequireSemanticIds)
                {
                    findings.Add(new WorldDiagnostic(
                        "ENTITY_MISSING_SEMANTIC_ID", WorldValidationSeverity.Error, WorldValidationCategory.ContentIssue,
                        $"Node '{node.Name}' is missing required '{mapping.SemanticIdKey}' in extras.",
                        RelativeFile: source.RelativePath, RegionId: source.RegionId, NodeIndex: node.SourceNodeIndex, NodePath: nodePath));
                }
            }
            else if (!semanticIdsSeen.Add(semanticId))
            {
                findings.Add(new WorldDiagnostic(
                    "ENTITY_DUPLICATE_SEMANTIC_ID", WorldValidationSeverity.Error, WorldValidationCategory.ContentIssue,
                    $"Duplicate semanticId '{semanticId}' in region '{source.RegionId}'.",
                    RelativeFile: source.RelativePath, RegionId: source.RegionId, SemanticId: semanticId,
                    NodeIndex: node.SourceNodeIndex, NodePath: nodePath,
                    Suggestion: "Assign a unique semanticId to each entity in the region."));
            }

            var localKey = $"local:{source.RegionId}:{nodePath}#{i}";

            // Transform checks: decompose, zero scale, reflection, shear
            var hasShear = HasShearOrInvalidBasis(world, out var determinant);
            var localDecomposed = Matrix4x4.Decompose(node.LocalTransform, out var localScale, out var localRot, out var localPos);
            var worldDecomposed = Matrix4x4.Decompose(world, out var worldScale, out var worldRot, out var worldPos);

            if (!localDecomposed || !worldDecomposed || !IsFinite(worldPos) || !IsFinite(worldScale))
            {
                findings.Add(new WorldDiagnostic(
                    "TRANSFORM_INVALID", WorldValidationSeverity.Error, WorldValidationCategory.ContentIssue,
                    $"Node '{node.Name}' has a non-finite or undecomposable transform.",
                    RelativeFile: source.RelativePath, RegionId: source.RegionId, SemanticId: semanticId,
                    NodeIndex: node.SourceNodeIndex, NodePath: nodePath));
                localScale = Vector3.One; localRot = Quaternion.Identity; localPos = Vector3.Zero;
                worldScale = Vector3.One; worldRot = Quaternion.Identity; worldPos = world.Translation;
            }
            else
            {
                localRot = NormalizeOrIdentity(localRot);
                worldRot = NormalizeOrIdentity(worldRot);
            }

            if (MathF.Abs(worldScale.X) < 1e-6f || MathF.Abs(worldScale.Y) < 1e-6f || MathF.Abs(worldScale.Z) < 1e-6f)
            {
                findings.Add(new WorldDiagnostic(
                    "TRANSFORM_ZERO_SCALE", WorldValidationSeverity.Error, WorldValidationCategory.ContentIssue,
                    $"Node '{node.Name}' has zero or near-zero scale ({worldScale.X:G}, {worldScale.Y:G}, {worldScale.Z:G}).",
                    RelativeFile: source.RelativePath, RegionId: source.RegionId, SemanticId: semanticId,
                    NodeIndex: node.SourceNodeIndex, NodePath: nodePath));
            }
            else if (determinant < -1e-6f)
            {
                findings.Add(new WorldDiagnostic(
                    "TRANSFORM_REFLECTED_SCALE", WorldValidationSeverity.Warning, WorldValidationCategory.Warning,
                    $"Node '{node.Name}' has negative/reflected scale (det={determinant:F4}); winding orientation is mirrored.",
                    RelativeFile: source.RelativePath, RegionId: source.RegionId, SemanticId: semanticId,
                    NodeIndex: node.SourceNodeIndex, NodePath: nodePath));
            }

            node.TryGetExtraString(mapping.RoleKey, out var role);
            node.TryGetExtraString(mapping.InteractionKey, out var interaction);
            node.TryGetExtraString(mapping.TargetRegionKey, out var targetRegion);
            node.TryGetExtraString(mapping.TargetPortalKey, out var targetPortal);
            var isWalkable = node.TryGetExtraBoolean(mapping.WalkableKey, out var walkFlag) && walkFlag;
            var hasCollision = node.TryGetExtraBoolean(mapping.CollisionKey, out var colFlag) && colFlag;

            string? assetHash = null;
            string? meshName = null;
            string[] materialNames = [];
            CookedColliderBox? collider = null;
            var hasMeshCollider = false;
            var surfaceTag = 0u;
            var entityMin = worldPos;
            var entityMax = worldPos;

            if (node.MeshIndex is int meshIndex)
            {
                var mesh = meshes[meshIndex];
                meshName = mesh.Name;
                var work = meshAssetWork[meshIndex];
                if (work is not null)
                {
                    assetHash = work.AssetHash;
                    regionSharedHashes.Add(work.AssetHash);
                    assetsByHash.TryAdd(work.AssetHash, work);
                    meshInstanceCount++;
                    instancedVertices += work.VertexCount;
                    instancedTriangles += work.TriangleCount;
                }

                var matSet = new List<string>();
                foreach (var prim in mesh.Primitives.Span)
                {
                    if (prim.MaterialIndex < (uint)materials.Length)
                    {
                        var mn = materials[(int)prim.MaterialIndex].Name;
                        if (!matSet.Contains(mn, StringComparer.Ordinal))
                            matSet.Add(mn);
                    }
                }
                materialNames = [.. matSet];

                // Compute world AABB by transforming all 8 local box corners
                var (localMin, localMax) = meshLocalBounds[meshIndex];
                (entityMin, entityMax) = TransformBoxCorners(localMin, localMax, in world);
                regionMin = Vector3.Min(regionMin, entityMin);
                regionMax = Vector3.Max(regionMax, entityMax);

                if (hasCollision && !TryReadSurfaceTag(node, mapping.SurfaceTagKey, out surfaceTag))
                {
                    findings.Add(new WorldDiagnostic(
                        "COLLIDER_INVALID_SURFACE_TAG", WorldValidationSeverity.Error, WorldValidationCategory.ContentIssue,
                        $"Collider node '{node.Name}' needs '{mapping.SurfaceTagKey}' to be a whole number from 0 to {uint.MaxValue}.",
                        RelativeFile: source.RelativePath, RegionId: source.RegionId, SemanticId: semanticId,
                        NodeIndex: node.SourceNodeIndex, NodePath: nodePath, Field: mapping.SurfaceTagKey));
                }

                if (hasCollision)
                {
                    var wantsMesh = node.TryGetExtraBoolean(mapping.MeshColliderKey, out var meshFlag) && meshFlag;
                    if (hasShear)
                    {
                        findings.Add(new WorldDiagnostic(
                            "COLLIDER_SHEARED_TRANSFORM", WorldValidationSeverity.Error, WorldValidationCategory.ContentIssue,
                            $"Collider node '{node.Name}' has a sheared world transform and cannot form an exact {(wantsMesh ? "mesh" : "oriented box")} collider.",
                            RelativeFile: source.RelativePath, RegionId: source.RegionId, SemanticId: semanticId,
                            NodeIndex: node.SourceNodeIndex, NodePath: nodePath,
                            Suggestion: "Remove non-uniform parent scale under rotation or apply transforms before export."));
                    }
                    else if (wantsMesh)
                    {
                        if (!HasTriangleWithArea(meshes[meshIndex], worldScale))
                        {
                            findings.Add(new WorldDiagnostic(
                                "COLLIDER_DEGENERATE_MESH", WorldValidationSeverity.Error, WorldValidationCategory.ContentIssue,
                                $"Collider node '{node.Name}' has no mesh triangle with an area.",
                                RelativeFile: source.RelativePath, RegionId: source.RegionId, SemanticId: semanticId,
                                NodeIndex: node.SourceNodeIndex, NodePath: nodePath));
                        }
                        else
                        {
                            // Left out of the box heuristics below: the bounds of a loop or banked track are not solid.
                            hasMeshCollider = true;
                            colliderCount++;
                        }
                    }
                    else
                    {
                        var localCenter = (localMin + localMax) * 0.5f;
                        var localSize = localMax - localMin;
                        var worldSize = Vector3.Abs(worldScale) * localSize;
                        if (worldSize.X < 1e-4f || worldSize.Y < 1e-4f || worldSize.Z < 1e-4f)
                        {
                            findings.Add(new WorldDiagnostic(
                                "COLLIDER_DEGENERATE_BOX", WorldValidationSeverity.Error, WorldValidationCategory.ContentIssue,
                                $"Collider node '{node.Name}' has a degenerate box size.",
                                RelativeFile: source.RelativePath, RegionId: source.RegionId, SemanticId: semanticId,
                                NodeIndex: node.SourceNodeIndex, NodePath: nodePath));
                        }
                        else
                        {
                            var worldCenter = Vector3.Transform(localCenter, world);
                            collider = new CookedColliderBox(worldCenter, worldSize, SceneQuaternion.From(worldRot));
                            colliderCount++;
                            solidColliders.Add((semanticId ?? localKey, entityMin, entityMax, isWalkable));
                        }
                    }
                }
            }
            else
            {
                regionMin = Vector3.Min(regionMin, worldPos);
                regionMax = Vector3.Max(regionMax, worldPos);
            }

            if (string.Equals(role, mapping.SpawnRole, StringComparison.Ordinal))
                spawnEntities.Add((semanticId ?? localKey, worldPos));

            if (string.Equals(role, mapping.PortalRole, StringComparison.Ordinal) && semanticId is not null)
            {
                portals.Add(new CookedWorldMarkerSummary(semanticId, role!, worldPos, targetRegion, targetPortal));
            }

            var cookedExtras = ConvertExtras(node.Extras.Span);
            entities[i] = new CookedRegionEntity(
                semanticId,
                localKey,
                node.Name,
                node.ParentIndex,
                node.SourceNodeIndex,
                localPos,
                SceneQuaternion.From(localRot),
                localScale,
                worldPos,
                SceneQuaternion.From(worldRot),
                worldScale,
                entityMin,
                entityMax,
                assetHash,
                meshName,
                materialNames,
                collider,
                isWalkable,
                hasCollision,
                string.IsNullOrWhiteSpace(role) ? null : role,
                string.IsNullOrWhiteSpace(interaction) ? null : interaction,
                string.IsNullOrWhiteSpace(targetRegion) ? null : targetRegion,
                string.IsNullOrWhiteSpace(targetPortal) ? null : targetPortal,
                cookedExtras,
                hasMeshCollider,
                hasMeshCollider || collider is not null ? surfaceTag : 0u);
        }

        // Spatial check 1: spawn inside solid non-walkable obstacle
        foreach (var (spawnId, spawnPos) in spawnEntities)
        {
            var capsuleMin = spawnPos + new Vector3(-0.35f, 0.1f, -0.35f);
            var capsuleMax = spawnPos + new Vector3(0.35f, 1.75f, 0.35f);
            foreach (var (colId, colMin, colMax, isWalkable) in solidColliders)
            {
                if (isWalkable)
                    continue;
                if (BoxesOverlap(capsuleMin, capsuleMax, colMin, colMax, tolerance: 0.01f))
                {
                    findings.Add(new WorldDiagnostic(
                        "SPAWN_INSIDE_OBSTACLE", WorldValidationSeverity.Error, WorldValidationCategory.ContentIssue,
                        $"Spawn '{spawnId}' at ({spawnPos.X:F2}, {spawnPos.Y:F2}, {spawnPos.Z:F2}) overlaps solid obstacle '{colId}'.",
                        RelativeFile: source.RelativePath, RegionId: source.RegionId, SemanticId: spawnId,
                        ObservedValue: $"({spawnPos.X:F2}, {spawnPos.Y:F2}, {spawnPos.Z:F2})",
                        Suggestion: $"Move '{spawnId}' or '{colId}' out of intersection."));
                }
            }
        }

        // Spatial check 2: potential overlap / z-fighting between solid obstacles (advisory warning with exclusion list)
        var allowedOverlaps = new HashSet<string>(options.AllowedOverlapIds, StringComparer.Ordinal);
        for (var a = 0; a < solidColliders.Count; a++)
        {
            if (solidColliders[a].IsWalkable || allowedOverlaps.Contains(solidColliders[a].Id))
                continue;
            for (var b = a + 1; b < solidColliders.Count; b++)
            {
                if (solidColliders[b].IsWalkable || allowedOverlaps.Contains(solidColliders[b].Id))
                    continue;
                if (BoxesOverlap(solidColliders[a].Min, solidColliders[a].Max, solidColliders[b].Min, solidColliders[b].Max, options.OverlapToleranceMeters))
                {
                    findings.Add(new WorldDiagnostic(
                        "SPATIAL_COLLIDER_OVERLAP", WorldValidationSeverity.Warning, WorldValidationCategory.Warning,
                        $"Solid colliders '{solidColliders[a].Id}' and '{solidColliders[b].Id}' overlap beyond tolerance ({options.OverlapToleranceMeters:F3} m).",
                        RelativeFile: source.RelativePath, RegionId: source.RegionId, SemanticId: solidColliders[a].Id,
                        AppliedLimit: $"{options.OverlapToleranceMeters:F3} m",
                        Suggestion: "Adjust placement or add an intentional overlap exclusion."));
                }
            }
        }

        if (!IsFinite(regionMin))
        {
            regionMin = Vector3.Zero;
            regionMax = Vector3.Zero;
        }
        var finalMin = source.IndexBoundsMin ?? regionMin;
        var finalMax = source.IndexBoundsMax ?? regionMax;

        var cookedRegion = new CookedWorldRegion(
            CookedWorldRegion.CurrentVersion,
            source.RegionId,
            RegionHashPlaceholder,
            finalMin,
            finalMax,
            entities);

        var stats = new WorldRegionStats(
            source.RegionId,
            source.RelativePath,
            bytes.Length,
            entities.Length,
            meshInstanceCount,
            meshes.Length,
            uniqueVertices,
            uniqueTriangles,
            instancedVertices,
            instancedTriangles,
            totalPrimitives,
            materials.Length,
            textures.Length,
            colliderCount,
            finalMin,
            finalMax,
            regionCpuBytes,
            regionGpuBytes,
            regionMipBytes);

        return new AnalyzedRegion(
            source,
            bytes.Length,
            cookedRegion,
            stats,
            [.. portals],
            [.. regionSharedHashes.OrderBy(static h => h, StringComparer.Ordinal)],
            assetsByHash);
    }

    // An absent tag is zero; anything but a whole number in range is an authoring mistake.
    private static bool TryReadSurfaceTag(ImportedSceneNode node, string key, out uint surfaceTag)
    {
        surfaceTag = 0;
        foreach (var extra in node.Extras.Span)
        {
            if (!string.Equals(extra.Key, key, StringComparison.Ordinal))
                continue;
            if (extra.Kind != ImportedExtraValueKind.Number || extra.NumberValue is < 0 or > uint.MaxValue ||
                extra.NumberValue != Math.Floor(extra.NumberValue))
                return false;
            surfaceTag = (uint)extra.NumberValue;
        }
        return true;
    }

    private static bool HasTriangleWithArea(ImportedMesh mesh, Vector3 scale)
    {
        var vertices = mesh.Vertices.Span;
        var indices = mesh.Indices.Span;
        for (var i = 0; i + 2 < indices.Length; i += 3)
        {
            var a = vertices[(int)indices[i]];
            var b = vertices[(int)indices[i + 1]];
            var c = vertices[(int)indices[i + 2]];
            var origin = new Vector3(a.X, a.Y, a.Z) * scale;
            var cross = Vector3.Cross(new Vector3(b.X, b.Y, b.Z) * scale - origin, new Vector3(c.X, c.Y, c.Z) * scale - origin);
            if (cross.LengthSquared() > 1e-12f)
                return true;
        }
        return false;
    }

    /// <summary>Adds a model, and the images that no earlier model with the same <paramref name="images"/> set uses.</summary>
    private static void AddEstimates(PreparedAssetWork asset, HashSet<string> images, ref long cpuBytes, ref long gpuBytes)
    {
        cpuBytes += asset.EstimatedCpuBytes;
        gpuBytes += asset.EstimatedGpuBytes;
        foreach (var image in asset.Images)
        {
            if (images.Add(image.Hash))
                continue;
            cpuBytes -= image.CpuBytes;
            gpuBytes -= image.GpuBytes;
        }
    }

    private static PreparedAssetWork BuildStandaloneMeshAsset(
        ImportedMesh mesh,
        ReadOnlySpan<MeshMaterial> sceneMaterials,
        ReadOnlySpan<MeshTexture> sceneTextures,
        RgbaTextureImage[] sceneDecodedImages,
        string[] sceneImageHashes,
        WorldCookOptions options)
    {
        // Remap only materials/textures/images referenced by this mesh so identical meshes across regions get identical SHA-256 hashes!
        var localMaterials = new List<MeshMaterial>();
        var matRemap = new Dictionary<uint, uint>();
        var localTextures = new List<MeshTexture>();
        var texRemap = new Dictionary<int, int>();
        var localImages = new List<RgbaTextureImage>();
        var imgRemap = new Dictionary<int, int>();
        var localImageHashes = new List<string>();

        int RemapTexture(int? texIndex, ReadOnlySpan<MeshTexture> textures)
        {
            if (texIndex is not int t || (uint)t >= (uint)textures.Length)
                return -1;
            if (texRemap.TryGetValue(t, out var mapped))
                return mapped;
            var srcTex = textures[t];
            var imgIdx = srcTex.ImageIndex;
            if (!imgRemap.TryGetValue(imgIdx, out var mappedImg))
            {
                mappedImg = localImages.Count;
                imgRemap.Add(imgIdx, mappedImg);
                localImages.Add(sceneDecodedImages[imgIdx]);
                localImageHashes.Add(sceneImageHashes[imgIdx]);
            }
            mapped = localTextures.Count;
            texRemap.Add(t, mapped);
            localTextures.Add(srcTex with { ImageIndex = mappedImg });
            return mapped;
        }

        var srcPrims = mesh.Primitives.Span;
        var remappedPrims = new MeshPrimitive[srcPrims.Length];
        for (var p = 0; p < srcPrims.Length; p++)
        {
            var prim = srcPrims[p];
            if (!matRemap.TryGetValue(prim.MaterialIndex, out var localMatIdx))
            {
                var srcMat = prim.MaterialIndex < (uint)sceneMaterials.Length
                    ? sceneMaterials[(int)prim.MaterialIndex]
                    : MeshMaterial.PreviewDefault;
                var remappedMat = srcMat with
                {
                    BaseColorTextureIndex = RemapTexture(srcMat.BaseColorTextureIndex, sceneTextures) is >= 0 and var b ? b : null,
                    NormalTextureIndex = RemapTexture(srcMat.NormalTextureIndex, sceneTextures) is >= 0 and var n ? n : null,
                    MetallicRoughnessTextureIndex = RemapTexture(srcMat.MetallicRoughnessTextureIndex, sceneTextures) is >= 0 and var mr ? mr : null,
                    OcclusionTextureIndex = RemapTexture(srcMat.OcclusionTextureIndex, sceneTextures) is >= 0 and var o ? o : null,
                    EmissiveTextureIndex = RemapTexture(srcMat.EmissiveTextureIndex, sceneTextures) is >= 0 and var e ? e : null
                };
                localMatIdx = (uint)localMaterials.Count;
                localMaterials.Add(remappedMat);
                matRemap.Add(prim.MaterialIndex, localMatIdx);
            }
            remappedPrims[p] = prim with { MaterialIndex = localMatIdx };
        }

        var meshData = MeshData.CreateFromOwnedArrays(
            mesh.Name,
            mesh.Vertices.ToArray(),
            mesh.Indices.ToArray(),
            remappedPrims,
            [.. localMaterials]);

        var staticModel = new StaticModelAsset(meshData, [.. localImages], [.. localTextures]);
        var recipe = $"smasset-v{StaticModelAsset.CookedVersion}{StaticModelAsset.CookedLayoutTag}|c={options.CompressTextures}|m={options.GenerateMipmaps}|t=shared|{DescribeLods(options)}";
        var assetHash = staticModel.ComputeCookedContentHash(recipe, CollectionsMarshal.AsSpan(localImageHashes));
        var relPath = $"assets/{assetHash}{StaticModelAsset.CookedExtension}";

        var vertBytes = (long)mesh.Vertices.Length * VertexStrideBytes;
        var idxBytes = (long)mesh.Indices.Length * sizeof(uint);
        var images = new (string Hash, long CpuBytes, long GpuBytes)[localImages.Count];
        for (var i = 0; i < images.Length; i++)
        {
            var bytes = (long)localImages[i].Pixels.Length;
            images[i] = (localImageHashes[i], bytes, options.GenerateMipmaps ? (long)(bytes * 1.3333) : bytes);
        }

        var estCpu = vertBytes + idxBytes + images.Sum(static i => i.CpuBytes);
        var estGpu = vertBytes + idxBytes + images.Sum(static i => i.GpuBytes);

        return new PreparedAssetWork(
            assetHash,
            relPath,
            mesh.Name,
            staticModel,
            mesh.Vertices.Length,
            mesh.Indices.Length / 3,
            remappedPrims.Length,
            localMaterials.Count,
            localTextures.Count,
            estCpu,
            estGpu,
            images);
    }

    private static bool ValidateGlbContainer(
        byte[] bytes,
        string relativeFile,
        string? regionId,
        WorldCookOptions options,
        List<WorldDiagnostic> findings)
    {
        if (bytes.Length < 20)
        {
            findings.Add(new WorldDiagnostic(
                "GLB_TRUNCATED_HEADER", WorldValidationSeverity.Error, WorldValidationCategory.InputFailure,
                $"GLB file is truncated ({bytes.Length} bytes, minimum 20).",
                RelativeFile: relativeFile, RegionId: regionId, ObservedValue: bytes.Length.ToString(CultureInfo.InvariantCulture), AppliedLimit: "20 bytes"));
            return false;
        }

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        var version = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4));
        var declaredLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8));
        if (magic != GlbMagic || version != 2)
        {
            findings.Add(new WorldDiagnostic(
                "GLB_INVALID_HEADER", WorldValidationSeverity.Error, WorldValidationCategory.InputFailure,
                "File does not have a valid glTF 2.0 binary header.",
                RelativeFile: relativeFile, RegionId: regionId));
            return false;
        }
        if (declaredLength != (uint)bytes.Length)
        {
            findings.Add(new WorldDiagnostic(
                "GLB_LENGTH_MISMATCH", WorldValidationSeverity.Error, WorldValidationCategory.InputFailure,
                $"GLB declared length ({declaredLength}) does not match actual file length ({bytes.Length}).",
                RelativeFile: relativeFile, RegionId: regionId,
                ObservedValue: bytes.Length.ToString(CultureInfo.InvariantCulture),
                AppliedLimit: declaredLength.ToString(CultureInfo.InvariantCulture)));
            return false;
        }

        // Inspect JSON chunk for unsupported features, external URIs, orphan nodes, and broken references before full decode
        var chunkLen = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12));
        var chunkType = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16));
        if (chunkType != JsonChunk || chunkLen > (uint)(bytes.Length - 20) || (chunkLen & 3) != 0)
        {
            findings.Add(new WorldDiagnostic(
                "GLB_INVALID_JSON_CHUNK", WorldValidationSeverity.Error, WorldValidationCategory.InputFailure,
                "GLB first chunk is invalid, misaligned, or truncated.",
                RelativeFile: relativeFile, RegionId: regionId));
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(bytes.AsMemory(20, checked((int)chunkLen)));
            var root = doc.RootElement;

            // Detect external buffer or image URIs
            if (root.TryGetProperty("buffers", out var buffers) && buffers.ValueKind == JsonValueKind.Array)
            {
                foreach (var buf in buffers.EnumerateArray())
                {
                    if (buf.TryGetProperty("uri", out var uriProp) && uriProp.ValueKind == JsonValueKind.String)
                    {
                        var uri = uriProp.GetString() ?? string.Empty;
                        if (!options.AllowExternalReferences || uri.Contains("://", StringComparison.Ordinal) || Path.IsPathRooted(uri) || uri.Contains("..", StringComparison.Ordinal))
                        {
                            findings.Add(new WorldDiagnostic(
                                "GLB_EXTERNAL_URI_REJECTED", WorldValidationSeverity.Error, WorldValidationCategory.UnsupportedFeature,
                                $"External buffer URI '{uri}' is not allowed; use self-contained GLB.",
                                RelativeFile: relativeFile, RegionId: regionId, Field: "buffers.uri", ObservedValue: uri));
                            return false;
                        }
                    }
                }
            }

            if (root.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array)
            {
                foreach (var img in images.EnumerateArray())
                {
                    if (img.TryGetProperty("uri", out var uriProp) && uriProp.ValueKind == JsonValueKind.String)
                    {
                        var uri = uriProp.GetString() ?? string.Empty;
                        if (!options.AllowExternalReferences || uri.Contains("://", StringComparison.Ordinal) || Path.IsPathRooted(uri) || uri.Contains("..", StringComparison.Ordinal))
                        {
                            findings.Add(new WorldDiagnostic(
                                "GLB_EXTERNAL_IMAGE_URI_REJECTED", WorldValidationSeverity.Error, WorldValidationCategory.UnsupportedFeature,
                                $"External image URI '{uri}' is not allowed; embed textures inside the GLB.",
                                RelativeFile: relativeFile, RegionId: regionId, Field: "images.uri", ObservedValue: uri));
                            return false;
                        }
                    }
                }
            }

            // Report unsupported or advisory glTF features clearly (never silently claim support)
            if (root.TryGetProperty("cameras", out var cameras) && cameras.ValueKind == JsonValueKind.Array && cameras.GetArrayLength() > 0)
            {
                findings.Add(new WorldDiagnostic(
                    "GLB_UNSUPPORTED_CAMERAS", WorldValidationSeverity.Warning, WorldValidationCategory.UnsupportedFeature,
                    $"GLB contains {cameras.GetArrayLength()} glTF camera(s); static world cooking does not bind glTF cameras.",
                    RelativeFile: relativeFile, RegionId: regionId, Field: "cameras"));
            }
            if (root.TryGetProperty("extensions", out var exts) && exts.ValueKind == JsonValueKind.Object &&
                exts.TryGetProperty("KHR_lights_punctual", out _))
            {
                findings.Add(new WorldDiagnostic(
                    "GLB_UNSUPPORTED_LIGHTS", WorldValidationSeverity.Warning, WorldValidationCategory.UnsupportedFeature,
                    "GLB declares KHR_lights_punctual; static world cooking does not import punctual glTF lights.",
                    RelativeFile: relativeFile, RegionId: regionId, Field: "extensions.KHR_lights_punctual"));
            }

            // Detect orphan nodes not reachable from the selected scene
            if (root.TryGetProperty("nodes", out var nodesEl) && nodesEl.ValueKind == JsonValueKind.Array &&
                root.TryGetProperty("scenes", out var scenesEl) && scenesEl.ValueKind == JsonValueKind.Array &&
                scenesEl.GetArrayLength() > 0)
            {
                var sceneIdx = root.TryGetProperty("scene", out var sEl) && sEl.TryGetInt32(out var si) ? si : 0;
                if ((uint)sceneIdx < (uint)scenesEl.GetArrayLength())
                {
                    var reachable = new HashSet<int>();
                    var stack = new Stack<int>();
                    if (scenesEl[sceneIdx].TryGetProperty("nodes", out var rootNodes) && rootNodes.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var rn in rootNodes.EnumerateArray())
                            if (rn.TryGetInt32(out var rni)) stack.Push(rni);
                    }
                    var totalNodes = nodesEl.GetArrayLength();
                    while (stack.Count > 0)
                    {
                        var curr = stack.Pop();
                        if ((uint)curr >= (uint)totalNodes || !reachable.Add(curr)) continue;
                        if (nodesEl[curr].TryGetProperty("children", out var ch) && ch.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var c in ch.EnumerateArray())
                                if (c.TryGetInt32(out var ci)) stack.Push(ci);
                        }
                    }
                    var orphanCount = totalNodes - reachable.Count;
                    if (orphanCount > 0)
                    {
                        findings.Add(new WorldDiagnostic(
                            "GLB_ORPHAN_NODES", WorldValidationSeverity.Warning, WorldValidationCategory.Warning,
                            $"GLB contains {orphanCount} orphan node(s) outside the selected scene.",
                            RelativeFile: relativeFile, RegionId: regionId, Field: "nodes",
                            ObservedValue: orphanCount.ToString(CultureInfo.InvariantCulture)));
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            findings.Add(new WorldDiagnostic(
                "GLB_MALFORMED_JSON", WorldValidationSeverity.Error, WorldValidationCategory.InputFailure,
                $"GLB JSON chunk is malformed: {ex.Message}",
                RelativeFile: relativeFile, RegionId: regionId));
            return false;
        }

        return true;
    }

    private static WorldValidationReport BuildReport(
        string worldId,
        WorldCookOptions options,
        WorldRegionStats[] regions,
        List<WorldDiagnostic> findings,
        long totalSourceBytes,
        int uniqueSharedMeshes,
        int uniqueSharedVertices,
        int uniqueSharedTriangles,
        int uniqueMaterials,
        int uniqueTextures,
        long globalCpuBytes,
        long globalGpuBytes,
        long deduplicatedBytes)
    {
        // Deterministic ordering of findings
        findings.Sort(static (a, b) =>
        {
            var cmp = b.Severity.CompareTo(a.Severity);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(a.RegionId, b.RegionId);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(a.Code, b.Code);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(a.SemanticId, b.SemanticId);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(a.Message, b.Message);
        });

        var errors = findings.Count(static f => f.Severity == WorldValidationSeverity.Error);
        var warnings = findings.Count(static f => f.Severity == WorldValidationSeverity.Warning);
        var infos = findings.Count(static f => f.Severity == WorldValidationSeverity.Info);
        var maxFindings = Math.Max(1, options.MaxFindings);
        var truncated = findings.Count > maxFindings;
        var outputFindings = truncated ? findings.Take(maxFindings).ToArray() : [.. findings];

        var globalStats = new WorldGlobalStats(
            regions.Length,
            totalSourceBytes,
            regions.Sum(static r => r.EntityCount),
            regions.Sum(static r => r.MeshInstanceCount),
            uniqueSharedMeshes,
            uniqueSharedVertices,
            uniqueSharedTriangles,
            regions.Sum(static r => r.InstancedVertexCount),
            regions.Sum(static r => r.InstancedTriangleCount),
            uniqueMaterials,
            uniqueTextures,
            regions.Sum(static r => r.ColliderCount),
            globalCpuBytes,
            globalGpuBytes,
            options.GenerateMipmaps ? globalGpuBytes / 4 : 0,
            deduplicatedBytes,
            EstimationFormulaDoc);

        var status = errors > 0 ? "Failed" : warnings > 0 ? "PassedWithWarnings" : "Passed";
        return new WorldValidationReport(
            WorldValidationReport.CurrentVersion,
            status,
            worldId,
            errors > 0,
            errors,
            warnings,
            infos,
            findings.Count,
            truncated,
            maxFindings,
            globalStats,
            regions,
            outputFindings);
    }

    private static bool TryResolveAuthorizedRegionFile(string rootDir, string relativeFile, out string fullPath, out string reason)
    {
        fullPath = string.Empty;
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(relativeFile) || relativeFile.Contains("://", StringComparison.Ordinal) ||
            Path.IsPathRooted(relativeFile) || relativeFile.Contains(':'))
        {
            reason = "Path must be a local relative path inside the world root.";
            return false;
        }

        var normalized = relativeFile.Replace('\\', '/');
        foreach (var part in normalized.Split('/'))
        {
            if (part is "" or "." or "..")
            {
                reason = "Path traversal segments are not allowed.";
                return false;
            }
        }

        var candidate = Path.GetFullPath(Path.Combine(rootDir, relativeFile.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSep = rootDir.EndsWith(Path.DirectorySeparatorChar) ? rootDir : rootDir + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!candidate.StartsWith(rootWithSep, comparison))
        {
            reason = "Resolved path escapes the world root directory.";
            return false;
        }

        fullPath = candidate;
        return true;
    }

    private static (Vector3 Min, Vector3 Max) TransformBoxCorners(Vector3 localMin, Vector3 localMax, in Matrix4x4 world)
    {
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        for (var cx = 0; cx < 2; cx++)
        {
            var x = cx == 0 ? localMin.X : localMax.X;
            for (var cy = 0; cy < 2; cy++)
            {
                var y = cy == 0 ? localMin.Y : localMax.Y;
                for (var cz = 0; cz < 2; cz++)
                {
                    var z = cz == 0 ? localMin.Z : localMax.Z;
                    var w = Vector3.Transform(new Vector3(x, y, z), world);
                    min = Vector3.Min(min, w);
                    max = Vector3.Max(max, w);
                }
            }
        }
        return (min, max);
    }

    private static bool HasShearOrInvalidBasis(in Matrix4x4 m, out float determinant)
    {
        var bx = new Vector3(m.M11, m.M12, m.M13);
        var by = new Vector3(m.M21, m.M22, m.M23);
        var bz = new Vector3(m.M31, m.M32, m.M33);
        determinant = Vector3.Dot(bx, Vector3.Cross(by, bz));
        var lx = bx.Length();
        var ly = by.Length();
        var lz = bz.Length();
        if (lx < 1e-6f || ly < 1e-6f || lz < 1e-6f)
            return true;
        var ux = bx / lx;
        var uy = by / ly;
        var uz = bz / lz;
        return MathF.Abs(Vector3.Dot(ux, uy)) > 1e-3f ||
               MathF.Abs(Vector3.Dot(uy, uz)) > 1e-3f ||
               MathF.Abs(Vector3.Dot(uz, ux)) > 1e-3f;
    }

    private static bool BoxesOverlap(Vector3 minA, Vector3 maxA, Vector3 minB, Vector3 maxB, float tolerance)
    {
        var ox = MathF.Min(maxA.X, maxB.X) - MathF.Max(minA.X, minB.X);
        var oy = MathF.Min(maxA.Y, maxB.Y) - MathF.Max(minA.Y, minB.Y);
        var oz = MathF.Min(maxA.Z, maxB.Z) - MathF.Max(minA.Z, minB.Z);
        return ox > tolerance && oy > tolerance && oz > tolerance;
    }

    private static string BuildNodePath(ReadOnlySpan<ImportedSceneNode> nodes, int index)
    {
        var parts = new Stack<string>();
        var cursor = index;
        var guard = 0;
        while (cursor >= 0 && guard++ < 1024)
        {
            parts.Push(nodes[cursor].Name);
            cursor = nodes[cursor].ParentIndex ?? -1;
        }
        return string.Join('/', parts);
    }

    private static CookedExtraProperty[] ConvertExtras(ReadOnlySpan<ImportedExtraProperty> extras)
    {
        if (extras.IsEmpty)
            return [];
        var result = new CookedExtraProperty[extras.Length];
        for (var i = 0; i < extras.Length; i++)
        {
            var e = extras[i];
            result[i] = e.Kind switch
            {
                ImportedExtraValueKind.String => new CookedExtraProperty(e.Key, "string", StringValue: e.StringValue),
                ImportedExtraValueKind.Number => new CookedExtraProperty(e.Key, "number", NumberValue: e.NumberValue),
                ImportedExtraValueKind.Boolean => new CookedExtraProperty(e.Key, "boolean", BooleanValue: e.BooleanValue),
                ImportedExtraValueKind.Vector3 => new CookedExtraProperty(e.Key, "vector3", Vector3Value: e.Vector3Value),
                _ => new CookedExtraProperty(e.Key, "null")
            };
        }
        return result;
    }

    private static string ComputeOptionsHash(WorldCookOptions options)
    {
        var m = options.MappingProfile;
        var raw = $"v{CookedWorldIndex.CurrentVersion}|smasset-v{StaticModelAsset.CookedVersion}{StaticModelAsset.CookedLayoutTag}|" +
                  $"compress={options.CompressTextures}|mips={options.GenerateMipmaps}|reqId={options.RequireSemanticIds}|" +
                  $"map={m.SemanticIdKey},{m.RoleKey},{m.InteractionKey},{m.WalkableKey},{m.CollisionKey}{DescribeLods(options)}";
        return ComputeSha256Hex16(raw);
    }

    // Empty without levels, so that cooks from before the option keep their hashes.
    private static string DescribeLods(WorldCookOptions options) => options.LodTriangleRatios.Length == 0
        ? string.Empty
        : $"|lods={string.Join(',', options.LodTriangleRatios.Select(static ratio => ratio.ToString("R", CultureInfo.InvariantCulture)))}|";

    private static string ComputeSha256Hex16(string text) => ComputeSha256Hex16(Encoding.UTF8.GetBytes(text));

    private static string ComputeSha256Hex16(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return Convert.ToHexString(hash[..8]).ToLowerInvariant();
    }

    /// <summary>SHA-256 of a file's bytes, as recorded in <see cref="CookedSharedAssetEntry.ContentSha256"/>.</summary>
    internal static async Task<string> ComputeFileSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string SanitizeFileToken(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        return sb.ToString();
    }

    private static Quaternion NormalizeOrIdentity(Quaternion q) =>
        q.LengthSquared() < 1e-12f ? Quaternion.Identity : Quaternion.Normalize(q);

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
