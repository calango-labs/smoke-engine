using System.Text.Json;
using System.Text.Json.Serialization;

namespace Smoke.WorldTool.Validation;

/// <summary>Documented process exit codes for <c>Smoke.WorldTool validate</c> and CI integration.</summary>
public static class WorldValidationExitCodes
{
    /// <summary>Validation completed successfully (no errors, and no warnings when --warnings-as-errors is set).</summary>
    public const int Success = 0;

    /// <summary>Validation failed (errors detected, warnings treated as errors, or required check inconclusive/unavailable).</summary>
    public const int ValidationFailed = 1;

    /// <summary>Invalid CLI arguments, invalid config file, or missing/unsupported input path.</summary>
    public const int InvalidArgumentsOrInput = 2;

    /// <summary>Unexpected operational or infrastructure failure (or cancellation).</summary>
    public const int OperationalFailure = 3;
}

public sealed record WorldValidationGroupOutcome(
    string Group,
    string Status,
    string? Reason,
    int ChecksExecuted,
    int ErrorCount,
    int WarningCount,
    int InfoCount,
    int InconclusiveCount);

public sealed record WorldValidationDiagnosticItem(
    string Code,
    string Severity,
    string Group,
    string Message,
    string? ElementId = null,
    string? RegionId = null,
    string? RelativeFile = null,
    float[]? Position = null,
    float[]? BoundsMin = null,
    float[]? BoundsMax = null,
    Dictionary<string, string>? QueryData = null);

public sealed record WorldValidationSummary(
    int ErrorCount,
    int WarningCount,
    int InfoCount,
    int InconclusiveCount,
    int TotalDiagnosticsBeforeTruncation,
    bool Truncated,
    int AppliedMaxDiagnostics);

/// <summary>
/// Deterministic, CI-friendly JSON report produced by <c>Smoke.WorldTool validate</c>.
/// Contains no absolute machine paths or volatile wall-clock timestamps so repeated runs are byte-for-byte identical.
/// </summary>
public sealed record WorldValidationPipelineReport(
    int SchemaVersion,
    string Kind,
    string InputName,
    string InputFormat,
    string WorldId,
    string OverallStatus,
    bool WarningsAsErrors,
    WorldValidationSummary Summary,
    WorldValidationGroupOutcome[] Groups,
    WorldValidationDiagnosticItem[] Diagnostics)
{
    public const int CurrentSchemaVersion = 1;
    public const string ReportKind = "world-validation";

    public bool Passed => OverallStatus is "passed" or "passed_with_warnings";

    public string ToJson() => JsonSerializer.Serialize(this, WorldValidationJsonContext.Default.WorldValidationPipelineReport);
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WorldValidationConfig))]
[JsonSerializable(typeof(StructureValidationConfig))]
[JsonSerializable(typeof(SpatialValidationConfig))]
[JsonSerializable(typeof(PlacementRule))]
[JsonSerializable(typeof(InteractionRule))]
[JsonSerializable(typeof(OverlapRule))]
[JsonSerializable(typeof(ScaleBoundsRule))]
[JsonSerializable(typeof(DimensionBoundsRule))]
[JsonSerializable(typeof(ClearanceRule))]
[JsonSerializable(typeof(DuplicateCheckRule))]
[JsonSerializable(typeof(NavigationValidationConfig))]
[JsonSerializable(typeof(NavMeshBuildConfig))]
[JsonSerializable(typeof(NavFilterRule))]
[JsonSerializable(typeof(NavAreaMappingRule))]
[JsonSerializable(typeof(NavProjectionRule))]
[JsonSerializable(typeof(NavRouteRule))]
[JsonSerializable(typeof(RegionConnectionRule))]
[JsonSerializable(typeof(WorldValidationPipelineReport))]
[JsonSerializable(typeof(WorldValidationSummary))]
[JsonSerializable(typeof(WorldValidationGroupOutcome))]
[JsonSerializable(typeof(WorldValidationDiagnosticItem))]
internal sealed partial class WorldValidationJsonContext : JsonSerializerContext;
