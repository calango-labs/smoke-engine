using Smoke.Assets.Authoring.World;
using Smoke.Inspection;
using Smoke.Navigation;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Smoke.WorldTool.Validation;

/// <summary>Selectable validation groups that can be enabled or disabled independently.</summary>
[Flags]
public enum WorldValidationGroups : byte
{
    None = 0,
    Structure = 1 << 0,
    Spatial = 1 << 1,
    Physics = 1 << 2,
    Navigation = 1 << 3,
    All = Structure | Spatial | Physics | Navigation
}

/// <summary>
/// Consumer-supplied validation policy loaded from JSON or constructed programmatically.
/// Keeps game-specific semantics, character dimensions, tolerances, and connectivity rules out of engine core.
/// </summary>
public sealed record WorldValidationConfig
{
    public int SchemaVersion { get; init; } = 1;
    public GlbWorldMappingProfile MappingProfile { get; init; } = new();
    public StructureValidationConfig Structure { get; init; } = new();
    public SpatialValidationConfig Spatial { get; init; } = new();
    public NavigationValidationConfig Navigation { get; init; } = new();

    public static WorldValidationConfig Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Validation config file not found: '{path}'.", path);

        using var stream = File.OpenRead(path);
        var config = JsonSerializer.Deserialize(stream, WorldValidationJsonContext.Default.WorldValidationConfig)
            ?? throw new InvalidDataException($"Validation config file '{path}' is empty.");

        if (config.SchemaVersion != 1)
            throw new InvalidDataException($"Unsupported validation config schemaVersion {config.SchemaVersion} (expected 1).");

        return config;
    }
}

public sealed record StructureValidationConfig
{
    public bool RequireSemanticIds { get; init; }
    public bool AllowExternalReferences { get; init; }
    public bool CheckManifestConsistency { get; init; } = true;
    /// <summary>Optional maximum allowed world-space extent (metres) along any axis for a region or entity.</summary>
    public float? MaxWorldExtentMeters { get; init; }
}

public sealed record SpatialValidationConfig
{
    /// <summary>Placement / character-volume checks selected by semanticId or role.</summary>
    public PlacementRule[] Placements { get; init; } = [];

    /// <summary>Interaction reachability checks selected by semanticId or role.</summary>
    public InteractionRule[] Interactions { get; init; } = [];

    /// <summary>Explicit overlap rules. Only pairs matching an explicit rule are checked.</summary>
    public OverlapRule[] ForbiddenOverlaps { get; init; } = [];

    /// <summary>Optional scale bounds policy applied to entities.</summary>
    public ScaleBoundsRule? ScaleBounds { get; init; }

    /// <summary>Optional world-space dimension bounds policy applied to mesh/collider entities.</summary>
    public DimensionBoundsRule? DimensionBounds { get; init; }

    /// <summary>Explicit opening/passageway clearance rules.</summary>
    public ClearanceRule[] Clearances { get; init; } = [];

    /// <summary>Optional duplicate candidate detection on scene entities.</summary>
    public DuplicateCheckRule? Duplicates { get; init; }
}

/// <summary>
/// Validates that a semantic placement point (or all entities matching <see cref="Role"/>)
/// is not inside a collider, has sufficient character volume clearance, and optionally has ground support.
/// </summary>
public sealed record PlacementRule
{
    public string? Id { get; init; }
    public string? SemanticId { get; init; }
    public string? Role { get; init; }
    public string? RegionId { get; init; }
    public bool CheckInsideCollider { get; init; } = true;
    public float? CapsuleRadius { get; init; }
    public float? CapsuleHeight { get; init; }
    public float? SphereRadius { get; init; }
    public float SupportClearance { get; init; } = 0.005f;
    public bool RequireGroundSupport { get; init; }
    public float GroundGapLimit { get; init; } = 0.1f;
    public float GroundBurialLimit { get; init; } = 0.1f;
    public float GroundProbeLift { get; init; } = 0.5f;
    public float GroundMaxProbeDistance { get; init; } = 5.0f;
    public string GroundPolicy { get; init; } = "all";
    public bool Required { get; init; } = true;
}

/// <summary>
/// Validates that a semantic interaction point is physically reachable (distance, optional line-of-sight, optional NavMesh route).
/// </summary>
public sealed record InteractionRule
{
    public string? Id { get; init; }
    public string? TargetSemanticId { get; init; }
    public string? TargetRole { get; init; }
    public string? RegionId { get; init; }
    public string? ActorSemanticId { get; init; }
    public float[]? ActorOffset { get; init; }
    public float MaxReach { get; init; } = 2.0f;
    public bool CheckLineOfSight { get; init; } = true;
    public bool CheckNavigation { get; init; }
    public float NavTolerance { get; init; } = 1.5f;
    public string? NavFilter { get; init; }
    public bool Required { get; init; } = true;
}

/// <summary>Explicit overlap rule between two entities or two roles.</summary>
public sealed record OverlapRule
{
    public string? Id { get; init; }
    public string? FirstSemanticId { get; init; }
    public string? SecondSemanticId { get; init; }
    public string? FirstRole { get; init; }
    public string? SecondRole { get; init; }
    public float Tolerance { get; init; } = 0.01f;
    public bool TreatAsError { get; init; } = true;
    public string[][] ExcludedPairs { get; init; } = [];
}

public sealed record ScaleBoundsRule
{
    public float MinScale { get; init; } = 0.01f;
    public float MaxScale { get; init; } = 100f;
    public string[] ExcludedSemanticIds { get; init; } = [];
}

public sealed record DimensionBoundsRule
{
    public float MinExtentMeters { get; init; } = 0.01f;
    public float MaxExtentMeters { get; init; } = 1000f;
    public string[] ExcludedSemanticIds { get; init; } = [];
}

public sealed record ClearanceRule
{
    public string Id { get; init; } = "";
    public string? SemanticId { get; init; }
    public float? OpeningWidth { get; init; }
    public float? OpeningHeight { get; init; }
    public float AgentWidth { get; init; }
    public float AgentHeight { get; init; }
    public float MarginWidth { get; init; }
    public float MarginHeight { get; init; }
}

public sealed record DuplicateCheckRule
{
    public float PositionTolerance { get; init; } = 0.01f;
    public float ScaleTolerance { get; init; } = 0.01f;
    public float CellSize { get; init; } = 2.0f;
    public string[][] IntentionalPairs { get; init; } = [];
}

public sealed record NavigationValidationConfig
{
    public NavMeshBuildConfig Build { get; init; } = new();
    public float ProjectionTolerance { get; init; } = 1.5f;
    public int MaxWaypoints { get; init; } = 256;
    public int MaxSearchNodes { get; init; } = NavMeshQuery.DefaultMaxSearchNodes;
    public float DetourMarginMeters { get; init; } = NavMeshQuery.DefaultDetourMarginMeters;

    /// <summary>When true, verifies declared cross-region portals can be projected and reached unless excluded.</summary>
    public bool VerifyDeclaredPortals { get; init; } = true;

    /// <summary>Portal semanticIds explicitly excluded from automatic declared-portal checks.</summary>
    public string[] ExcludedPortalIds { get; init; } = [];

    /// <summary>Named filter definitions referenced by routes and projections.</summary>
    public Dictionary<string, NavFilterRule> Filters { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Optional area volume mappings that mark matching entities as specific NavMesh areas (e.g. Hazard, Door, Road, Blocked).</summary>
    public NavAreaMappingRule[] AreaMappings { get; init; } = [];

    /// <summary>Points that must project onto the navigable surface.</summary>
    public NavProjectionRule[] Projections { get; init; } = [];

    /// <summary>Explicit required routes between declared semantic points (no implicit O(N^2) all-pairs).</summary>
    public NavRouteRule[] Routes { get; init; } = [];

    /// <summary>Explicit required connections between regions.</summary>
    public RegionConnectionRule[] RegionConnections { get; init; } = [];
}

public sealed record NavMeshBuildConfig
{
    public float CellSize { get; init; } = 0.25f;
    public float CellHeight { get; init; } = 0.20f;
    public float AgentRadius { get; init; } = 0.40f;
    public float AgentHeight { get; init; } = 1.80f;
    public float AgentMaxClimb { get; init; } = 0.40f;
    public float AgentMaxSlopeDegrees { get; init; } = 45f;
    public int TileSize { get; init; } = 32;

    public NavMeshBuildSettings ToSettings() => new()
    {
        CellSize = CellSize,
        CellHeight = CellHeight,
        AgentRadius = AgentRadius,
        AgentHeight = AgentHeight,
        AgentMaxClimb = AgentMaxClimb,
        AgentMaxSlopeDegrees = AgentMaxSlopeDegrees,
        TileSize = TileSize
    };
}

public sealed record NavFilterRule
{
    public string[] IncludeFlags { get; init; } = ["all"];
    public string[] ExcludeFlags { get; init; } = [];
    public float RoadCost { get; init; } = 0.85f;
    public float GrassCost { get; init; } = 1.0f;
    public float HazardCost { get; init; } = 4.0f;
    public float DoorCost { get; init; } = 2.0f;
    public float JumpCost { get; init; } = 1.5f;

    public NavMeshFilterConfig ToFilterConfig() => new(
        ParseFlags(IncludeFlags, NavMeshFlags.All),
        ParseFlags(ExcludeFlags, NavMeshFlags.None),
        RoadCost,
        GrassCost,
        HazardCost,
        DoorCost,
        JumpCost);

    private static NavMeshFlags ParseFlags(string[] names, NavMeshFlags fallback)
    {
        if (names is null || names.Length == 0)
            return fallback;

        var flags = NavMeshFlags.None;
        foreach (var raw in names)
        {
            flags |= raw.Trim().ToLowerInvariant() switch
            {
                "none" => NavMeshFlags.None,
                "walk" => NavMeshFlags.Walk,
                "door" => NavMeshFlags.Door,
                "hazard" => NavMeshFlags.Hazard,
                "jump" => NavMeshFlags.Jump,
                "all" => NavMeshFlags.All,
                _ => throw new ArgumentException($"Unknown navigation flag '{raw}'. Expected walk, door, hazard, jump, all, or none.")
            };
        }
        return flags;
    }
}

public sealed record NavAreaMappingRule
{
    public string? SemanticId { get; init; }
    public string? Role { get; init; }
    public string Area { get; init; } = "hazard";
    public float PaddingMeters { get; init; } = 0.1f;

    public NavMeshArea ToNavMeshArea() => Area.Trim().ToLowerInvariant() switch
    {
        "walkable" => NavMeshArea.Walkable,
        "road" => NavMeshArea.Road,
        "grass" => NavMeshArea.Grass,
        "hazard" => NavMeshArea.Hazard,
        "door" => NavMeshArea.Door,
        "jumplink" or "jump" => NavMeshArea.JumpLink,
        "blocked" => NavMeshArea.Blocked,
        _ => throw new ArgumentException($"Unknown NavMesh area '{Area}'. Expected walkable, road, grass, hazard, door, jumplink, or blocked.")
    };
}

public sealed record NavProjectionRule
{
    public string? Id { get; init; }
    public string? SemanticId { get; init; }
    public string? Role { get; init; }
    public string? RegionId { get; init; }
    public float? Tolerance { get; init; }
    public string? Filter { get; init; }
    public bool Required { get; init; } = true;
}

public sealed record NavRouteRule
{
    public string? Id { get; init; }
    public string FromSemanticId { get; init; } = "";
    public string ToSemanticId { get; init; } = "";
    public string? FromRegionId { get; init; }
    public string? ToRegionId { get; init; }
    public float? Tolerance { get; init; }
    public int? MaxWaypoints { get; init; }
    public int? MaxSearchNodes { get; init; }
    public string? Filter { get; init; }
    public bool Required { get; init; } = true;
}

public sealed record RegionConnectionRule
{
    public string? Id { get; init; }
    public string FromRegionId { get; init; } = "";
    public string ToRegionId { get; init; } = "";
    public string? FromSemanticId { get; init; }
    public string? ToSemanticId { get; init; }
    public bool Bidirectional { get; init; }
    public float? Tolerance { get; init; }
    public int? MaxWaypoints { get; init; }
    public int? MaxSearchNodes { get; init; }
    public string? Filter { get; init; }
    public bool Required { get; init; } = true;
}

/// <summary>Execution parameters combining CLI options and optional policy configuration.</summary>
public sealed record WorldValidationRunOptions
{
    public WorldValidationGroups Groups { get; init; } = WorldValidationGroups.All;
    public bool WarningsAsErrors { get; init; }
    public int MaxDiagnostics { get; init; } = 256;
    public int? MaxSearchNodesOverride { get; init; }
    public int? MaxWaypointsOverride { get; init; }
    public float? NavToleranceOverride { get; init; }
    public bool RequireSemanticIdsOverride { get; init; }
    public WorldValidationConfig Config { get; init; } = new();

    /// <summary>
    /// Optional observer notified of resource lifecycle events (for example <c>physics-created:region</c>
    /// and <c>physics-disposed:region</c>). Intended for diagnostics and cancellation tests.
    /// </summary>
    public Action<string>? PhaseObserver { get; init; }

    public static GroundSupportPolicy ParseGroundPolicy(string? raw) => (raw ?? "all").Trim().ToLowerInvariant() switch
    {
        "all" => GroundSupportPolicy.All,
        "any" => GroundSupportPolicy.Any,
        "majority" => GroundSupportPolicy.Majority,
        _ => throw new ArgumentException($"Unknown ground policy '{raw}'. Expected all, any, or majority.")
    };
}
