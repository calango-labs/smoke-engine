using Smoke.Assets;
using Smoke.Assets.Authoring.World;
using Smoke.Assets.Gltf;
using Smoke.Assets.World;
using System.Globalization;
using System.Numerics;

namespace Smoke.Cli.World.Validation;

internal sealed record ValidationMeshGeometry(Vector3[] WorldVertices, int[] Indices);

internal sealed record ValidationEntity(
    string EffectiveId,
    string? SemanticId,
    string LocalKey,
    string Name,
    string RegionId,
    string RelativeFile,
    Vector3 WorldPosition,
    Quaternion WorldRotation,
    Vector3 WorldScale,
    Vector3 WorldBoundsMin,
    Vector3 WorldBoundsMax,
    bool HasMesh,
    string? MeshName,
    bool HasCollision,
    bool IsWalkable,
    CookedColliderBox? Collider,
    string? Role,
    string? Interaction,
    string? TargetRegion,
    string? TargetPortal,
    ValidationMeshGeometry? MeshGeometry,
    bool HasMeshCollider = false,
    uint SurfaceTag = 0);

internal sealed record ValidationRegion(
    string RegionId,
    string RelativeFile,
    Vector3 BoundsMin,
    Vector3 BoundsMax,
    ValidationEntity[] Entities);

internal sealed record LoadedValidationWorld(
    string WorldId,
    string InputName,
    string InputFormat,
    ValidationRegion[] Regions);

/// <summary>
/// Loads GLB, multi-region GLB index, and cooked <c>.smworld.json</c> worlds for validation.
/// Reuses <see cref="GlbWorldPipeline.InspectAndValidate"/> for GLB structural checks and avoids
/// decoding textures or loading graphics payloads when only geometry and metadata are needed.
/// </summary>
internal static class WorldValidationLoader
{
    public static string DetectInputFormat(string inputPath)
    {
        if (inputPath.EndsWith(".smworld.json", StringComparison.OrdinalIgnoreCase))
            return "cooked";
        if (inputPath.EndsWith(".glb", StringComparison.OrdinalIgnoreCase))
            return "glb";
        throw new ArgumentException($"Unsupported world input format '{Path.GetFileName(inputPath)}'. Expected .glb or .smworld.json.");
    }

    public static (WorldValidationDiagnosticItem[] Diagnostics, string WorldId, string InputFormat, int ChecksExecuted) RunStructuralValidation(
        string fullInputPath,
        WorldValidationRunOptions options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var format = DetectInputFormat(fullInputPath);
        if (format == "cooked")
            return ValidateCookedStructure(fullInputPath, options, cancellationToken);

        return ValidateGlbStructure(fullInputPath, options, cancellationToken);
    }

    /// <summary>
    /// Loads lightweight world geometry and metadata for spatial, physics, and navigation checks.
    /// Does not decode PNG textures; extracts triangle soup only when <paramref name="includeMeshTriangles"/> is true.
    /// </summary>
    public static LoadedValidationWorld LoadForValidation(
        string fullInputPath,
        WorldValidationRunOptions options,
        bool includeMeshTriangles,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var format = DetectInputFormat(fullInputPath);
        return format == "cooked"
            ? LoadCookedWorld(fullInputPath, includeMeshTriangles, cancellationToken)
            : LoadGlbWorldLightweight(fullInputPath, options.Config.MappingProfile, includeMeshTriangles, cancellationToken);
    }

    private static (WorldValidationDiagnosticItem[] Diagnostics, string WorldId, string InputFormat, int ChecksExecuted) ValidateGlbStructure(
        string fullInputPath,
        WorldValidationRunOptions options,
        CancellationToken cancellationToken)
    {
        var mapping = options.Config.MappingProfile;
        var cookOptions = new WorldCookOptions
        {
            RequireSemanticIds = options.RequireSemanticIdsOverride || options.Config.Structure.RequireSemanticIds,
            AllowExternalReferences = options.Config.Structure.AllowExternalReferences,
            MaxFindings = int.MaxValue,
            MappingProfile = mapping
        };

        var report = GlbWorldPipeline.InspectAndValidate(fullInputPath, cookOptions, cancellationToken);
        var diagnostics = new List<WorldValidationDiagnosticItem>(report.Findings.Length);

        foreach (var finding in report.Findings)
        {
            // Keep authoring-internal spatial heuristics out of structural validation if the caller explicitly disabled spatial/physics,
            // while preserving all GLB container, reference, duplicate, transform, geometry, and portal diagnostics.
            if (finding.Code is "SPAWN_INSIDE_OBSTACLE" or "SPATIAL_COLLIDER_OVERLAP")
                continue;

            var queryData = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(finding.Field)) queryData["field"] = finding.Field;
            if (!string.IsNullOrWhiteSpace(finding.ObservedValue)) queryData["observedValue"] = finding.ObservedValue;
            if (!string.IsNullOrWhiteSpace(finding.AppliedLimit)) queryData["appliedLimit"] = finding.AppliedLimit;
            if (!string.IsNullOrWhiteSpace(finding.NodePath)) queryData["nodePath"] = finding.NodePath;
            if (finding.NodeIndex is int ni) queryData["nodeIndex"] = ni.ToString(CultureInfo.InvariantCulture);

            diagnostics.Add(new WorldValidationDiagnosticItem(
                Code: finding.Code,
                Severity: MapSeverity(finding.Severity),
                Group: "structure",
                Message: finding.Message,
                ElementId: finding.SemanticId ?? finding.NodePath,
                RegionId: finding.RegionId,
                RelativeFile: finding.RelativeFile,
                QueryData: queryData.Count > 0 ? queryData : null));
        }

        // Additional structural bounds checks on parsed regions
        var checks = 1 + report.Regions.Length;
        var maxExtent = options.Config.Structure.MaxWorldExtentMeters;
        foreach (var region in report.Regions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateBounds(
                region.BoundsMin,
                region.BoundsMax,
                region.RegionId,
                region.RegionId,
                region.RelativeFile,
                maxExtent,
                diagnostics);
        }

        var inputFormat = report.Regions.Length > 1 ? "glb-index" : "glb";
        return ([.. diagnostics], report.WorldId, inputFormat, checks);
    }

    private static (WorldValidationDiagnosticItem[] Diagnostics, string WorldId, string InputFormat, int ChecksExecuted) ValidateCookedStructure(
        string fullInputPath,
        WorldValidationRunOptions options,
        CancellationToken cancellationToken)
    {
        var diagnostics = new List<WorldValidationDiagnosticItem>();
        var worldDir = Path.GetDirectoryName(fullInputPath)!;
        var relIndex = Path.GetFileName(fullInputPath);
        var checks = 1;

        CookedWorldIndex index;
        try
        {
            index = CookedWorldIndex.Load(fullInputPath);
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or IOException)
        {
            diagnostics.Add(new WorldValidationDiagnosticItem(
                Code: "COOKED_INDEX_INVALID",
                Severity: "error",
                Group: "structure",
                Message: $"Failed to load cooked world index '{relIndex}': {ex.Message}",
                RelativeFile: relIndex));
            return ([.. diagnostics], Path.GetFileNameWithoutExtension(fullInputPath), "cooked", checks);
        }

        var checkManifest = options.Config.Structure.CheckManifestConsistency;
        var requireIds = options.RequireSemanticIdsOverride || options.Config.Structure.RequireSemanticIds;
        var maxExtent = options.Config.Structure.MaxWorldExtentMeters;

        var knownRegionIds = new HashSet<string>(index.Regions.Select(static r => r.RegionId), StringComparer.Ordinal);
        var knownSharedAssetHashes = new HashSet<string>(index.SharedAssets.Select(static a => a.AssetHash), StringComparer.Ordinal);

        if (checkManifest)
        {
            var textureHashes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var asset in index.SharedAssets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                checks++;
                var assetPath = index.ResolveSafePath(worldDir, asset.AssetRelativePath);
                if (!File.Exists(assetPath))
                {
                    diagnostics.Add(new WorldValidationDiagnosticItem(
                        Code: "COOKED_SHARED_ASSET_MISSING",
                        Severity: "error",
                        Group: "structure",
                        Message: $"Shared cooked asset '{asset.AssetRelativePath}' (hash '{asset.AssetHash}') does not exist.",
                        ElementId: asset.AssetHash,
                        RelativeFile: asset.AssetRelativePath));
                }
                foreach (var texture in asset.TextureHashes ?? [])
                {
                    var texturePath = CookedSharedAssetEntry.GetTextureRelativePath(texture);
                    if (!textureHashes.Add(texture) || File.Exists(index.ResolveSafePath(worldDir, texturePath)))
                        continue;
                    diagnostics.Add(new WorldValidationDiagnosticItem(
                        Code: "COOKED_TEXTURE_MISSING",
                        Severity: "error",
                        Group: "structure",
                        Message: $"Cooked texture '{texturePath}' does not exist.",
                        ElementId: asset.AssetHash,
                        RelativeFile: texturePath));
                }
            }
        }

        var allPortals = new Dictionary<string, (string RegionId, string RelativeFile, string? TargetRegion, string? TargetPortal)>(StringComparer.Ordinal);

        foreach (var regionEntry in index.Regions.OrderBy(static r => r.RegionId, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            checks++;

            ValidateBounds(
                regionEntry.BoundsMin,
                regionEntry.BoundsMax,
                regionEntry.RegionId,
                regionEntry.RegionId,
                regionEntry.PayloadRelativePath,
                maxExtent,
                diagnostics);

            foreach (var hash in regionEntry.SharedAssetHashes)
            {
                if (!knownSharedAssetHashes.Contains(hash))
                {
                    diagnostics.Add(new WorldValidationDiagnosticItem(
                        Code: "COOKED_UNRESOLVED_SHARED_ASSET",
                        Severity: "error",
                        Group: "structure",
                        Message: $"Region '{regionEntry.RegionId}' references missing shared asset hash '{hash}'.",
                        ElementId: hash,
                        RegionId: regionEntry.RegionId,
                        RelativeFile: regionEntry.PayloadRelativePath));
                }
            }

            string payloadPath;
            try
            {
                payloadPath = index.ResolveSafePath(worldDir, regionEntry.PayloadRelativePath);
            }
            catch (InvalidDataException ex)
            {
                diagnostics.Add(new WorldValidationDiagnosticItem(
                    Code: "COOKED_UNSAFE_REGION_PATH",
                    Severity: "error",
                    Group: "structure",
                    Message: ex.Message,
                    RegionId: regionEntry.RegionId,
                    RelativeFile: regionEntry.PayloadRelativePath));
                continue;
            }

            if (!File.Exists(payloadPath))
            {
                diagnostics.Add(new WorldValidationDiagnosticItem(
                    Code: "COOKED_REGION_FILE_MISSING",
                    Severity: "error",
                    Group: "structure",
                    Message: $"Cooked region payload '{regionEntry.PayloadRelativePath}' does not exist.",
                    RegionId: regionEntry.RegionId,
                    RelativeFile: regionEntry.PayloadRelativePath));
                continue;
            }

            CookedWorldRegion region;
            try
            {
                region = CookedWorldRegion.Load(payloadPath);
            }
            catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or IOException)
            {
                diagnostics.Add(new WorldValidationDiagnosticItem(
                    Code: "COOKED_REGION_INVALID",
                    Severity: "error",
                    Group: "structure",
                    Message: $"Failed to load cooked region '{regionEntry.RegionId}': {ex.Message}",
                    RegionId: regionEntry.RegionId,
                    RelativeFile: regionEntry.PayloadRelativePath));
                continue;
            }

            if (checkManifest)
            {
                if (!string.Equals(region.RegionId, regionEntry.RegionId, StringComparison.Ordinal))
                {
                    diagnostics.Add(new WorldValidationDiagnosticItem(
                        Code: "COOKED_REGION_ID_MISMATCH",
                        Severity: "error",
                        Group: "structure",
                        Message: $"Index lists regionId '{regionEntry.RegionId}', but payload declares '{region.RegionId}'.",
                        RegionId: regionEntry.RegionId,
                        RelativeFile: regionEntry.PayloadRelativePath));
                }

                if (!string.Equals(region.RegionHash, regionEntry.RegionHash, StringComparison.Ordinal))
                {
                    diagnostics.Add(new WorldValidationDiagnosticItem(
                        Code: "COOKED_REGION_HASH_MISMATCH",
                        Severity: "error",
                        Group: "structure",
                        Message: $"Index regionHash '{regionEntry.RegionHash}' does not match payload regionHash '{region.RegionHash}'.",
                        RegionId: regionEntry.RegionId,
                        RelativeFile: regionEntry.PayloadRelativePath));
                }
            }

            var seenSemanticIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entity in region.Entities)
            {
                if (string.IsNullOrWhiteSpace(entity.SemanticId))
                {
                    if (requireIds)
                    {
                        diagnostics.Add(new WorldValidationDiagnosticItem(
                            Code: "ENTITY_MISSING_SEMANTIC_ID",
                            Severity: "error",
                            Group: "structure",
                            Message: $"Entity '{entity.Name}' in region '{region.RegionId}' is missing a required semanticId.",
                            ElementId: entity.LocalKey,
                            RegionId: region.RegionId,
                            RelativeFile: regionEntry.PayloadRelativePath));
                    }
                }
                else if (!seenSemanticIds.Add(entity.SemanticId))
                {
                    diagnostics.Add(new WorldValidationDiagnosticItem(
                        Code: "ENTITY_DUPLICATE_SEMANTIC_ID",
                        Severity: "error",
                        Group: "structure",
                        Message: $"Duplicate semanticId '{entity.SemanticId}' in region '{region.RegionId}'.",
                        ElementId: entity.SemanticId,
                        RegionId: region.RegionId,
                        RelativeFile: regionEntry.PayloadRelativePath));
                }

                if (!IsFinite(entity.WorldPosition) || !IsFinite(entity.WorldScale) || !IsFinite(entity.WorldRotation.Value))
                {
                    diagnostics.Add(new WorldValidationDiagnosticItem(
                        Code: "TRANSFORM_INVALID",
                        Severity: "error",
                        Group: "structure",
                        Message: $"Entity '{entity.EffectiveId}' has non-finite transform components.",
                        ElementId: entity.EffectiveId,
                        RegionId: region.RegionId,
                        RelativeFile: regionEntry.PayloadRelativePath));
                }
                else if (MathF.Abs(entity.WorldScale.X) < 1e-6f || MathF.Abs(entity.WorldScale.Y) < 1e-6f || MathF.Abs(entity.WorldScale.Z) < 1e-6f)
                {
                    diagnostics.Add(new WorldValidationDiagnosticItem(
                        Code: "TRANSFORM_ZERO_SCALE",
                        Severity: "error",
                        Group: "structure",
                        Message: $"Entity '{entity.EffectiveId}' has zero or near-zero scale.",
                        ElementId: entity.EffectiveId,
                        RegionId: region.RegionId,
                        RelativeFile: regionEntry.PayloadRelativePath,
                        Position: ToArray(entity.WorldPosition)));
                }

                ValidateBounds(
                    entity.WorldBoundsMin,
                    entity.WorldBoundsMax,
                    entity.EffectiveId,
                    region.RegionId,
                    regionEntry.PayloadRelativePath,
                    maxExtent,
                    diagnostics);

                if (!string.IsNullOrWhiteSpace(entity.AssetHash) && !knownSharedAssetHashes.Contains(entity.AssetHash))
                {
                    diagnostics.Add(new WorldValidationDiagnosticItem(
                        Code: "COOKED_UNRESOLVED_SHARED_ASSET",
                        Severity: "error",
                        Group: "structure",
                        Message: $"Entity '{entity.EffectiveId}' references missing shared asset hash '{entity.AssetHash}'.",
                        ElementId: entity.EffectiveId,
                        RegionId: region.RegionId,
                        RelativeFile: regionEntry.PayloadRelativePath));
                }

                if (!string.IsNullOrWhiteSpace(entity.TargetRegion) && !knownRegionIds.Contains(entity.TargetRegion))
                {
                    diagnostics.Add(new WorldValidationDiagnosticItem(
                        Code: "WORLD_UNRESOLVED_TARGET_REGION",
                        Severity: "error",
                        Group: "structure",
                        Message: $"Entity '{entity.EffectiveId}' in region '{region.RegionId}' references non-existent targetRegion '{entity.TargetRegion}'.",
                        ElementId: entity.EffectiveId,
                        RegionId: region.RegionId,
                        RelativeFile: regionEntry.PayloadRelativePath,
                        Position: ToArray(entity.WorldPosition)));
                }

                if (string.Equals(entity.Role, options.Config.MappingProfile.PortalRole, StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(entity.SemanticId))
                {
                    if (!allPortals.TryAdd(entity.SemanticId, (region.RegionId, regionEntry.PayloadRelativePath, entity.TargetRegion, entity.TargetPortal)))
                    {
                        diagnostics.Add(new WorldValidationDiagnosticItem(
                            Code: "WORLD_DUPLICATE_PORTAL_ID",
                            Severity: "error",
                            Group: "structure",
                            Message: $"Portal semanticId '{entity.SemanticId}' is duplicated across regions.",
                            ElementId: entity.SemanticId,
                            RegionId: region.RegionId,
                            RelativeFile: regionEntry.PayloadRelativePath));
                    }
                }
            }
        }

        foreach (var (portalId, info) in allPortals)
        {
            if (!string.IsNullOrWhiteSpace(info.TargetPortal) && !allPortals.ContainsKey(info.TargetPortal))
            {
                diagnostics.Add(new WorldValidationDiagnosticItem(
                    Code: "WORLD_UNRESOLVED_PORTAL_TARGET",
                    Severity: "error",
                    Group: "structure",
                    Message: $"Portal '{portalId}' in region '{info.RegionId}' references missing targetPortal '{info.TargetPortal}'.",
                    ElementId: portalId,
                    RegionId: info.RegionId,
                    RelativeFile: info.RelativeFile));
            }
        }

        return ([.. diagnostics], index.WorldId, "cooked", checks);
    }

    private static LoadedValidationWorld LoadCookedWorld(
        string fullInputPath,
        bool includeMeshTriangles,
        CancellationToken cancellationToken)
    {
        var worldDir = Path.GetDirectoryName(fullInputPath)!;
        var index = CookedWorldIndex.Load(fullInputPath);
        var modelCache = new Dictionary<string, StaticModelAsset>(StringComparer.Ordinal);
        var regions = new List<ValidationRegion>(index.Regions.Length);

        foreach (var regionEntry in index.Regions.OrderBy(static r => r.RegionId, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var regionPath = index.ResolveSafePath(worldDir, regionEntry.PayloadRelativePath);
            var cookedRegion = CookedWorldRegion.Load(regionPath);
            var entities = new List<ValidationEntity>(cookedRegion.Entities.Length);

            foreach (var e in cookedRegion.Entities)
            {
                ValidationMeshGeometry? geom = null;
                if ((e.HasMeshCollider || includeMeshTriangles && e.HasCollision && e.IsWalkable &&
                    NeedsTriangleGeometry(e.MeshName)) && !string.IsNullOrWhiteSpace(e.AssetHash))
                {
                    if (!modelCache.TryGetValue(e.AssetHash, out var model))
                    {
                        var shared = index.FindSharedAsset(e.AssetHash);
                        if (shared is not null)
                        {
                            var assetPath = index.ResolveSafePath(worldDir, shared.AssetRelativePath);
                            if (File.Exists(assetPath))
                            {
                                model = StaticModelAsset.LoadCooked(assetPath);
                                modelCache[e.AssetHash] = model;
                            }
                        }
                    }

                    if (model is not null)
                    {
                        var world = Matrix4x4.CreateScale(e.WorldScale) *
                                    Matrix4x4.CreateFromQuaternion(NormalizeOrIdentity(e.WorldRotation.Value)) *
                                    Matrix4x4.CreateTranslation(e.WorldPosition);
                        geom = TransformMeshToWorld(model.Mesh.Vertices.Span, model.Mesh.Indices.Span, in world);
                    }
                }

                entities.Add(new ValidationEntity(
                    EffectiveId: e.EffectiveId,
                    SemanticId: e.SemanticId,
                    LocalKey: e.LocalKey,
                    Name: e.Name,
                    RegionId: cookedRegion.RegionId,
                    RelativeFile: regionEntry.PayloadRelativePath,
                    WorldPosition: e.WorldPosition,
                    WorldRotation: NormalizeOrIdentity(e.WorldRotation.Value),
                    WorldScale: e.WorldScale,
                    WorldBoundsMin: e.WorldBoundsMin,
                    WorldBoundsMax: e.WorldBoundsMax,
                    HasMesh: e.AssetHash is not null || e.MeshName is not null,
                    MeshName: e.MeshName,
                    HasCollision: e.HasCollision,
                    IsWalkable: e.IsWalkable,
                    Collider: e.Collider,
                    Role: e.Role,
                    Interaction: e.Interaction,
                    TargetRegion: e.TargetRegion,
                    TargetPortal: e.TargetPortal,
                    MeshGeometry: geom,
                    HasMeshCollider: e.HasMeshCollider,
                    SurfaceTag: e.SurfaceTag));
            }

            regions.Add(new ValidationRegion(
                cookedRegion.RegionId,
                regionEntry.PayloadRelativePath,
                cookedRegion.BoundsMin,
                cookedRegion.BoundsMax,
                [.. entities]));
        }

        return new LoadedValidationWorld(index.WorldId, Path.GetFileName(fullInputPath), "cooked", [.. regions]);
    }

    private static LoadedValidationWorld LoadGlbWorldLightweight(
        string fullInputPath,
        GlbWorldMappingProfile mapping,
        bool includeMeshTriangles,
        CancellationToken cancellationToken)
    {
        var rootDir = Path.GetDirectoryName(fullInputPath)!;
        var inputName = Path.GetFileName(fullInputPath);
        var worldId = Path.GetFileNameWithoutExtension(fullInputPath);
        var entryBytes = File.ReadAllBytes(fullInputPath);
        var entryScene = GlbMeshImporter.LoadScene(entryBytes, worldId, allowEmptyMeshes: true);

        var regionSources = new List<(string RegionId, string FullPath, string RelativeFile, Vector3? BoundsMin, Vector3? BoundsMax)>();
        foreach (var node in entryScene.Nodes.Span)
        {
            if (node.TryGetExtraString(mapping.RoleKey, out var role) &&
                string.Equals(role, mapping.RegionRefRole, StringComparison.Ordinal) &&
                node.TryGetExtraString(mapping.RegionIdKey, out var regionId) &&
                !string.IsNullOrWhiteSpace(regionId) &&
                node.TryGetExtraString(mapping.SourceFileKey, out var sourceFile) &&
                !string.IsNullOrWhiteSpace(sourceFile))
            {
                var candidate = Path.GetFullPath(Path.Combine(rootDir, sourceFile.Replace('/', Path.DirectorySeparatorChar)));
                var rootWithSep = rootDir.EndsWith(Path.DirectorySeparatorChar) ? rootDir : rootDir + Path.DirectorySeparatorChar;
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (candidate.StartsWith(rootWithSep, comparison) && File.Exists(candidate))
                {
                    Vector3? bMin = node.TryGetExtraVector3("boundsMin", out var mn) ? mn : null;
                    Vector3? bMax = node.TryGetExtraVector3("boundsMax", out var mx) ? mx : null;
                    regionSources.Add((regionId, candidate, sourceFile.Replace('\\', '/'), bMin, bMax));
                }
            }
        }

        var inputFormat = regionSources.Count > 0 ? "glb-index" : "glb";
        if (regionSources.Count == 0)
            regionSources.Add((worldId, fullInputPath, inputName, null, null));

        var regions = new List<ValidationRegion>(regionSources.Count);
        foreach (var src in regionSources.OrderBy(static s => s.RegionId, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = string.Equals(src.FullPath, fullInputPath, StringComparison.OrdinalIgnoreCase)
                ? entryBytes
                : File.ReadAllBytes(src.FullPath);

            // Note: GlbMeshImporter.LoadScene does NOT decode PNG images — zero texture decode overhead!
            var scene = GlbMeshImporter.LoadScene(bytes, src.RegionId, allowEmptyMeshes: true);
            var nodes = scene.Nodes.Span;
            var meshes = scene.Meshes.Span;
            var worldMatrices = ComputeWorldMatrices(nodes);

            var meshLocalBounds = new (Vector3 Min, Vector3 Max)[meshes.Length];
            for (var m = 0; m < meshes.Length; m++)
            {
                var verts = meshes[m].Vertices.Span;
                if (verts.Length == 0)
                {
                    meshLocalBounds[m] = (Vector3.Zero, Vector3.Zero);
                    continue;
                }

                var min = new Vector3(float.PositiveInfinity);
                var max = new Vector3(float.NegativeInfinity);
                for (var v = 0; v < verts.Length; v++)
                {
                    var p = new Vector3(verts[v].X, verts[v].Y, verts[v].Z);
                    min = Vector3.Min(min, p);
                    max = Vector3.Max(max, p);
                }
                meshLocalBounds[m] = (min, max);
            }

            var entities = new List<ValidationEntity>(nodes.Length);
            var regionMin = new Vector3(float.PositiveInfinity);
            var regionMax = new Vector3(float.NegativeInfinity);

            for (var i = 0; i < nodes.Length; i++)
            {
                var node = nodes[i];
                var world = worldMatrices[i];
                var nodePath = BuildNodePath(nodes, i);
                node.TryGetExtraString(mapping.SemanticIdKey, out var semanticId);
                if (string.IsNullOrWhiteSpace(semanticId)) semanticId = null;

                var localKey = $"local:{src.RegionId}:{nodePath}#{i}";
                var decomposed = Matrix4x4.Decompose(world, out var worldScale, out var worldRot, out var worldPos);
                if (!decomposed || !IsFinite(worldPos) || !IsFinite(worldScale))
                {
                    worldScale = Vector3.One;
                    worldRot = Quaternion.Identity;
                    worldPos = world.Translation;
                }
                else
                {
                    worldRot = NormalizeOrIdentity(worldRot);
                }

                node.TryGetExtraString(mapping.RoleKey, out var role);
                node.TryGetExtraString(mapping.InteractionKey, out var interaction);
                node.TryGetExtraString(mapping.TargetRegionKey, out var targetRegion);
                node.TryGetExtraString(mapping.TargetPortalKey, out var targetPortal);
                var isWalkable = node.TryGetExtraBoolean(mapping.WalkableKey, out var walkFlag) && walkFlag;
                var hasCollision = node.TryGetExtraBoolean(mapping.CollisionKey, out var colFlag) && colFlag;

                var entityMin = worldPos;
                var entityMax = worldPos;
                string? meshName = null;
                CookedColliderBox? collider = null;
                ValidationMeshGeometry? geom = null;
                var hasMeshCollider = false;

                if (node.MeshIndex is int meshIdx && (uint)meshIdx < (uint)meshes.Length)
                {
                    var mesh = meshes[meshIdx];
                    meshName = mesh.Name;
                    var (lMin, lMax) = meshLocalBounds[meshIdx];
                    (entityMin, entityMax) = TransformBoxCorners(lMin, lMax, in world);
                    regionMin = Vector3.Min(regionMin, entityMin);
                    regionMax = Vector3.Max(regionMax, entityMax);

                    if (hasCollision && node.TryGetExtraBoolean(mapping.MeshColliderKey, out var meshFlag) && meshFlag)
                    {
                        // Invalid tags and degenerate meshes are reported by the pipeline's structural pass.
                        hasMeshCollider = true;
                        geom = TransformMeshToWorld(mesh.Vertices.Span, mesh.Indices.Span, in world);
                    }
                    else if (hasCollision)
                    {
                        var localCenter = (lMin + lMax) * 0.5f;
                        var localSize = lMax - lMin;
                        var worldSize = Vector3.Abs(worldScale) * localSize;
                        if (worldSize.X >= 1e-4f && worldSize.Y >= 1e-4f && worldSize.Z >= 1e-4f)
                        {
                            var worldCenter = Vector3.Transform(localCenter, world);
                            collider = new CookedColliderBox(worldCenter, worldSize, SceneQuaternion.From(worldRot));
                        }

                        if (includeMeshTriangles && isWalkable && NeedsTriangleGeometry(meshName))
                            geom = TransformMeshToWorld(mesh.Vertices.Span, mesh.Indices.Span, in world);
                    }
                }
                else
                {
                    regionMin = Vector3.Min(regionMin, worldPos);
                    regionMax = Vector3.Max(regionMax, worldPos);
                }

                entities.Add(new ValidationEntity(
                    EffectiveId: semanticId ?? localKey,
                    SemanticId: semanticId,
                    LocalKey: localKey,
                    Name: node.Name,
                    RegionId: src.RegionId,
                    RelativeFile: src.RelativeFile,
                    WorldPosition: worldPos,
                    WorldRotation: worldRot,
                    WorldScale: worldScale,
                    WorldBoundsMin: entityMin,
                    WorldBoundsMax: entityMax,
                    HasMesh: node.MeshIndex.HasValue,
                    MeshName: meshName,
                    HasCollision: hasCollision,
                    IsWalkable: isWalkable,
                    Collider: collider,
                    Role: string.IsNullOrWhiteSpace(role) ? null : role,
                    Interaction: string.IsNullOrWhiteSpace(interaction) ? null : interaction,
                    TargetRegion: string.IsNullOrWhiteSpace(targetRegion) ? null : targetRegion,
                    TargetPortal: string.IsNullOrWhiteSpace(targetPortal) ? null : targetPortal,
                    MeshGeometry: geom,
                    HasMeshCollider: hasMeshCollider));
            }

            if (!IsFinite(regionMin))
            {
                regionMin = Vector3.Zero;
                regionMax = Vector3.Zero;
            }

            regions.Add(new ValidationRegion(
                src.RegionId,
                src.RelativeFile,
                src.BoundsMin ?? regionMin,
                src.BoundsMax ?? regionMax,
                [.. entities]));
        }

        return new LoadedValidationWorld(worldId, inputName, inputFormat, [.. regions]);
    }

    private static void ValidateBounds(
        Vector3 min,
        Vector3 max,
        string elementId,
        string regionId,
        string relativeFile,
        float? maxExtentMeters,
        List<WorldValidationDiagnosticItem> diagnostics)
    {
        if (!IsFinite(min) || !IsFinite(max))
        {
            diagnostics.Add(new WorldValidationDiagnosticItem(
                Code: "BOUNDS_NON_FINITE",
                Severity: "error",
                Group: "structure",
                Message: $"Bounds for '{elementId}' contain non-finite values.",
                ElementId: elementId,
                RegionId: regionId,
                RelativeFile: relativeFile));
            return;
        }

        if (min.X > max.X || min.Y > max.Y || min.Z > max.Z)
        {
            diagnostics.Add(new WorldValidationDiagnosticItem(
                Code: "BOUNDS_INVALID",
                Severity: "error",
                Group: "structure",
                Message: $"Bounds for '{elementId}' are inverted (min > max).",
                ElementId: elementId,
                RegionId: regionId,
                RelativeFile: relativeFile,
                BoundsMin: ToArray(min),
                BoundsMax: ToArray(max)));
            return;
        }

        if (maxExtentMeters is float limit && float.IsFinite(limit) && limit > 0f)
        {
            var extent = max - min;
            var maxAxis = MathF.Max(extent.X, MathF.Max(extent.Y, extent.Z));
            if (maxAxis > limit)
            {
                diagnostics.Add(new WorldValidationDiagnosticItem(
                    Code: "BOUNDS_EXTENT_EXCEEDED",
                    Severity: "error",
                    Group: "structure",
                    Message: $"Bounds extent ({maxAxis:F2}m) for '{elementId}' exceeds configured limit ({limit:F2}m).",
                    ElementId: elementId,
                    RegionId: regionId,
                    RelativeFile: relativeFile,
                    BoundsMin: ToArray(min),
                    BoundsMax: ToArray(max),
                    QueryData: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["observedExtentMeters"] = maxAxis.ToString("F3", CultureInfo.InvariantCulture),
                        ["limitMeters"] = limit.ToString("F3", CultureInfo.InvariantCulture)
                    }));
            }
        }
    }

    private static bool NeedsTriangleGeometry(string? meshName) =>
        meshName is not null && meshName.Contains("Ramp", StringComparison.OrdinalIgnoreCase);

    private static ValidationMeshGeometry TransformMeshToWorld(
        ReadOnlySpan<Smoke.Graphics.Abstractions.MeshVertex> verts,
        ReadOnlySpan<uint> indices,
        in Matrix4x4 world)
    {
        var worldVerts = new Vector3[verts.Length];
        for (var i = 0; i < verts.Length; i++)
            worldVerts[i] = Vector3.Transform(new Vector3(verts[i].X, verts[i].Y, verts[i].Z), world);

        // A mirrored transform turns faces inside out, so the winding flips with it.
        var mirrored = world.GetDeterminant() < 0f;
        var intIndices = new int[indices.Length];
        for (var i = 0; i < indices.Length; i++)
        {
            var corner = i % 3;
            intIndices[i] = checked((int)indices[mirrored && corner != 0 ? i - corner + 3 - corner : i]);
        }

        return new ValidationMeshGeometry(worldVerts, intIndices);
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

    private static Matrix4x4[] ComputeWorldMatrices(ReadOnlySpan<ImportedSceneNode> nodes)
    {
        var world = new Matrix4x4[nodes.Length];
        for (var i = 0; i < nodes.Length; i++)
        {
            world[i] = nodes[i].ParentIndex is int p && (uint)p < (uint)i
                ? nodes[i].LocalTransform * world[p]
                : nodes[i].LocalTransform;
        }
        return world;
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

    private static string MapSeverity(WorldValidationSeverity severity) => severity switch
    {
        WorldValidationSeverity.Error => "error",
        WorldValidationSeverity.Warning => "warning",
        _ => "info"
    };

    private static Quaternion NormalizeOrIdentity(Quaternion q) =>
        q.LengthSquared() < 1e-12f ? Quaternion.Identity : Quaternion.Normalize(q);

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    private static bool IsFinite(Quaternion q) => float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W);
    private static float[] ToArray(Vector3 v) => [v.X, v.Y, v.Z];
}
