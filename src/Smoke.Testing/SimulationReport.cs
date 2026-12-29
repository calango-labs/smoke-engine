using Smoke.Core;
using Smoke.Extensions;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace Smoke.Testing;

public enum SimulationReportStatus
{
    Passed,
    Failed,
    Skipped,
    Error
}

public enum SimulationIssueSeverity
{
    Info,
    Warning,
    Error
}

public enum SimulationCommandCategory
{
    Simulation,
    Window
}

public enum SimulationDetailKind : byte
{
    Null = 0,
    Boolean = 1,
    Int64 = 2,
    UInt64 = 3,
    Double = 4,
    String = 5,
    Vector3 = 6
}

/// <summary>Trim-safe typed value for structured issue details in <c>simulation.json</c>.</summary>
public readonly struct SimulationDetailValue
{
    private readonly long _int64;
    private readonly ulong _uint64;
    private readonly double _double;
    private readonly string? _string;
    private readonly Vector3 _vector3;

    private SimulationDetailValue(SimulationDetailKind kind, long int64 = 0, ulong uint64 = 0, double dbl = 0, string? str = null, Vector3 vec = default)
    {
        Kind = kind;
        _int64 = int64;
        _uint64 = uint64;
        _double = dbl;
        _string = str;
        _vector3 = vec;
    }

    public SimulationDetailKind Kind { get; }

    public static SimulationDetailValue Null => new(SimulationDetailKind.Null);
    public static SimulationDetailValue FromBool(bool value) => new(SimulationDetailKind.Boolean, int64: value ? 1L : 0L);
    public static SimulationDetailValue FromInt64(long value) => new(SimulationDetailKind.Int64, int64: value);
    public static SimulationDetailValue FromUInt64(ulong value) => new(SimulationDetailKind.UInt64, uint64: value);

    public static SimulationDetailValue FromDouble(double value)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(value);
        return new(SimulationDetailKind.Double, dbl: value);
    }

    public static SimulationDetailValue FromString(string? value) =>
        value is null ? Null : new(SimulationDetailKind.String, str: value);

    public static SimulationDetailValue FromVector3(Vector3 value)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(value);
        return new(SimulationDetailKind.Vector3, vec: value);
    }

    internal void WriteValue(Utf8JsonWriter writer)
    {
        switch (Kind)
        {
            case SimulationDetailKind.Null:
                writer.WriteNullValue();
                break;
            case SimulationDetailKind.Boolean:
                writer.WriteBooleanValue(_int64 != 0);
                break;
            case SimulationDetailKind.Int64:
                writer.WriteNumberValue(_int64);
                break;
            case SimulationDetailKind.UInt64:
                writer.WriteNumberValue(_uint64);
                break;
            case SimulationDetailKind.Double:
                writer.WriteNumberValue(_double);
                break;
            case SimulationDetailKind.String:
                writer.WriteStringValue(_string);
                break;
            case SimulationDetailKind.Vector3:
                writer.WriteStartArray();
                writer.WriteNumberValue(_vector3.X);
                writer.WriteNumberValue(_vector3.Y);
                writer.WriteNumberValue(_vector3.Z);
                writer.WriteEndArray();
                break;
        }
    }
}

/// <summary>Structured issue emitted into <c>simulation.json</c>.</summary>
public sealed record SimulationIssue(
    string Code,
    SimulationIssueSeverity Severity,
    string Message,
    string? EntityId = null,
    IReadOnlyDictionary<string, SimulationDetailValue>? Details = null);

/// <summary>Bounded command record captured inside a <see cref="GameTestSession{TGame}"/>.</summary>
public sealed record SimulationCommandRecord(
    long Sequence,
    SimulationCommandCategory Category,
    string Name,
    ulong FrameIndex,
    ulong SimulationStep,
    Vector3? Vector = null,
    string? Argument = null);

public sealed record SimulationTimingSummary(
    double FixedStepSeconds,
    double RequestedSeconds,
    double SimulatedSeconds,
    double DiscardedSeconds,
    double AccumulatedSeconds,
    double TotalRenderSeconds,
    bool IsPaused);

public sealed record SimulationHistorySummary(
    bool Enabled,
    int MaxEntries,
    int RecordedCount,
    int DroppedCount);

/// <summary>
/// Interop contract v1 report (<c>kind: "simulation"</c>) exported on demand to <c>simulation.json</c>
/// using reflection-free UTF-8 JSON serialization.
/// </summary>
public sealed record SimulationReport(
    int SchemaVersion,
    string Kind,
    string Scenario,
    string Checkpoint,
    ulong? FrameIndex,
    ulong? SimulationStep,
    SimulationReportStatus Status,
    string Phase,
    SimulationTimingSummary? Timing,
    SimulationHistorySummary? History,
    IReadOnlyList<SimulationCommandRecord> Commands,
    SimulationIssue? FirstDivergence,
    IReadOnlyList<SimulationIssue> Issues)
{
    public const int CurrentSchemaVersion = 1;
    public const string SimulationKind = "simulation";

    /// <summary>Optional deterministic seed used to reproduce the scenario.</summary>
    public int? Seed { get; init; }

    /// <summary>Optional scenario parameters used to reproduce the run.</summary>
    public IReadOnlyDictionary<string, string>? Parameters { get; init; }

    public static SimulationReport FromLoadFailure(
        string scenario,
        string checkpoint,
        Exception exception,
        bool canceled = false)
    {
        SimulationArtifactPath.ValidateSegment(scenario, nameof(scenario));
        SimulationArtifactPath.ValidateSegment(checkpoint, nameof(checkpoint));
        ArgumentNullException.ThrowIfNull(exception);

        var code = canceled || exception is OperationCanceledException
            ? "game_load_canceled"
            : "game_load_failed";
        var details = new Dictionary<string, SimulationDetailValue>(StringComparer.Ordinal)
        {
            ["exceptionType"] = SimulationDetailValue.FromString(exception.GetType().FullName ?? exception.GetType().Name),
            ["phase"] = SimulationDetailValue.FromString("load")
        };
        var issue = new SimulationIssue(
            Code: code,
            Severity: SimulationIssueSeverity.Error,
            Message: exception.Message,
            EntityId: null,
            Details: details);

        return new SimulationReport(
            SchemaVersion: CurrentSchemaVersion,
            Kind: SimulationKind,
            Scenario: scenario,
            Checkpoint: checkpoint,
            FrameIndex: null,
            SimulationStep: null,
            Status: SimulationReportStatus.Error,
            Phase: "load",
            Timing: null,
            History: null,
            Commands: [],
            FirstDivergence: null,
            Issues: [issue]);
    }

    public void WriteUtf8Json(Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion", SchemaVersion);
        writer.WriteString("kind", Kind);
        writer.WriteString("scenario", Scenario);
        writer.WriteString("checkpoint", Checkpoint);

        if (FrameIndex is { } frameIndex)
            writer.WriteNumber("frameIndex", frameIndex);
        else
            writer.WriteNull("frameIndex");

        if (SimulationStep is { } simulationStep)
            writer.WriteNumber("simulationStep", simulationStep);
        else
            writer.WriteNull("simulationStep");

        writer.WriteString("status", FormatStatus(Status));
        writer.WriteString("phase", Phase);

        if (Seed is { } seed)
            writer.WriteNumber("seed", seed);

        if (Parameters is { Count: > 0 } parameters)
        {
            writer.WritePropertyName("parameters");
            writer.WriteStartObject();
            var paramKeys = new string[parameters.Count];
            var pIdx = 0;
            foreach (var key in parameters.Keys)
                paramKeys[pIdx++] = key;
            Array.Sort(paramKeys, StringComparer.Ordinal);
            for (var i = 0; i < paramKeys.Length; i++)
                writer.WriteString(paramKeys[i], parameters[paramKeys[i]]);
            writer.WriteEndObject();
        }

        if (Timing is { } timing)
        {
            writer.WritePropertyName("timing");
            writer.WriteStartObject();
            WriteFiniteNumber(writer, "fixedStepSeconds", timing.FixedStepSeconds);
            WriteFiniteNumber(writer, "requestedSeconds", timing.RequestedSeconds);
            WriteFiniteNumber(writer, "simulatedSeconds", timing.SimulatedSeconds);
            WriteFiniteNumber(writer, "discardedSeconds", timing.DiscardedSeconds);
            WriteFiniteNumber(writer, "accumulatedSeconds", timing.AccumulatedSeconds);
            WriteFiniteNumber(writer, "totalRenderSeconds", timing.TotalRenderSeconds);
            writer.WriteBoolean("isPaused", timing.IsPaused);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("timing");
        }

        if (History is { } history)
        {
            writer.WritePropertyName("history");
            writer.WriteStartObject();
            writer.WriteBoolean("enabled", history.Enabled);
            writer.WriteNumber("maxEntries", history.MaxEntries);
            writer.WriteNumber("recordedCount", history.RecordedCount);
            writer.WriteNumber("droppedCount", history.DroppedCount);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("history");
        }

        writer.WritePropertyName("commands");
        writer.WriteStartArray();
        for (var i = 0; i < Commands.Count; i++)
        {
            var command = Commands[i];
            writer.WriteStartObject();
            writer.WriteNumber("sequence", command.Sequence);
            writer.WriteString("category", FormatCategory(command.Category));
            writer.WriteString("name", command.Name);
            writer.WriteNumber("frameIndex", command.FrameIndex);
            writer.WriteNumber("simulationStep", command.SimulationStep);
            if (command.Vector is { } vec)
            {
                ArgumentOutOfRangeException.ThrowIfNotFinite(vec);
                writer.WritePropertyName("vector");
                writer.WriteStartArray();
                writer.WriteNumberValue(vec.X);
                writer.WriteNumberValue(vec.Y);
                writer.WriteNumberValue(vec.Z);
                writer.WriteEndArray();
            }
            if (command.Argument is not null)
                writer.WriteString("argument", command.Argument);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        if (FirstDivergence is { } divergence)
        {
            writer.WritePropertyName("firstDivergence");
            WriteIssue(writer, divergence);
        }
        else
        {
            writer.WriteNull("firstDivergence");
        }

        writer.WritePropertyName("issues");
        writer.WriteStartArray();
        for (var i = 0; i < Issues.Count; i++)
            WriteIssue(writer, Issues[i]);
        writer.WriteEndArray();

        writer.WriteEndObject();
    }

    public string ToJsonString(bool indented = true)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = indented }))
            WriteUtf8Json(writer);
        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    public Task WriteToFileAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return AtomicFile.ReplaceAsync(
            path,
            async (stream, token) =>
            {
                await using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
                WriteUtf8Json(writer);
                await writer.FlushAsync(token).ConfigureAwait(false);
            },
            tempPrefix: ".simulation-",
            cancellationToken: cancellationToken);
    }

    public async Task<string> WriteToRunDirectoryAsync(string runDirectory, CancellationToken cancellationToken = default)
    {
        var path = SimulationArtifactPath.Resolve(runDirectory, Scenario, Checkpoint);
        await WriteToFileAsync(path, cancellationToken).ConfigureAwait(false);
        return path;
    }

    public async Task<(bool Succeeded, string? Path, Exception? Error)> TryWriteToRunDirectoryAsync(
        string runDirectory,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var path = await WriteToRunDirectoryAsync(runDirectory, cancellationToken).ConfigureAwait(false);
            return (true, path, null);
        }
        catch (Exception ex)
        {
            return (false, null, ex);
        }
    }

    private static void WriteIssue(Utf8JsonWriter writer, SimulationIssue issue)
    {
        writer.WriteStartObject();
        writer.WriteString("code", issue.Code);
        writer.WriteString("severity", FormatSeverity(issue.Severity));
        writer.WriteString("message", issue.Message);
        if (issue.EntityId is not null)
            writer.WriteString("entityId", issue.EntityId);
        writer.WritePropertyName("details");
        writer.WriteStartObject();
        if (issue.Details is { Count: > 0 } details)
        {
            var keys = new string[details.Count];
            var idx = 0;
            foreach (var key in details.Keys)
                keys[idx++] = key;
            Array.Sort(keys, StringComparer.Ordinal);
            for (var i = 0; i < keys.Length; i++)
            {
                var key = keys[i];
                writer.WritePropertyName(key);
                details[key].WriteValue(writer);
            }
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteFiniteNumber(Utf8JsonWriter writer, string propertyName, double value)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(value, propertyName);
        writer.WriteNumber(propertyName, value);
    }

    private static string FormatStatus(SimulationReportStatus status) => status switch
    {
        SimulationReportStatus.Passed => "passed",
        SimulationReportStatus.Failed => "failed",
        SimulationReportStatus.Skipped => "skipped",
        SimulationReportStatus.Error => "error",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unsupported report status.")
    };

    private static string FormatSeverity(SimulationIssueSeverity severity) => severity switch
    {
        SimulationIssueSeverity.Info => "info",
        SimulationIssueSeverity.Warning => "warning",
        SimulationIssueSeverity.Error => "error",
        _ => throw new ArgumentOutOfRangeException(nameof(severity), severity, "Unsupported issue severity.")
    };

    private static string FormatCategory(SimulationCommandCategory category) => category switch
    {
        SimulationCommandCategory.Simulation => "simulation",
        SimulationCommandCategory.Window => "window",
        _ => throw new ArgumentOutOfRangeException(nameof(category), category, "Unsupported command category.")
    };
}
