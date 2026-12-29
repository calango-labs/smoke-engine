using Smoke.Mathematics;
using System.Numerics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Smoke.Inspection;

/// <summary>Trimming- and Native AOT-safe UTF-8 JSON serializer for <see cref="SceneInspectionSnapshot"/>.</summary>
public static class SceneInspectionJsonWriter
{
    public static byte[] ToUtf8Bytes(SceneInspectionSnapshot snapshot, bool indented = true)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = indented,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
            WriteTo(writer, snapshot);
        return stream.ToArray();
    }

    public static string ToJson(SceneInspectionSnapshot snapshot, bool indented = true) =>
        Encoding.UTF8.GetString(ToUtf8Bytes(snapshot, indented));

    public static void WriteToFile(SceneInspectionSnapshot snapshot, string filePath, bool indented = true)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var fullPath = Path.GetFullPath(filePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var payload = ToUtf8Bytes(snapshot, indented);
        var tempPath = $"{fullPath}.tmp.{Guid.NewGuid():N}";
        try
        {
            using (var file = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(payload);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup of temporary sibling file.
            }
            throw;
        }
    }

    public static string WriteToRunDirectory(SceneInspectionSnapshot snapshot, string runDirectory, bool indented = true)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var path = InspectionArtifactPaths.GetReportPath(runDirectory, snapshot.Scenario, snapshot.Checkpoint);
        WriteToFile(snapshot, path, indented);
        return path;
    }

    public static void WriteTo(Utf8JsonWriter writer, SceneInspectionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(snapshot);

        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion", snapshot.SchemaVersion);
        writer.WriteString("kind", snapshot.Kind);
        writer.WriteString("scenario", snapshot.Scenario);
        writer.WriteString("checkpoint", snapshot.Checkpoint);
        WriteNullableInt64(writer, "frameIndex", snapshot.FrameIndex);
        WriteNullableInt64(writer, "simulationStep", snapshot.SimulationStep);
        WriteNullableInt64(writer, "presentedFrameIndex", snapshot.PresentedFrameIndex);
        writer.WriteString("status", FormatStatus(snapshot.Status));

        WriteIssues(writer, snapshot.Issues);
        WriteCoordinateSpace(writer, snapshot.CoordinateSpace);

        writer.WriteStartObject("scene");
        writer.WriteBoolean("isSealed", snapshot.SceneIsSealed);
        writer.WriteString("captureMode", FormatCaptureMode(snapshot.CaptureMode));
        writer.WriteEndObject();

        WriteCounts(writer, snapshot.Counts);
        WriteCamera(writer, snapshot.Camera);
        WriteEntities(writer, snapshot.Entities);
        if (snapshot.Subsystems is { HasAny: true } subsystems)
            subsystems.WriteJson(writer);

        writer.WriteEndObject();
    }

    internal static void WriteIssues(Utf8JsonWriter writer, IReadOnlyList<InspectionIssue> issues)
    {
        writer.WriteStartArray("issues");
        for (var i = 0; i < issues.Count; i++)
        {
            var issue = issues[i];
            writer.WriteStartObject();
            writer.WriteString("code", issue.Code);
            writer.WriteString("severity", FormatSeverity(issue.Severity));
            writer.WriteString("message", issue.Message);
            if (issue.EntityId is null)
                writer.WriteNull("entityId");
            else
                writer.WriteString("entityId", issue.EntityId);

            writer.WriteStartObject("details");
            var details = issue.Details;
            for (var d = 0; d < details.Count; d++)
            {
                var detail = details[d];
                writer.WritePropertyName(detail.Key);
                WriteDetailValue(writer, detail.Value);
            }
            writer.WriteEndObject();

            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static void WriteDetailValue(Utf8JsonWriter writer, InspectionDetailValue value)
    {
        switch (value.Kind)
        {
            case InspectionDetailKind.Null:
                writer.WriteNullValue();
                break;
            case InspectionDetailKind.String:
                writer.WriteStringValue(value.StringValue);
                break;
            case InspectionDetailKind.Int64:
                writer.WriteNumberValue(value.Int64Value);
                break;
            case InspectionDetailKind.Double:
                if (!double.IsFinite(value.DoubleValue))
                    throw new InvalidOperationException("Inspection detail contains a non-finite double value.");
                writer.WriteNumberValue(value.DoubleValue == 0d ? 0d : value.DoubleValue);
                break;
            case InspectionDetailKind.Boolean:
                writer.WriteBooleanValue(value.BooleanValue);
                break;
            case InspectionDetailKind.Vector3:
                WriteVector3Value(writer, value.Vector3Value);
                break;
            default:
                throw new InvalidOperationException($"Unsupported inspection detail kind: {value.Kind}.");
        }
    }

    private static void WriteCoordinateSpace(Utf8JsonWriter writer, InspectionCoordinateSpace space)
    {
        writer.WriteStartObject("coordinateSpace");
        writer.WriteString("space", space.Space);
        writer.WriteString("handedness", space.Handedness);
        writer.WriteString("units", space.Units);
        writer.WriteStartObject("axes");
        writer.WriteString("right", space.RightAxis);
        writer.WriteString("up", space.UpAxis);
        writer.WriteString("forward", space.ForwardAxis);
        writer.WriteEndObject();
        writer.WriteString("clipDepthRange", space.ClipDepthRange);
        writer.WriteString("matrixConvention", space.MatrixConvention);
        writer.WriteEndObject();
    }

    private static void WriteCounts(Utf8JsonWriter writer, InspectionCounts counts)
    {
        writer.WriteStartObject("counts");
        writer.WriteNumber("totalEntities", counts.TotalEntities);
        writer.WriteNumber("reportedEntities", counts.ReportedEntities);
        writer.WriteNumber("visibleEntities", counts.VisibleEntities);
        writer.WriteNumber("hiddenEntities", counts.HiddenEntities);
        writer.WriteNumber("namedEntities", counts.NamedEntities);
        writer.WriteNumber("unnamedEntities", counts.UnnamedEntities);
        writer.WriteNumber("totalParts", counts.TotalParts);
        writer.WriteEndObject();
    }

    private static void WriteCamera(Utf8JsonWriter writer, CameraInspection? camera)
    {
        if (camera is null)
        {
            writer.WriteNull("camera");
            return;
        }

        writer.WriteStartObject("camera");
        WriteNullableVector3(writer, "position", camera.Position);
        WriteNullableVector3(writer, "target", camera.Target);
        WriteNullableVector3(writer, "up", camera.Up);
        WriteNullableVector3(writer, "forward", camera.Forward);
        WriteNullableVector3(writer, "right", camera.Right);

        writer.WriteStartObject("projection");
        writer.WriteString("type", camera.Projection.Type);
        WriteNullableFloat(writer, "verticalFovRadians", camera.Projection.VerticalFovRadians);
        WriteNullableFloat(writer, "nearPlane", camera.Projection.NearPlane);
        WriteNullableFloat(writer, "farPlane", camera.Projection.FarPlane);
        WriteNullableInt32(writer, "viewportWidth", camera.Projection.ViewportWidth);
        WriteNullableInt32(writer, "viewportHeight", camera.Projection.ViewportHeight);
        WriteNullableFloat(writer, "aspectRatio", camera.Projection.AspectRatio);
        writer.WriteEndObject();

        writer.WriteBoolean("frustumAvailable", camera.FrustumAvailable);
        WriteNullableString(writer, "frustumUnavailableReason", camera.FrustumUnavailableReason);
        writer.WriteEndObject();
    }

    private static void WriteEntities(Utf8JsonWriter writer, IReadOnlyList<EntityInspection> entities)
    {
        writer.WriteStartArray("entities");
        for (var i = 0; i < entities.Count; i++)
        {
            var entity = entities[i];
            writer.WriteStartObject();
            writer.WriteString("id", entity.Id);
            writer.WriteString("idKind", FormatIdKind(entity.IdKind));
            WriteNullableVector3(writer, "position", entity.Position);
            writer.WriteBoolean("visible", entity.Visible);
            WriteBounds(writer, "boundsWorld", entity.BoundsWorld);
            WriteNullableString(writer, "boundsUnavailableReason", entity.BoundsUnavailableReason);

            writer.WriteStartObject("visibility");
            writer.WriteBoolean("drawEnabled", entity.Visibility.DrawEnabled);
            writer.WriteString("frustumIntersection", FormatFrustumIntersection(entity.Visibility.FrustumIntersection));
            WriteNullableString(writer, "frustumUnavailableReason", entity.Visibility.FrustumUnavailableReason);
            writer.WriteString("occlusion", FormatOcclusion(entity.Visibility.Occlusion));
            writer.WriteString("occlusionReason", entity.Visibility.OcclusionReason);
            writer.WriteEndObject();

            writer.WriteNumber("partCount", entity.Parts.Count);
            writer.WriteStartArray("parts");
            for (var p = 0; p < entity.Parts.Count; p++)
            {
                var part = entity.Parts[p];
                writer.WriteStartObject();
                writer.WriteNumber("partIndex", part.PartIndex);
                writer.WriteString("role", part.Role);
                writer.WriteString("meshName", part.MeshName);
                writer.WritePropertyName("offset");
                WriteVector3Value(writer, part.Offset);
                WriteNullableVector3(writer, "worldPosition", part.WorldPosition);
                writer.WritePropertyName("scale");
                WriteVector3Value(writer, part.Scale);
                WriteBounds(writer, "boundsWorld", part.BoundsWorld);
                WriteNullableString(writer, "boundsUnavailableReason", part.BoundsUnavailableReason);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static void WriteBounds(Utf8JsonWriter writer, string propertyName, BoundingBox3? bounds)
    {
        if (bounds is not { } box)
        {
            writer.WriteNull(propertyName);
            return;
        }

        writer.WriteStartObject(propertyName);
        writer.WritePropertyName("min");
        WriteVector3Value(writer, box.Min);
        writer.WritePropertyName("max");
        WriteVector3Value(writer, box.Max);
        writer.WriteEndObject();
    }

    private static void WriteNullableVector3(Utf8JsonWriter writer, string propertyName, Vector3? value)
    {
        if (value is not { } vector)
        {
            writer.WriteNull(propertyName);
            return;
        }

        writer.WritePropertyName(propertyName);
        WriteVector3Value(writer, vector);
    }

    private static void WriteVector3Value(Utf8JsonWriter writer, Vector3 value)
    {
        writer.WriteStartArray();
        WriteFiniteFloatValue(writer, value.X);
        WriteFiniteFloatValue(writer, value.Y);
        WriteFiniteFloatValue(writer, value.Z);
        writer.WriteEndArray();
    }

    private static void WriteNullableFloat(Utf8JsonWriter writer, string propertyName, float? value)
    {
        if (value is not { } number)
        {
            writer.WriteNull(propertyName);
            return;
        }

        writer.WritePropertyName(propertyName);
        WriteFiniteFloatValue(writer, number);
    }

    private static void WriteFiniteFloatValue(Utf8JsonWriter writer, float value)
    {
        if (!float.IsFinite(value))
            throw new InvalidOperationException("Inspection snapshot contains a non-finite float value.");
        writer.WriteNumberValue(value == 0f ? 0f : value);
    }

    private static void WriteNullableInt32(Utf8JsonWriter writer, string propertyName, int? value)
    {
        if (value is { } number)
            writer.WriteNumber(propertyName, number);
        else
            writer.WriteNull(propertyName);
    }

    private static void WriteNullableInt64(Utf8JsonWriter writer, string propertyName, long? value)
    {
        if (value is { } number)
            writer.WriteNumber(propertyName, number);
        else
            writer.WriteNull(propertyName);
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string propertyName, string? value)
    {
        if (value is null)
            writer.WriteNull(propertyName);
        else
            writer.WriteString(propertyName, value);
    }

    private static string FormatStatus(InspectionStatus status) => status switch
    {
        InspectionStatus.Passed => "passed",
        InspectionStatus.Failed => "failed",
        InspectionStatus.Skipped => "skipped",
        InspectionStatus.Error => "error",
        _ => throw new InvalidOperationException($"Unsupported inspection status: {status}.")
    };

    private static string FormatSeverity(InspectionIssueSeverity severity) => severity switch
    {
        InspectionIssueSeverity.Info => "info",
        InspectionIssueSeverity.Warning => "warning",
        InspectionIssueSeverity.Error => "error",
        _ => throw new InvalidOperationException($"Unsupported issue severity: {severity}.")
    };

    private static string FormatCaptureMode(InspectionCaptureMode mode) => mode switch
    {
        InspectionCaptureMode.Full => "full",
        InspectionCaptureMode.Filtered => "filtered",
        _ => throw new InvalidOperationException($"Unsupported capture mode: {mode}.")
    };

    private static string FormatIdKind(EntityIdKind kind) => kind switch
    {
        EntityIdKind.Semantic => "semantic",
        EntityIdKind.Local => "local",
        _ => throw new InvalidOperationException($"Unsupported entity id kind: {kind}.")
    };

    private static string FormatFrustumIntersection(FrustumIntersection intersection) => intersection switch
    {
        FrustumIntersection.Unknown => "unknown",
        FrustumIntersection.Outside => "outside",
        FrustumIntersection.Partial => "partial",
        FrustumIntersection.Inside => "inside",
        _ => throw new InvalidOperationException($"Unsupported frustum intersection: {intersection}.")
    };

    private static string FormatOcclusion(OcclusionStatus occlusion) => occlusion switch
    {
        OcclusionStatus.Unknown => "unknown",
        _ => throw new InvalidOperationException($"Unsupported occlusion status: {occlusion}.")
    };
}
