using System.Text.Json;

namespace Smoke.Inspection;

/// <summary>Parsed envelope extracted from any of the four contract v1 JSON reports.</summary>
public sealed record ReportContractEnvelope(
    int SchemaVersion,
    string Kind,
    string Scenario,
    string Checkpoint,
    long? FrameIndex,
    long? SimulationStep,
    string Status,
    int IssueCount,
    string? SourcePath = null);

/// <summary>Result of validating one or more JSON reports against the v1 interoperability contract.</summary>
public sealed record ReportValidationResult(
    bool Passed,
    ReportContractEnvelope? Envelope,
    IReadOnlyList<InspectionIssue> Issues);

/// <summary>
/// Reflection-free, Native AOT-safe contract validator and cross-report correlator for
/// <c>simulation.json</c>, <c>inspection.json</c>, <c>spatial.json</c>, and <c>visual.json</c>.
/// </summary>
public static class InspectionReportValidator
{
    public static ReportValidationResult ValidateFile(string filePath, string expectedKind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedKind);

        if (!File.Exists(filePath))
        {
            return new ReportValidationResult(
                false,
                null,
                [new InspectionIssue("REPORT_MISSING", InspectionIssueSeverity.Error, $"Report file '{filePath}' does not exist.")]);
        }

        var bytes = File.ReadAllBytes(filePath);
        var result = ValidateUtf8(bytes, expectedKind);
        return result.Envelope is { } env
            ? result with { Envelope = env with { SourcePath = filePath } }
            : result;
    }

    public static ReportValidationResult ValidateUtf8(ReadOnlySpan<byte> utf8Json, string expectedKind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedKind);
        var issues = new List<InspectionIssue>();

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(utf8Json.ToArray());
        }
        catch (JsonException ex)
        {
            issues.Add(new InspectionIssue("REPORT_INVALID_JSON", InspectionIssueSeverity.Error, $"Malformed JSON: {ex.Message}"));
            return new ReportValidationResult(false, null, issues);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                issues.Add(new InspectionIssue("REPORT_INVALID_ROOT", InspectionIssueSeverity.Error, "Report root must be a JSON object."));
                return new ReportValidationResult(false, null, issues);
            }

            var schemaVersion = ReadRequiredInt(root, "schemaVersion", issues);
            if (schemaVersion != 1)
                issues.Add(new InspectionIssue("REPORT_SCHEMA_VERSION", InspectionIssueSeverity.Error, $"Expected schemaVersion=1, got {schemaVersion}."));

            var kind = ReadRequiredString(root, "kind", issues);
            if (!string.Equals(kind, expectedKind, StringComparison.Ordinal))
                issues.Add(new InspectionIssue("REPORT_KIND_MISMATCH", InspectionIssueSeverity.Error, $"Expected kind='{expectedKind}', got '{kind}'."));

            var scenario = ReadRequiredString(root, "scenario", issues);
            var checkpoint = ReadRequiredString(root, "checkpoint", issues);
            if (!string.IsNullOrEmpty(scenario) && !InspectionArtifactPaths.IsSafePathSegment(scenario))
                issues.Add(new InspectionIssue("REPORT_UNSAFE_SCENARIO", InspectionIssueSeverity.Error, $"Scenario '{scenario}' is not a safe path segment."));
            if (!string.IsNullOrEmpty(checkpoint) && !InspectionArtifactPaths.IsSafePathSegment(checkpoint))
                issues.Add(new InspectionIssue("REPORT_UNSAFE_CHECKPOINT", InspectionIssueSeverity.Error, $"Checkpoint '{checkpoint}' is not a safe path segment."));

            var frameIndex = ReadNullableNonNegativeInt64(root, "frameIndex", issues);
            var simulationStep = ReadNullableNonNegativeInt64(root, "simulationStep", issues);

            var status = ReadRequiredString(root, "status", issues);
            if (status is not ("passed" or "failed" or "skipped" or "error"))
                issues.Add(new InspectionIssue("REPORT_INVALID_STATUS", InspectionIssueSeverity.Error, $"Invalid status '{status}'. Expected passed, failed, skipped, or error."));

            var issueCount = ValidateIssuesArray(root, issues);

            if (string.Equals(expectedKind, "visual", StringComparison.Ordinal))
                ValidateVisualSpecificFields(root, issues);
            else if (string.Equals(expectedKind, "spatial", StringComparison.Ordinal))
                ValidateSpatialSpecificFields(root, issues);
            else if (string.Equals(expectedKind, "inspection", StringComparison.Ordinal))
                ValidateInspectionSpecificFields(root, issues);

            var envelope = new ReportContractEnvelope(
                schemaVersion,
                kind,
                scenario,
                checkpoint,
                frameIndex,
                simulationStep,
                status,
                issueCount);

            return new ReportValidationResult(issues.Count == 0, envelope, issues);
        }
    }

    /// <summary>
    /// Verifies that multiple reports sharing a checkpoint name refer to the same scenario, frameIndex,
    /// and simulationStep. Fails if two reports share a checkpoint name with divergent state indices.
    /// </summary>
    public static ReportValidationResult CorrelateCheckpoint(IReadOnlyList<ReportContractEnvelope> reports)
    {
        ArgumentNullException.ThrowIfNull(reports);
        var issues = new List<InspectionIssue>();

        if (reports.Count == 0)
        {
            issues.Add(new InspectionIssue("CORRELATION_EMPTY", InspectionIssueSeverity.Error, "At least one report is required for correlation."));
            return new ReportValidationResult(false, null, issues);
        }

        var baseline = reports[0];
        for (var i = 1; i < reports.Count; i++)
        {
            var current = reports[i];
            if (!string.Equals(baseline.Scenario, current.Scenario, StringComparison.Ordinal))
            {
                issues.Add(new InspectionIssue(
                    "CORRELATION_SCENARIO_MISMATCH",
                    InspectionIssueSeverity.Error,
                    $"Report '{current.Kind}' has scenario '{current.Scenario}', expected '{baseline.Scenario}' (from '{baseline.Kind}')."));
            }

            if (!string.Equals(baseline.Checkpoint, current.Checkpoint, StringComparison.Ordinal))
            {
                issues.Add(new InspectionIssue(
                    "CORRELATION_CHECKPOINT_MISMATCH",
                    InspectionIssueSeverity.Error,
                    $"Report '{current.Kind}' has checkpoint '{current.Checkpoint}', expected '{baseline.Checkpoint}' (from '{baseline.Kind}')."));
            }

            if (baseline.FrameIndex != current.FrameIndex)
            {
                issues.Add(new InspectionIssue(
                    "CORRELATION_FRAME_MISMATCH",
                    InspectionIssueSeverity.Error,
                    $"Checkpoint '{baseline.Checkpoint}' frameIndex mismatch between '{baseline.Kind}' ({baseline.FrameIndex?.ToString() ?? "null"}) and '{current.Kind}' ({current.FrameIndex?.ToString() ?? "null"})."));
            }

            if (baseline.SimulationStep != current.SimulationStep)
            {
                issues.Add(new InspectionIssue(
                    "CORRELATION_STEP_MISMATCH",
                    InspectionIssueSeverity.Error,
                    $"Checkpoint '{baseline.Checkpoint}' simulationStep mismatch between '{baseline.Kind}' ({baseline.SimulationStep?.ToString() ?? "null"}) and '{current.Kind}' ({current.SimulationStep?.ToString() ?? "null"})."));
            }
        }

        return new ReportValidationResult(issues.Count == 0, baseline, issues);
    }

    private static int ReadRequiredInt(JsonElement obj, string name, List<InspectionIssue> issues)
    {
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out var value))
        {
            issues.Add(new InspectionIssue("REPORT_MISSING_FIELD", InspectionIssueSeverity.Error, $"Missing or non-integer field '{name}'."));
            return -1;
        }
        return value;
    }

    private static string ReadRequiredString(JsonElement obj, string name, List<InspectionIssue> issues)
    {
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
        {
            issues.Add(new InspectionIssue("REPORT_MISSING_FIELD", InspectionIssueSeverity.Error, $"Missing or non-string field '{name}'."));
            return string.Empty;
        }
        var value = prop.GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(value))
            issues.Add(new InspectionIssue("REPORT_EMPTY_FIELD", InspectionIssueSeverity.Error, $"Field '{name}' must not be empty."));
        return value;
    }

    private static long? ReadNullableNonNegativeInt64(JsonElement obj, string name, List<InspectionIssue> issues)
    {
        if (!obj.TryGetProperty(name, out var prop))
        {
            issues.Add(new InspectionIssue("REPORT_MISSING_FIELD", InspectionIssueSeverity.Error, $"Missing required field '{name}' (use null when unknown)."));
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Null)
            return null;

        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt64(out var value) || value < 0)
        {
            issues.Add(new InspectionIssue("REPORT_INVALID_INDEX", InspectionIssueSeverity.Error, $"Field '{name}' must be null or a non-negative integer."));
            return null;
        }

        return value;
    }

    private static int ValidateIssuesArray(JsonElement root, List<InspectionIssue> issues)
    {
        if (!root.TryGetProperty("issues", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            issues.Add(new InspectionIssue("REPORT_MISSING_ISSUES", InspectionIssueSeverity.Error, "Report must contain an 'issues' array."));
            return 0;
        }

        var count = 0;
        foreach (var item in array.EnumerateArray())
        {
            count++;
            if (item.ValueKind != JsonValueKind.Object)
            {
                issues.Add(new InspectionIssue("REPORT_INVALID_ISSUE", InspectionIssueSeverity.Error, "Each entry in 'issues' must be an object."));
                continue;
            }
            ReadRequiredString(item, "code", issues);
            var sev = ReadRequiredString(item, "severity", issues);
            if (sev is not ("info" or "warning" or "error"))
                issues.Add(new InspectionIssue("REPORT_INVALID_SEVERITY", InspectionIssueSeverity.Error, $"Invalid issue severity '{sev}'."));
            ReadRequiredString(item, "message", issues);
        }

        return count;
    }

    private static void ValidateVisualSpecificFields(JsonElement root, List<InspectionIssue> issues)
    {
        if (!root.TryGetProperty("artifacts", out var artifacts) || artifacts.ValueKind != JsonValueKind.Object)
        {
            issues.Add(new InspectionIssue("REPORT_MISSING_ARTIFACTS", InspectionIssueSeverity.Error, "Visual report must contain an 'artifacts' object."));
            return;
        }

        foreach (var propName in new[] { "report", "actual", "diff", "reference" })
        {
            if (artifacts.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var path = prop.GetString()!;
                if (Path.IsPathRooted(path))
                    issues.Add(new InspectionIssue("REPORT_ABSOLUTE_PATH", InspectionIssueSeverity.Error, $"Visual artifact '{propName}' must be a relative path (got '{path}')."));
            }
        }
    }

    private static void ValidateSpatialSpecificFields(JsonElement root, List<InspectionIssue> issues)
    {
        if (!root.TryGetProperty("units", out var units) || units.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(units.GetString()))
            issues.Add(new InspectionIssue("REPORT_MISSING_UNITS", InspectionIssueSeverity.Error, "Spatial report must specify 'units'."));
        if (!root.TryGetProperty("checks", out var checks) || checks.ValueKind != JsonValueKind.Object)
            issues.Add(new InspectionIssue("REPORT_MISSING_CHECKS", InspectionIssueSeverity.Error, "Spatial report must contain a 'checks' object."));
    }

    private static void ValidateInspectionSpecificFields(JsonElement root, List<InspectionIssue> issues)
    {
        if (!root.TryGetProperty("coordinateSpace", out var space) || space.ValueKind != JsonValueKind.Object)
            issues.Add(new InspectionIssue("REPORT_MISSING_COORDINATE_SPACE", InspectionIssueSeverity.Error, "Inspection report must contain 'coordinateSpace'."));
        if (!root.TryGetProperty("entities", out var entities) || entities.ValueKind != JsonValueKind.Array)
            issues.Add(new InspectionIssue("REPORT_MISSING_ENTITIES", InspectionIssueSeverity.Error, "Inspection report must contain an 'entities' array."));

        if (root.TryGetProperty("subsystems", out var subsystems))
        {
            if (subsystems.ValueKind != JsonValueKind.Object)
            {
                issues.Add(new InspectionIssue("REPORT_INVALID_SUBSYSTEMS", InspectionIssueSeverity.Error, "Inspection report 'subsystems' must be a JSON object."));
                return;
            }

            if (subsystems.TryGetProperty("navigation", out var nav))
                ValidateNavigationSubsystem(nav, issues);
        }
    }

    private static void ValidateNavigationSubsystem(JsonElement nav, List<InspectionIssue> issues)
    {
        if (nav.ValueKind != JsonValueKind.Object)
        {
            issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION", InspectionIssueSeverity.Error, "Inspection 'subsystems.navigation' must be an object."));
            return;
        }

        if (!nav.TryGetProperty("available", out var available) || available.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION", InspectionIssueSeverity.Error, "Navigation subsystem must include boolean 'available'."));

        if (!nav.TryGetProperty("routes", out var routes) || routes.ValueKind != JsonValueKind.Array)
        {
            issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION", InspectionIssueSeverity.Error, "Navigation subsystem must include a 'routes' array."));
            return;
        }

        var routeIndex = 0;
        foreach (var route in routes.EnumerateArray())
        {
            ValidateNavigationRoute(route, routeIndex++, issues);
        }
    }

    private static void ValidateNavigationRoute(JsonElement route, int index, List<InspectionIssue> issues)
    {
        if (route.ValueKind != JsonValueKind.Object)
        {
            issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Navigation route [{index}] must be an object."));
            return;
        }

        var id = ReadRequiredString(route, "id", issues);
        var status = ReadRequiredString(route, "status", issues);
        var statusValid = status is "unavailable" or "empty_world" or "complete" or "partial" or "no_path"
            or "truncated" or "budget_exhausted" or "start_projection_failed" or "goal_projection_failed";
        if (!statusValid)
            issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Navigation route '{id}' has invalid status '{status}'.", id));

        if (!route.TryGetProperty("planStatus", out var planStatusProp))
        {
            issues.Add(new InspectionIssue("REPORT_MISSING_FIELD", InspectionIssueSeverity.Error, $"Navigation route '{id}' is missing 'planStatus'.", id));
        }
        else if (status == "unavailable")
        {
            if (planStatusProp.ValueKind != JsonValueKind.Null)
                issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Unavailable navigation route '{id}' must have null 'planStatus'.", id));
        }
        else if (planStatusProp.ValueKind != JsonValueKind.String ||
            planStatusProp.GetString() is not ("empty_world" or "destination_empty" or "start_projection_failed" or "goal_projection_failed" or "no_path" or "complete" or "partial"))
        {
            issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Navigation route '{id}' has invalid 'planStatus'.", id));
        }

        var flagSet = new HashSet<string>(StringComparer.Ordinal);
        if (!route.TryGetProperty("planFlags", out var flagsProp) || flagsProp.ValueKind != JsonValueKind.Array)
        {
            issues.Add(new InspectionIssue("REPORT_MISSING_FIELD", InspectionIssueSeverity.Error, $"Navigation route '{id}' must include array 'planFlags'.", id));
        }
        else
        {
            foreach (var item in flagsProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String ||
                    item.GetString() is not ("corridor_partial" or "iteration_budget_exhausted" or "corridor_truncated"
                        or "destination_buffer_too_small" or "internal_buffer_too_small" or "reached_goal_polygon" or "contains_terminal_point"))
                {
                    issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Navigation route '{id}' contains an invalid flag in 'planFlags'.", id));
                }
                else if (!flagSet.Add(item.GetString()!))
                {
                    issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Navigation route '{id}' contains duplicate flag '{item.GetString()}' in 'planFlags'.", id));
                }
            }
        }

        var tol = ReadRequiredPositiveDouble(route, "projectionTolerance", id, issues);
        _ = tol;
        ValidateVector3Field(route, "origin", nullable: false, id, issues);
        ValidateVector3Field(route, "target", nullable: false, id, issues);
        ValidateVector3Field(route, "projectedOrigin", nullable: true, id, issues);
        ValidateVector3Field(route, "projectedTarget", nullable: true, id, issues);
        ValidateNullableNonNegativeDouble(route, "originDeviation", id, issues);
        ValidateNullableNonNegativeDouble(route, "targetDeviation", id, issues);

        var waypointCount = ReadRequiredInt(route, "waypointCount", issues);
        var maxWaypoints = ReadRequiredInt(route, "maxWaypoints", issues);
        var visitedNodes = ReadRequiredInt(route, "visitedNodes", issues);
        if (waypointCount < 0)
            issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Navigation route '{id}' has negative 'waypointCount'.", id));
        if (maxWaypoints <= 0)
            issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Navigation route '{id}' must have positive 'maxWaypoints'.", id));
        if (waypointCount >= 0 && maxWaypoints > 0 && waypointCount > maxWaypoints)
            issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Navigation route '{id}' waypointCount ({waypointCount}) exceeds maxWaypoints ({maxWaypoints}).", id));
        if (visitedNodes < 0)
            issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Navigation route '{id}' has negative 'visitedNodes'.", id));

        var reachedGoal = ReadRequiredBoolean(route, "reachedGoalPolygon", id, issues);
        var containsTerminal = ReadRequiredBoolean(route, "containsTerminalPoint", id, issues);
        if (reachedGoal != flagSet.Contains("reached_goal_polygon"))
            issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Navigation route '{id}' 'reachedGoalPolygon' disagrees with 'planFlags'.", id));
        if (containsTerminal != flagSet.Contains("contains_terminal_point"))
            issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Navigation route '{id}' 'containsTerminalPoint' disagrees with 'planFlags'.", id));

        var completeLen = ValidateNullableNonNegativeDouble(route, "completePathLengthMeters", id, issues);
        var partialLen = ValidateNullableNonNegativeDouble(route, "partialPrefixLengthMeters", id, issues);
        if (completeLen.HasValue && partialLen.HasValue)
            issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Navigation route '{id}' cannot report both completePathLengthMeters and partialPrefixLengthMeters.", id));

        if (!route.TryGetProperty("incompletenessReason", out var reasonProp))
        {
            issues.Add(new InspectionIssue("REPORT_MISSING_FIELD", InspectionIssueSeverity.Error, $"Navigation route '{id}' is missing 'incompletenessReason'.", id));
        }
        else if (status == "complete")
        {
            if (reasonProp.ValueKind != JsonValueKind.Null)
                issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Complete navigation route '{id}' must have null 'incompletenessReason'.", id));
            if (!completeLen.HasValue)
                issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Complete navigation route '{id}' must report 'completePathLengthMeters'.", id));
            if (partialLen.HasValue)
                issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Complete navigation route '{id}' must not report 'partialPrefixLengthMeters'.", id));
            if (!reachedGoal || !containsTerminal)
                issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Complete navigation route '{id}' must report reachedGoalPolygon=true and containsTerminalPoint=true.", id));
        }
        else if (statusValid)
        {
            if (reasonProp.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(reasonProp.GetString()))
                issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Non-complete navigation route '{id}' must include a non-empty 'incompletenessReason'.", id));
            if (completeLen.HasValue)
                issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Non-complete navigation route '{id}' must not report 'completePathLengthMeters'.", id));
            if (waypointCount > 0 && !partialLen.HasValue)
                issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Non-complete navigation route '{id}' with waypoints must report 'partialPrefixLengthMeters'.", id));
            if (waypointCount == 0 && partialLen.HasValue)
                issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Navigation route '{id}' with zero waypoints must not report 'partialPrefixLengthMeters'.", id));
        }
    }

    private static bool ReadRequiredBoolean(JsonElement obj, string name, string? entityId, List<InspectionIssue> issues)
    {
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            issues.Add(new InspectionIssue("REPORT_MISSING_FIELD", InspectionIssueSeverity.Error, $"Missing or non-boolean field '{name}'.", entityId));
            return false;
        }
        return prop.GetBoolean();
    }

    private static double? ReadRequiredPositiveDouble(JsonElement obj, string name, string? entityId, List<InspectionIssue> issues)
    {
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Number || !prop.TryGetDouble(out var value) || !double.IsFinite(value) || value <= 0d)
        {
            issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Field '{name}' must be a positive finite number.", entityId));
            return null;
        }
        return value;
    }

    private static double? ValidateNullableNonNegativeDouble(JsonElement obj, string name, string? entityId, List<InspectionIssue> issues)
    {
        if (!obj.TryGetProperty(name, out var prop))
        {
            issues.Add(new InspectionIssue("REPORT_MISSING_FIELD", InspectionIssueSeverity.Error, $"Missing required field '{name}'.", entityId));
            return null;
        }
        if (prop.ValueKind == JsonValueKind.Null)
            return null;
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetDouble(out var value) || !double.IsFinite(value) || value < 0d)
        {
            issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Field '{name}' must be null or a non-negative finite number.", entityId));
            return null;
        }
        return value;
    }

    private static void ValidateVector3Field(JsonElement obj, string name, bool nullable, string? entityId, List<InspectionIssue> issues)
    {
        if (!obj.TryGetProperty(name, out var prop))
        {
            issues.Add(new InspectionIssue("REPORT_MISSING_FIELD", InspectionIssueSeverity.Error, $"Missing required field '{name}'.", entityId));
            return;
        }
        if (prop.ValueKind == JsonValueKind.Null)
        {
            if (!nullable)
                issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Field '{name}' must be a 3-element numeric array.", entityId));
            return;
        }
        if (prop.ValueKind != JsonValueKind.Array || prop.GetArrayLength() != 3)
        {
            issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Field '{name}' must be a 3-element numeric array.", entityId));
            return;
        }
        foreach (var el in prop.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out var v) || !double.IsFinite(v))
            {
                issues.Add(new InspectionIssue("REPORT_INVALID_NAVIGATION_ROUTE", InspectionIssueSeverity.Error, $"Field '{name}' must contain finite numbers.", entityId));
                return;
            }
        }
    }
}
