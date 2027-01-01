using Smoke.Extensions;
using Smoke.Mathematics;
using Smoke.Navigation;
using System.Numerics;
using System.Text.Json;

namespace Smoke.Inspection;

/// <summary>Opt-in checks on one immutable checkpoint. Distances are in metres.</summary>
public sealed partial class SpatialValidation
{
    private readonly SceneInspectionSnapshot _snapshot;
    private readonly List<InspectionIssue> _issues = [];
    private readonly HashSet<(string, string)> _pairs = [];
    private readonly SortedDictionary<string, int> _checks = new(StringComparer.Ordinal);
    private readonly bool _warningsAsErrors;
    private int _inconclusive;
    private int _skipped;
    private int _optionalMissing;
    private int _candidatesEvaluated;
    private int _pairsEvaluated;

    public int CandidatesEvaluated => _candidatesEvaluated;
    public int PairsEvaluated => _pairsEvaluated;

    public SpatialValidation(SceneInspectionSnapshot snapshot, bool warningsAsErrors = false)
    {
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        _warningsAsErrors = warningsAsErrors;
        if (snapshot.Status != InspectionStatus.Passed)
            _issues.Add(new("SPATIAL_INVALID_INPUT", InspectionIssueSeverity.Error, "Resolve inspection errors before validating this checkpoint."));
    }

    public IReadOnlyList<InspectionIssue> Issues => _issues
        .OrderBy(i => i.Code, StringComparer.Ordinal).ThenBy(i => i.EntityId, StringComparer.Ordinal)
        .ThenBy(i => i.Message, StringComparer.Ordinal).ToArray();

    public InspectionStatus Status
    {
        get
        {
            if (_issues.Exists(i => i.Severity == InspectionIssueSeverity.Error ||
                (_warningsAsErrors && i.Severity == InspectionIssueSeverity.Warning)))
                return InspectionStatus.Failed;
            return _checks.Values.Sum() == _optionalMissing ? InspectionStatus.Skipped : InspectionStatus.Passed;
        }
    }

    public bool Passed => Status == InspectionStatus.Passed;

    private void Count(string rule) => _checks[rule] = _checks.GetValueOrDefault(rule) + 1;
    private static InspectionDetail Number(string name, double value) => new(name, InspectionDetailValue.FromDouble(value));
    private static InspectionDetail Text(string name, string value) => new(name, InspectionDetailValue.FromString(value));
    private static void NonNegative(float value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        ArgumentOutOfRangeException.ThrowIfNotFinite(value);
    }

    private void Missing(string id, string reason, bool required, IReadOnlyList<InspectionDetail>? details = null)
    {
        if (required) _inconclusive++;
        else { _skipped++; _optionalMissing++; }
        _issues.Add(new("SPATIAL_INCONCLUSIVE", required ? InspectionIssueSeverity.Error : InspectionIssueSeverity.Info, reason, id, details));
    }

    /// <summary>Tests the intersection lengths of visual bounds, not a physical penetration depth.</summary>
    public void Overlap(string first, string second, float tolerance = 0, string? excludeReason = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(first);
        ArgumentException.ThrowIfNullOrWhiteSpace(second);
        NonNegative(tolerance);
        if (string.CompareOrdinal(first, second) > 0) (first, second) = (second, first);
        if (excludeReason is not null) ArgumentException.ThrowIfNullOrWhiteSpace(excludeReason);
        if (first == second || !_pairs.Add((first, second))) return;
        if (excludeReason is not null)
        {
            _skipped++;
            _issues.Add(new("SPATIAL_EXCLUDED", InspectionIssueSeverity.Info, $"Excluded {second}: {excludeReason}", first));
            return;
        }
        Count("overlap");
        if (!_snapshot.TryGetEntity(first, out var a) || a?.BoundsWorld is not { } left ||
            !_snapshot.TryGetEntity(second, out var b) || b?.BoundsWorld is not { } right)
        {
            Missing(first, $"Provide world bounds for {first} and {second}.", true);
            return;
        }
        CheckBoxes(first, left, second, right, tolerance, false);
    }

    /// <summary>Use actual axis-aligned collision boxes selected by the scenario, excluding triggers.</summary>
    public void Spawn(string id, BoundingBox3 volume, string obstacleId, BoundingBox3 collider, float tolerance = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(obstacleId);
        NonNegative(tolerance);
        if (id == obstacleId) return;
        Count("spawn");
        CheckBoxes(id, volume, obstacleId, collider, tolerance, true);
    }

    private void CheckBoxes(string id, BoundingBox3 a, string other, BoundingBox3 b, float tolerance, bool spawn)
    {
        var min = Vector3.Max(a.Min, b.Min);
        var max = Vector3.Min(a.Max, b.Max);
        var lengths = max - min;
        if (Math.Min(lengths.X, Math.Min(lengths.Y, lengths.Z)) <= tolerance) return;
        _issues.Add(new(spawn ? "SPATIAL_SPAWN_BLOCKED" : "SPATIAL_OVERLAP",
            spawn ? InspectionIssueSeverity.Error : InspectionIssueSeverity.Warning,
            spawn ? $"Spawn box intersects {other}." : $"Visual bounds intersect {other}. Verify collision geometry.", id,
            [Text("other", other), Number("tolerance", tolerance), new("min", InspectionDetailValue.FromVector3(min)),
             new("max", InspectionDetailValue.FromVector3(max)), new("lengths", InspectionDetailValue.FromVector3(lengths))]));
    }

    /// <summary>Check each specified support point independently against a sampled height.</summary>
    public void Ground(string id, Vector3 support, float? height, float gapLimit, float burialLimit, bool required = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        NonNegative(gapLimit);
        NonNegative(burialLimit);
        ArgumentOutOfRangeException.ThrowIfNotFinite(support.X);
        ArgumentOutOfRangeException.ThrowIfNotFinite(support.Y);
        ArgumentOutOfRangeException.ThrowIfNotFinite(support.Z);
        Count("ground");
        if (height is not float y) { Missing(id, "No ground sample at the support point.", required); return; }
        ArgumentOutOfRangeException.ThrowIfNotFinite(y);
        double gap = (double)support.Y - y;
        if (gap <= gapLimit && gap >= -burialLimit) return;
        _issues.Add(new(gap > 0 ? "SPATIAL_GROUND_GAP" : "SPATIAL_EMBEDDED", InspectionIssueSeverity.Error,
            FormattableString.Invariant($"Check support at {support} against height {y}."), id,
            [new("support", InspectionDetailValue.FromVector3(support)), Number("height", y), Number("gap", gap),
             Number("limit", gap > 0 ? gapLimit : burialLimit)]));
    }

    public void Clearance(string id, Vector2 opening, Vector2 agent, Vector2 totalMargin)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        NonNegative(opening.X); NonNegative(opening.Y);
        NonNegative(agent.X); NonNegative(agent.Y);
        NonNegative(totalMargin.X); NonNegative(totalMargin.Y);
        Count("clearance");
        var needed = agent + totalMargin;
        if (opening.X >= needed.X && opening.Y >= needed.Y) return;
        _issues.Add(new("SPATIAL_CLEARANCE", InspectionIssueSeverity.Error, "Opening is smaller than the agent plus margins.", id,
            [Number("width", opening.X), Number("height", opening.Y), Number("requiredWidth", needed.X), Number("requiredHeight", needed.Y)]));
    }

    public void Route(string id, NavMeshQuery? query, Vector3 start, Vector3 goal, float tolerance,
        bool required = true, NavMeshFilterConfig? filter = null) =>
        Route(id, query, start, goal, tolerance, maxWaypoints: 256, required, filter);

    public void Route(string id, NavMeshQuery? query, Vector3 start, Vector3 goal, float tolerance,
        int maxWaypoints, bool required = true, NavMeshFilterConfig? filter = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        NonNegative(tolerance);
        ArgumentOutOfRangeException.ThrowIfZero(tolerance);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxWaypoints);
        NonNegative(start.Length());
        NonNegative(goal.Length());
        Count("route");
        var route = NavigationInspectionProvider.QueryRoute(id, query, start, goal, tolerance, filter, maxWaypoints);
        EvaluateNavigationRoute(id, route, unreachableCode: "SPATIAL_UNREACHABLE", required: required);
    }

    private void EvaluateNavigationRoute(
        string id,
        NavigationRouteInspection route,
        string unreachableCode,
        bool required,
        IReadOnlyList<InspectionDetail>? extraDetails = null)
    {
        if (route.IsComplete)
            return;

        var details = BuildNavigationDetails(route, extraDetails);
        var reason = route.IncompletenessReason ?? "unknown";

        switch (route.Status)
        {
            case NavigationInspectionStatus.Unavailable:
                Missing(id, route.UnavailableReason ?? "Navigation query unavailable.", required, details);
                return;

            case NavigationInspectionStatus.EmptyWorld:
                Missing(id, route.UnavailableReason ?? "Navigation world has no walkable polygons.", required, details);
                return;

            case NavigationInspectionStatus.BudgetExhausted:
            case NavigationInspectionStatus.Truncated:
                _inconclusive++;
                _issues.Add(new(
                    "SPATIAL_INCONCLUSIVE",
                    InspectionIssueSeverity.Error,
                    $"Navigation result is inconclusive due to resource limit ({reason}).",
                    id,
                    details));
                return;

            case NavigationInspectionStatus.StartProjectionFailed:
            case NavigationInspectionStatus.GoalProjectionFailed:
                _issues.Add(new(
                    "SPATIAL_PROJECTION_FAILED",
                    InspectionIssueSeverity.Error,
                    $"Navigation projection failed ({reason}).",
                    id,
                    details));
                return;

            default:
                _issues.Add(new(
                    unreachableCode,
                    InspectionIssueSeverity.Error,
                    $"Navigation failed ({reason}).",
                    id,
                    details));
                return;
        }
    }

    private static List<InspectionDetail> BuildNavigationDetails(
        NavigationRouteInspection route,
        IReadOnlyList<InspectionDetail>? extraDetails)
    {
        var details = new List<InspectionDetail>(16 + (extraDetails?.Count ?? 0))
        {
            Text("navigationStatus", NavigationInspectionProvider.FormatInspectionStatus(route.Status)),
            Text("reason", route.IncompletenessReason ?? "complete"),
            new("planStatus", route.PlanStatus is { } ps
                ? InspectionDetailValue.FromString(NavigationInspectionProvider.FormatPlanStatus(ps))
                : InspectionDetailValue.Null),
            Text("planFlags", NavigationInspectionProvider.FormatPlanFlagsString(route.PlanFlags)),
            new("reachedGoalPolygon", InspectionDetailValue.FromBoolean(route.ReachedGoalPolygon)),
            new("containsTerminalPoint", InspectionDetailValue.FromBoolean(route.ContainsTerminalPoint)),
            Number("tolerance", route.ProjectionTolerance),
            new("waypointCount", InspectionDetailValue.FromInt64(route.WaypointCount)),
            new("maxWaypoints", InspectionDetailValue.FromInt64(route.MaxWaypoints)),
            new("visitedNodes", InspectionDetailValue.FromInt64(route.VisitedNodes)),
            new("start", InspectionDetailValue.FromVector3(route.Origin)),
            new("goal", InspectionDetailValue.FromVector3(route.Target))
        };

        if (route.ProjectedOrigin is { } projectedOrigin)
            details.Add(new("projectedStart", InspectionDetailValue.FromVector3(projectedOrigin)));
        if (route.ProjectedTarget is { } projectedTarget)
            details.Add(new("projectedGoal", InspectionDetailValue.FromVector3(projectedTarget)));
        if (route.OriginDeviation is { } originDev)
            details.Add(Number("originDeviation", originDev));
        if (route.TargetDeviation is { } targetDev)
            details.Add(Number("targetDeviation", targetDev));
        if (route.PartialPrefixLengthMeters is { } prefixLen)
            details.Add(Number("partialPrefixLengthMeters", prefixLen));

        if (extraDetails is not null)
        {
            for (var i = 0; i < extraDetails.Count; i++)
                details.Add(extraDetails[i]);
        }

        return details;
    }

    public string WriteToRunDirectory(string runDirectory)
    {
        var root = Path.GetFullPath(runDirectory);
        var scenario = _snapshot.Scenario;
        var checkpoint = _snapshot.Checkpoint;
        if (!InspectionArtifactPaths.IsSafePathSegment(scenario) || !InspectionArtifactPaths.IsSafePathSegment(checkpoint))
            throw new ArgumentException("Unsafe checkpoint path.");
        var dir = Directory.CreateDirectory(Path.Combine(root, scenario, checkpoint, "spatial"));
        var path = Path.Combine(dir.FullName, "spatial.json");
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        using var writer = new Utf8JsonWriter(file);
        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion", 1);
        writer.WriteString("kind", "spatial");
        writer.WriteString("scenario", scenario);
        writer.WriteString("checkpoint", checkpoint);
        if (_snapshot.FrameIndex is long frame) writer.WriteNumber("frameIndex", frame); else writer.WriteNull("frameIndex");
        if (_snapshot.SimulationStep is long step) writer.WriteNumber("simulationStep", step); else writer.WriteNull("simulationStep");
        writer.WriteString("status", Status.ToString().ToLowerInvariant());
        writer.WriteString("units", "m");
        writer.WriteNumber("skipped", _skipped);
        writer.WriteNumber("inconclusive", _inconclusive);
        if (_candidatesEvaluated > 0 || _pairsEvaluated > 0)
        {
            writer.WriteNumber("candidatesEvaluated", _candidatesEvaluated);
            writer.WriteNumber("pairsEvaluated", _pairsEvaluated);
        }
        writer.WriteStartObject("checks");
        foreach (var pair in _checks) writer.WriteNumber(pair.Key, pair.Value);
        writer.WriteEndObject();
        SceneInspectionJsonWriter.WriteIssues(writer, Issues);
        writer.WriteEndObject();
        return path;
    }
}
