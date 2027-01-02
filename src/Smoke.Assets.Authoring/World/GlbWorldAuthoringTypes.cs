using Smoke.Assets.World;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Smoke.Assets.Authoring.World;

/// <summary>
/// Small, consumer-configurable key mapping for reading custom glTF <c>extras</c>.
/// Keeps game taxonomies out of the engine while allowing multiple consumers to use different property names.
/// </summary>
public sealed record GlbWorldMappingProfile(
    string SemanticIdKey = "semanticId",
    string RoleKey = "role",
    string InteractionKey = "interaction",
    string WalkableKey = "navWalkable",
    string CollisionKey = "collision",
    string RegionIdKey = "regionId",
    string SourceFileKey = "sourceFile",
    string TargetRegionKey = "targetRegion",
    string TargetPortalKey = "targetPortal",
    string RegionRefRole = "region_ref",
    string SpawnRole = "spawn",
    string PortalRole = "portal",
    string MeshColliderKey = "meshCollider",
    string SurfaceTagKey = "surfaceTag");

[JsonConverter(typeof(JsonStringEnumConverter<WorldValidationSeverity>))]
public enum WorldValidationSeverity : byte
{
    Info = 0,
    Warning = 1,
    Error = 2
}

[JsonConverter(typeof(JsonStringEnumConverter<WorldValidationCategory>))]
public enum WorldValidationCategory : byte
{
    InputFailure = 0,
    ContentIssue = 1,
    Warning = 2,
    UnsupportedFeature = 3,
    Cancelled = 4,
    InfrastructureFailure = 5
}

/// <summary>Structured, machine-readable diagnostic emitted during GLB world import, validation, or cooking.</summary>
public sealed record WorldDiagnostic(
    string Code,
    WorldValidationSeverity Severity,
    WorldValidationCategory Category,
    string Message,
    string? RelativeFile = null,
    string? RegionId = null,
    string? SemanticId = null,
    int? NodeIndex = null,
    string? NodePath = null,
    int? PrimitiveIndex = null,
    int? MaterialIndex = null,
    string? Field = null,
    string? ObservedValue = null,
    string? AppliedLimit = null,
    string? Suggestion = null);

/// <summary>Per-region geometry, resource, and estimated memory statistics.</summary>
public sealed record WorldRegionStats(
    string RegionId,
    string RelativeFile,
    long FileBytes,
    int EntityCount,
    int MeshInstanceCount,
    int UniqueMeshCount,
    int UniqueVertexCount,
    int UniqueTriangleCount,
    int InstancedVertexCount,
    int InstancedTriangleCount,
    int PrimitiveCount,
    int MaterialCount,
    int TextureCount,
    int ColliderCount,
    SceneVector BoundsMin,
    SceneVector BoundsMax,
    long EstimatedCpuBytes,
    long EstimatedGpuBytes,
    long EstimatedMipmapBytes);

/// <summary>Global world statistics deduplicating shared resources across regions.</summary>
public sealed record WorldGlobalStats(
    int RegionCount,
    long TotalSourceFileBytes,
    int TotalEntities,
    int TotalMeshInstances,
    int UniqueSharedMeshes,
    int UniqueSharedVertices,
    int UniqueSharedTriangles,
    int InstancedVertices,
    int InstancedTriangles,
    int UniqueMaterials,
    int UniqueTextures,
    int TotalColliders,
    long EstimatedCpuBytes,
    long EstimatedGpuBytes,
    long EstimatedMipmapBytes,
    long SharedAssetDeduplicatedBytes,
    string EstimationFormula);

/// <summary>Deterministic JSON-serializable validation and inspection report.</summary>
public sealed record WorldValidationReport(
    int Version,
    string Status,
    string WorldId,
    bool HasErrors,
    int ErrorCount,
    int WarningCount,
    int InfoCount,
    int TotalFindingsBeforeTruncation,
    bool Truncated,
    int AppliedMaxFindings,
    WorldGlobalStats GlobalStats,
    WorldRegionStats[] Regions,
    WorldDiagnostic[] Findings)
{
    public const int CurrentVersion = 1;

    public string ToJson() => JsonSerializer.Serialize(this, WorldAuthoringJsonContext.Default.WorldValidationReport);
}

/// <summary>Options controlling GLB world validation and incremental cooking.</summary>
public sealed record WorldCookOptions
{
    public bool CompressTextures { get; init; }
    public bool GenerateMipmaps { get; init; } = true;
    /// <summary>
    /// One or two decreasing triangle ratios of the levels of detail added to every mesh, as <see cref="StaticModelAuthoring.AddLods"/>
    /// takes them. Empty adds none. The memory estimates count the full meshes only.
    /// </summary>
    public float[] LodTriangleRatios { get; init; } = [];
    /// <summary>
    /// Removes cooked files that neither the new index nor the one it replaces uses, after publishing a changed world.
    /// Files that the cook did not name stay. Turn it off when a game keeps running while its world is cooked more than once.
    /// </summary>
    public bool RemoveUnusedFiles { get; init; } = true;
    public bool RequireSemanticIds { get; init; }
    public bool AllowExternalReferences { get; init; }
    public int MaxFindings { get; init; } = 256;
    public float OverlapToleranceMeters { get; init; } = 0.02f;
    public float ZFightingDistanceMeters { get; init; } = 0.005f;
    public string[] AllowedOverlapIds { get; init; } = [];
    public GlbWorldMappingProfile MappingProfile { get; init; } = new();
    /// <summary>Optional test hook executed right before atomic index commit to exercise rollback safety.</summary>
    [JsonIgnore]
    public Func<string, CancellationToken, Task>? BeforeCommitAsync { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<WorldCookAction>))]
public enum WorldCookAction : byte
{
    Prepared = 0,
    Reused = 1,
    Invalidated = 2
}

public sealed record WorldCookAssetDecision(
    string Kind,
    string Id,
    string Hash,
    WorldCookAction Action,
    string Reason);

public sealed record WorldCookResult(
    bool Published,
    string? IndexPath,
    CookedWorldIndex? WorldIndex,
    WorldValidationReport ValidationReport,
    WorldCookAssetDecision[] Decisions,
    int PreparedRegions,
    int ReusedRegions,
    int PreparedAssets,
    int ReusedAssets,
    int RemovedFiles)
{
    public string ToSummaryJson() => JsonSerializer.Serialize(
        new WorldCookSummaryJson(
            Published, IndexPath, WorldIndex?.WorldHash, WorldIndex?.OptionsHash,
            PreparedRegions, ReusedRegions, PreparedAssets, ReusedAssets, RemovedFiles,
            ValidationReport.Status, ValidationReport.ErrorCount, ValidationReport.WarningCount,
            Decisions),
        WorldAuthoringJsonContext.Default.WorldCookSummaryJson);
}

public sealed record WorldCookSummaryJson(
    bool Published,
    string? IndexPath,
    string? WorldHash,
    string? OptionsHash,
    int PreparedRegions,
    int ReusedRegions,
    int PreparedAssets,
    int ReusedAssets,
    int RemovedFiles,
    string ValidationStatus,
    int ErrorCount,
    int WarningCount,
    WorldCookAssetDecision[] Decisions);

[JsonConverter(typeof(JsonStringEnumConverter<WorldDiffChangeKind>))]
public enum WorldDiffChangeKind : byte
{
    Added = 0,
    Removed = 1,
    Modified = 2
}

public sealed record WorldEntityDiff(
    string RegionId,
    string SemanticId,
    WorldDiffChangeKind Kind,
    string[] ChangedFields,
    string? Details = null);

public sealed record WorldSemanticDiffReport(
    int Version,
    string BeforeWorldHash,
    string AfterWorldHash,
    bool HasSemanticChanges,
    int AddedCount,
    int RemovedCount,
    int ModifiedCount,
    WorldEntityDiff[] Changes)
{
    public const int CurrentVersion = 1;

    public string ToJson() => JsonSerializer.Serialize(this, WorldAuthoringJsonContext.Default.WorldSemanticDiffReport);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(WorldValidationReport))]
[JsonSerializable(typeof(WorldDiagnostic))]
[JsonSerializable(typeof(WorldRegionStats))]
[JsonSerializable(typeof(WorldGlobalStats))]
[JsonSerializable(typeof(WorldCookSummaryJson))]
[JsonSerializable(typeof(WorldCookAssetDecision))]
[JsonSerializable(typeof(WorldSemanticDiffReport))]
[JsonSerializable(typeof(WorldEntityDiff))]
internal sealed partial class WorldAuthoringJsonContext : JsonSerializerContext;
