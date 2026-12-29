using Smoke.Graphics.Abstractions;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Smoke.Platform.Tests.VisualTesting;

/// <summary>Safe path-segment rules matching the interoperability contract v1 directory convention.</summary>
public static class VisualPathRules
{
    private const int MaxSegmentLength = 64;

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "con", "prn", "aux", "nul",
        "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
        "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9"
    };

    public static string ValidateSegment(string segment, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(segment, paramName);
        if (segment.Length > MaxSegmentLength)
            throw new ArgumentException($"Path segment '{segment}' exceeds {MaxSegmentLength} characters.", paramName);
        if (segment.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException($"Path segment '{segment}' cannot contain '..'.", paramName);
        if (segment.EndsWith('.'))
            throw new ArgumentException($"Path segment '{segment}' cannot end with '.'.", paramName);

        var first = segment[0];
        if (!IsLowerAsciiLetterOrDigit(first))
            throw new ArgumentException($"Path segment '{segment}' must start with a lowercase ASCII letter or digit.", paramName);

        for (var i = 1; i < segment.Length; i++)
        {
            var ch = segment[i];
            if (!IsLowerAsciiLetterOrDigit(ch) && ch is not ('.' or '_' or '-'))
                throw new ArgumentException($"Path segment '{segment}' contains disallowed character '{ch}'. Use [a-z0-9._-].", paramName);
        }

        var stem = segment.Split('.')[0];
        if (ReservedDeviceNames.Contains(stem))
            throw new ArgumentException($"Path segment '{segment}' uses a reserved OS device name.", paramName);

        return segment;
    }

    public static string SanitizeSegment(string value, string fallback = "unknown")
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;

        var builder = new StringBuilder(Math.Min(value.Length, MaxSegmentLength));
        var lastWasDash = false;
        foreach (var raw in value)
        {
            var ch = char.ToLowerInvariant(raw);
            if (IsLowerAsciiLetterOrDigit(ch))
            {
                builder.Append(ch);
                lastWasDash = false;
            }
            else if (builder.Length > 0 && !lastWasDash)
            {
                builder.Append('-');
                lastWasDash = true;
            }
            if (builder.Length >= MaxSegmentLength)
                break;
        }

        while (builder.Length > 0 && builder[^1] is '-' or '.')
            builder.Length--;

        if (builder.Length == 0)
            return fallback;

        var result = builder.ToString();
        var stem = result.Split('.')[0];
        return ReservedDeviceNames.Contains(stem) ? fallback : result;
    }

    public static string GetPartDirectory(string runRoot, string scenario, string checkpoint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runRoot);
        ValidateSegment(scenario, nameof(scenario));
        ValidateSegment(checkpoint, nameof(checkpoint));
        return Path.Combine(Path.GetFullPath(runRoot), scenario, checkpoint, "visual");
    }

    public static string ToRelativePortablePath(string baseDirectory, string targetPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        return Path.GetRelativePath(Path.GetFullPath(baseDirectory), Path.GetFullPath(targetPath)).Replace('\\', '/');
    }

    private static bool IsLowerAsciiLetterOrDigit(char ch) =>
        ch is (>= 'a' and <= 'z') or (>= '0' and <= '9');
}

/// <summary>Structured issue item following interoperability contract v1.</summary>
public sealed record VisualIssue(
    string Code,
    string Severity,
    string Message,
    string? EntityId = null,
    IReadOnlyDictionary<string, string>? Details = null);

/// <summary>Temporal rendering settings recorded alongside visual captures for repeatability audits.</summary>
public sealed record VisualTemporalStabilizationInfo(
    bool TemporalAntiAliasingEnabled,
    bool AutoExposureEnabled,
    bool DynamicRenderScaleEnabled,
    bool AsyncPipelineCompilationEnabled,
    float CloudCoverage,
    float MotionBlurSeconds);

/// <summary>Capture environment metadata distinguishing GPU, driver, surface format, and configuration.</summary>
public sealed record VisualCaptureMetadata(
    string Backend,
    string DeviceName,
    string? ApiVersion,
    bool? IsDiscrete,
    uint? VendorId,
    uint? DeviceId,
    uint? DriverVersion,
    string? SurfaceFormat,
    TextureColorSpace ColorSpace,
    VisualImageOrientation Orientation,
    TexturePixelFormat PixelFormat,
    int Width,
    int Height,
    string Preset,
    int Seed,
    int WarmupFrames,
    VisualTemporalStabilizationInfo? TemporalStabilization = null);

/// <summary>Reference image metadata recorded in <c>visual.json</c>.</summary>
public sealed record VisualReferenceMetadata(
    string ProfileKey,
    string? RelativePath,
    bool Exists,
    int? Width,
    int? Height,
    string? Sha256);

/// <summary>Relative artifact paths written inside the part output directory.</summary>
public sealed record VisualArtifactsMetadata(
    string Report,
    string? Actual,
    string? Diff,
    string? Reference);

/// <summary>Interoperability contract v1 report document written to <c>visual.json</c>.</summary>
public sealed record VisualReportDocument
{
    public const int CurrentSchemaVersion = 1;
    public const string VisualKind = "visual";

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public string Kind { get; init; } = VisualKind;
    public required string Scenario { get; init; }
    public required string Checkpoint { get; init; }
    public int? FrameIndex { get; init; }
    public int? SimulationStep { get; init; }
    public ulong? PresentedFrameIndex { get; init; }
    public required string Status { get; init; }
    public IReadOnlyList<VisualIssue> Issues { get; init; } = [];
    public string Mode { get; init; } = "compare";
    public string? View { get; init; }
    public VisualCaptureMetadata? Capture { get; init; }
    public VisualReferenceMetadata? Reference { get; init; }
    public VisualComparisonOptions? Tolerances { get; init; }
    public VisualComparisonMetrics? Metrics { get; init; }
    public required VisualArtifactsMetadata Artifacts { get; init; }
}

/// <summary>Reflection-free UTF-8 JSON writer for <see cref="VisualReportDocument"/>.</summary>
public static class VisualReportWriter
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        SkipValidation = false
    };

    public static byte[] SerializeUtf8(VisualReportDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        ValidateStatus(document.Status);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", document.SchemaVersion);
            writer.WriteString("kind", document.Kind);
            writer.WriteString("scenario", document.Scenario);
            writer.WriteString("checkpoint", document.Checkpoint);
            WriteNullableInt32(writer, "frameIndex", document.FrameIndex);
            WriteNullableInt32(writer, "simulationStep", document.SimulationStep);
            WriteNullableUInt64(writer, "presentedFrameIndex", document.PresentedFrameIndex);
            writer.WriteString("status", document.Status);

            writer.WriteStartArray("issues");
            foreach (var issue in document.Issues)
            {
                writer.WriteStartObject();
                writer.WriteString("code", issue.Code);
                writer.WriteString("severity", issue.Severity);
                writer.WriteString("message", issue.Message);
                if (issue.EntityId is not null)
                    writer.WriteString("entityId", issue.EntityId);
                if (issue.Details is { Count: > 0 })
                {
                    writer.WriteStartObject("details");
                    foreach (var pair in issue.Details.OrderBy(static p => p.Key, StringComparer.Ordinal))
                        writer.WriteString(pair.Key, pair.Value);
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteString("mode", document.Mode);
            if (document.View is not null)
                writer.WriteString("view", document.View);

            if (document.Capture is { } capture)
                WriteCapture(writer, capture);

            if (document.Reference is { } reference)
                WriteReference(writer, reference);

            if (document.Tolerances is { } tolerances)
                WriteTolerances(writer, tolerances);

            if (document.Metrics is { } metrics)
                WriteMetrics(writer, metrics);

            writer.WriteStartObject("artifacts");
            writer.WriteString("report", document.Artifacts.Report);
            WriteNullableString(writer, "actual", document.Artifacts.Actual);
            WriteNullableString(writer, "diff", document.Artifacts.Diff);
            WriteNullableString(writer, "reference", document.Artifacts.Reference);
            writer.WriteEndObject();

            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    public static void WriteToFileAtomic(string filePath, VisualReportDocument document)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var fullPath = Path.GetFullPath(filePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var bytes = SerializeUtf8(document);
        var tempPath = $"{fullPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            throw;
        }
    }

    private static void WriteCapture(Utf8JsonWriter writer, VisualCaptureMetadata capture)
    {
        writer.WriteStartObject("capture");
        writer.WriteString("backend", capture.Backend);
        writer.WriteString("deviceName", capture.DeviceName);
        WriteNullableString(writer, "apiVersion", capture.ApiVersion);
        WriteNullableBoolean(writer, "isDiscrete", capture.IsDiscrete);
        WriteNullableUInt32(writer, "vendorId", capture.VendorId);
        WriteNullableUInt32(writer, "deviceId", capture.DeviceId);
        WriteNullableUInt32(writer, "driverVersion", capture.DriverVersion);
        WriteNullableString(writer, "surfaceFormat", capture.SurfaceFormat);
        writer.WriteString("colorSpace", capture.ColorSpace.ToString());
        writer.WriteString("orientation", capture.Orientation.ToString());
        writer.WriteString("pixelFormat", capture.PixelFormat.ToString());
        writer.WriteNumber("width", capture.Width);
        writer.WriteNumber("height", capture.Height);
        writer.WriteString("preset", capture.Preset);
        writer.WriteNumber("seed", capture.Seed);
        writer.WriteNumber("warmupFrames", capture.WarmupFrames);
        if (capture.TemporalStabilization is { } temporal)
        {
            writer.WriteStartObject("temporalStabilization");
            writer.WriteBoolean("temporalAntiAliasingEnabled", temporal.TemporalAntiAliasingEnabled);
            writer.WriteBoolean("autoExposureEnabled", temporal.AutoExposureEnabled);
            writer.WriteBoolean("dynamicRenderScaleEnabled", temporal.DynamicRenderScaleEnabled);
            writer.WriteBoolean("asyncPipelineCompilationEnabled", temporal.AsyncPipelineCompilationEnabled);
            writer.WriteNumber("cloudCoverage", EnsureFinite(temporal.CloudCoverage, "cloudCoverage"));
            writer.WriteNumber("motionBlurSeconds", EnsureFinite(temporal.MotionBlurSeconds, "motionBlurSeconds"));
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }

    private static void WriteReference(Utf8JsonWriter writer, VisualReferenceMetadata reference)
    {
        writer.WriteStartObject("reference");
        writer.WriteString("profileKey", reference.ProfileKey);
        WriteNullableString(writer, "relativePath", reference.RelativePath);
        writer.WriteBoolean("exists", reference.Exists);
        WriteNullableInt32(writer, "width", reference.Width);
        WriteNullableInt32(writer, "height", reference.Height);
        WriteNullableString(writer, "sha256", reference.Sha256);
        writer.WriteEndObject();
    }

    private static void WriteTolerances(Utf8JsonWriter writer, VisualComparisonOptions tolerances)
    {
        writer.WriteStartObject("tolerances");
        writer.WriteNumber("channelTolerance", tolerances.ChannelTolerance);
        writer.WriteNumber("maxDivergentFraction", EnsureFinite(tolerances.MaxDivergentFraction, "maxDivergentFraction"));
        writer.WriteString("alphaMode", tolerances.AlphaMode.ToString());
        writer.WriteStartArray("masks");
        foreach (var mask in tolerances.Masks)
        {
            writer.WriteStartObject();
            writer.WriteNumber("x", mask.X);
            writer.WriteNumber("y", mask.Y);
            writer.WriteNumber("width", mask.Width);
            writer.WriteNumber("height", mask.Height);
            writer.WriteString("reason", mask.Reason);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteMetrics(Utf8JsonWriter writer, VisualComparisonMetrics metrics)
    {
        writer.WriteStartObject("metrics");
        writer.WriteNumber("totalPixels", metrics.TotalPixels);
        writer.WriteNumber("maskedPixels", metrics.MaskedPixels);
        writer.WriteNumber("validPixels", metrics.ValidPixels);
        writer.WriteNumber("divergentPixels", metrics.DivergentPixels);
        writer.WriteNumber("divergentFraction", EnsureFinite(metrics.DivergentFraction, "divergentFraction"));
        writer.WriteNumber("maxChannelError", metrics.MaxChannelError);
        writer.WriteNumber("meanChannelError", EnsureFinite(metrics.MeanChannelError, "meanChannelError"));
        if (metrics.DiffBounds is { } bounds)
        {
            writer.WriteStartObject("diffBounds");
            writer.WriteNumber("x", bounds.X);
            writer.WriteNumber("y", bounds.Y);
            writer.WriteNumber("width", bounds.Width);
            writer.WriteNumber("height", bounds.Height);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("diffBounds");
        }
        writer.WriteEndObject();
    }

    private static void ValidateStatus(string status)
    {
        if (status is not ("passed" or "failed" or "skipped" or "error"))
            throw new ArgumentException($"Invalid visual report status '{status}'. Expected passed, failed, skipped, or error.", nameof(status));
    }

    private static double EnsureFinite(double value, string fieldName)
    {
        if (!double.IsFinite(value))
            throw new ArgumentOutOfRangeException(fieldName, value, $"Report field '{fieldName}' must be finite.");
        return value;
    }

    private static float EnsureFinite(float value, string fieldName)
    {
        if (!float.IsFinite(value))
            throw new ArgumentOutOfRangeException(fieldName, value, $"Report field '{fieldName}' must be finite.");
        return value;
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string propertyName, string? value)
    {
        if (value is null) writer.WriteNull(propertyName);
        else writer.WriteString(propertyName, value);
    }

    private static void WriteNullableInt32(Utf8JsonWriter writer, string propertyName, int? value)
    {
        if (value is { } v) writer.WriteNumber(propertyName, v);
        else writer.WriteNull(propertyName);
    }

    private static void WriteNullableUInt32(Utf8JsonWriter writer, string propertyName, uint? value)
    {
        if (value is { } v) writer.WriteNumber(propertyName, v);
        else writer.WriteNull(propertyName);
    }

    private static void WriteNullableUInt64(Utf8JsonWriter writer, string propertyName, ulong? value)
    {
        if (value is { } v) writer.WriteNumber(propertyName, v);
        else writer.WriteNull(propertyName);
    }

    private static void WriteNullableBoolean(Utf8JsonWriter writer, string propertyName, bool? value)
    {
        if (value is { } v) writer.WriteBoolean(propertyName, v);
        else writer.WriteNull(propertyName);
    }
}

/// <summary>Separates visual reference PNGs by configuration and requires explicit promotion.</summary>
public static class VisualReferenceStore
{
    public static string GetProfileKey(string backend, string preset, int width, int height)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        var safeBackend = VisualPathRules.SanitizeSegment(backend, "backend");
        var safePreset = VisualPathRules.SanitizeSegment(preset, "default");
        return VisualPathRules.SanitizeSegment($"{safeBackend}-{safePreset}-{width}x{height}", "profile");
    }

    public static string GetReferencePath(string referencesRoot, string scenario, string checkpoint, string profileKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(referencesRoot);
        VisualPathRules.ValidateSegment(scenario, nameof(scenario));
        VisualPathRules.ValidateSegment(checkpoint, nameof(checkpoint));
        VisualPathRules.ValidateSegment(profileKey, nameof(profileKey));
        return Path.Combine(Path.GetFullPath(referencesRoot), scenario, checkpoint, $"{profileKey}.png");
    }

    public static string ComputeSha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static void PromoteCandidate(string candidatePngPath, string approvedReferencePath, bool overwriteApproved = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidatePngPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(approvedReferencePath);

        var fullCandidate = Path.GetFullPath(candidatePngPath);
        var fullReference = Path.GetFullPath(approvedReferencePath);
        if (!File.Exists(fullCandidate))
            throw new FileNotFoundException("Candidate PNG does not exist.", fullCandidate);
        if (!overwriteApproved && File.Exists(fullReference))
            throw new IOException($"Approved reference '{fullReference}' already exists. Pass overwriteApproved=true after explicit visual review.");

        // Validate candidate integrity before promoting.
        var candidateBytes = File.ReadAllBytes(fullCandidate);
        _ = VisualPngCodec.Decode(candidateBytes, Path.GetFileName(fullCandidate));

        var directory = Path.GetDirectoryName(fullReference);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tempPath = $"{fullReference}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(candidateBytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tempPath, fullReference, overwrite: overwriteApproved);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            throw;
        }
    }
}

/// <summary>Result bundle produced by <see cref="VisualEvaluationRunner.Evaluate"/>.</summary>
public sealed record VisualEvaluationOutcome(
    VisualReportDocument Report,
    string ReportPath,
    string ActualPath,
    string? DiffPath);

/// <summary>Writes <c>actual.png</c>, <c>diff.png</c>, and <c>visual.json</c> without ever overwriting approved references.</summary>
public static class VisualEvaluationRunner
{
    public const string ReferenceMissingCode = "VISUAL_REFERENCE_MISSING";
    public const string InvalidPngCode = "VISUAL_INVALID_PNG";
    public const string InvalidConfigCode = "VISUAL_INVALID_CONFIG";
    public const string WriteFailedCode = "VISUAL_WRITE_FAILED";

    public static VisualEvaluationOutcome Evaluate(
        string runRoot,
        string scenario,
        string checkpoint,
        VisualImageBuffer actualImage,
        string referencePath,
        string profileKey,
        VisualComparisonOptions options,
        VisualCaptureMetadata capture,
        int? frameIndex,
        int? simulationStep,
        ulong? presentedFrameIndex,
        string view,
        bool candidateMode = false)
    {
        ArgumentNullException.ThrowIfNull(actualImage);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentException.ThrowIfNullOrWhiteSpace(referencePath);
        VisualPathRules.ValidateSegment(profileKey, nameof(profileKey));

        var partDir = VisualPathRules.GetPartDirectory(runRoot, scenario, checkpoint);
        Directory.CreateDirectory(partDir);
        var actualPath = Path.Combine(partDir, "actual.png");
        var diffPath = Path.Combine(partDir, "diff.png");
        var reportPath = Path.Combine(partDir, "visual.json");
        var fullReferencePath = Path.GetFullPath(referencePath);
        var referenceRelative = VisualPathRules.ToRelativePortablePath(partDir, fullReferencePath);

        if (fullReferencePath.Equals(actualPath, StringComparison.OrdinalIgnoreCase) ||
            fullReferencePath.Equals(diffPath, StringComparison.OrdinalIgnoreCase) ||
            fullReferencePath.Equals(reportPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The approved reference cannot be a run output.", nameof(referencePath));

        if (File.Exists(diffPath))
            File.Delete(diffPath);

        VisualPngCodec.SaveToFileAtomic(actualPath, actualImage);

        var referenceExists = File.Exists(fullReferencePath);
        if (candidateMode)
        {
            VisualReferenceMetadata refMeta;
            if (referenceExists)
            {
                var refBytes = File.ReadAllBytes(fullReferencePath);
                var refHash = VisualReferenceStore.ComputeSha256Hex(refBytes);
                refMeta = new VisualReferenceMetadata(profileKey, referenceRelative, true, null, null, refHash);
            }
            else
            {
                refMeta = new VisualReferenceMetadata(profileKey, referenceRelative, false, null, null, null);
            }

            var candidateReport = new VisualReportDocument
            {
                Scenario = scenario,
                Checkpoint = checkpoint,
                FrameIndex = frameIndex,
                SimulationStep = simulationStep,
                PresentedFrameIndex = presentedFrameIndex,
                Status = "passed",
                Mode = "candidate",
                View = view,
                Capture = capture,
                Reference = refMeta,
                Tolerances = options,
                Issues =
                [
                    new VisualIssue(
                        "VISUAL_CANDIDATE_GENERATED",
                        "info",
                        $"Candidate captured to 'actual.png'. Review it visually and promote explicitly to '{referenceRelative}' before comparing.",
                        Details: new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["profileKey"] = profileKey,
                            ["referenceExists"] = referenceExists.ToString()
                        })
                ],
                Artifacts = new VisualArtifactsMetadata("visual.json", "actual.png", null, referenceRelative)
            };
            VisualReportWriter.WriteToFileAtomic(reportPath, candidateReport);
            return new VisualEvaluationOutcome(candidateReport, reportPath, actualPath, null);
        }

        if (!referenceExists)
        {
            var missingReport = new VisualReportDocument
            {
                Scenario = scenario,
                Checkpoint = checkpoint,
                FrameIndex = frameIndex,
                SimulationStep = simulationStep,
                PresentedFrameIndex = presentedFrameIndex,
                Status = "failed",
                Mode = "compare",
                View = view,
                Capture = capture,
                Reference = new VisualReferenceMetadata(profileKey, referenceRelative, false, null, null, null),
                Tolerances = options,
                Issues =
                [
                    new VisualIssue(
                        ReferenceMissingCode,
                        "error",
                        $"Reference image is missing at '{referenceRelative}'. The first run never self-approves; generate a candidate and promote it explicitly after review.",
                        Details: new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["profileKey"] = profileKey
                        })
                ],
                Artifacts = new VisualArtifactsMetadata("visual.json", "actual.png", null, referenceRelative)
            };
            VisualReportWriter.WriteToFileAtomic(reportPath, missingReport);
            return new VisualEvaluationOutcome(missingReport, reportPath, actualPath, null);
        }

        byte[] referenceBytes;
        VisualImageBuffer referenceImage;
        try
        {
            referenceBytes = File.ReadAllBytes(fullReferencePath);
            referenceImage = VisualPngCodec.Decode(referenceBytes, Path.GetFileName(fullReferencePath), actualImage.ColorSpace);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or OverflowException or ArgumentException)
        {
            var corruptReport = new VisualReportDocument
            {
                Scenario = scenario,
                Checkpoint = checkpoint,
                FrameIndex = frameIndex,
                SimulationStep = simulationStep,
                PresentedFrameIndex = presentedFrameIndex,
                Status = "error",
                Mode = "compare",
                View = view,
                Capture = capture,
                Reference = new VisualReferenceMetadata(profileKey, referenceRelative, true, null, null, null),
                Tolerances = options,
                Issues =
                [
                    new VisualIssue(
                        InvalidPngCode,
                        "error",
                        $"Failed to decode reference PNG '{referenceRelative}': {ex.Message}")
                ],
                Artifacts = new VisualArtifactsMetadata("visual.json", "actual.png", null, referenceRelative)
            };
            VisualReportWriter.WriteToFileAtomic(reportPath, corruptReport);
            return new VisualEvaluationOutcome(corruptReport, reportPath, actualPath, null);
        }

        var referenceSha256 = VisualReferenceStore.ComputeSha256Hex(referenceBytes);
        var referenceMetadata = new VisualReferenceMetadata(
            profileKey, referenceRelative, true, referenceImage.Width, referenceImage.Height, referenceSha256);

        VisualComparisonResult result;
        try
        {
            result = VisualImageComparer.Compare(actualImage, referenceImage, options);
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException)
        {
            var configErrorReport = new VisualReportDocument
            {
                Scenario = scenario,
                Checkpoint = checkpoint,
                FrameIndex = frameIndex,
                SimulationStep = simulationStep,
                PresentedFrameIndex = presentedFrameIndex,
                Status = "error",
                Mode = "compare",
                View = view,
                Capture = capture,
                Reference = referenceMetadata,
                Tolerances = options,
                Issues = [new VisualIssue(InvalidConfigCode, "error", ex.Message)],
                Artifacts = new VisualArtifactsMetadata("visual.json", "actual.png", null, referenceRelative)
            };
            VisualReportWriter.WriteToFileAtomic(reportPath, configErrorReport);
            return new VisualEvaluationOutcome(configErrorReport, reportPath, actualPath, null);
        }

        string? writtenDiffPath = null;
        if (result.DiffImage is not null)
        {
            VisualPngCodec.SaveToFileAtomic(diffPath, result.DiffImage);
            writtenDiffPath = diffPath;
        }

        List<VisualIssue> issues = [];
        if (!result.Passed)
        {
            var details = new Dictionary<string, string>(StringComparer.Ordinal);
            if (result.Metrics is { } m)
            {
                details["totalPixels"] = m.TotalPixels.ToString(CultureInfo.InvariantCulture);
                details["maskedPixels"] = m.MaskedPixels.ToString(CultureInfo.InvariantCulture);
                details["validPixels"] = m.ValidPixels.ToString(CultureInfo.InvariantCulture);
                details["divergentPixels"] = m.DivergentPixels.ToString(CultureInfo.InvariantCulture);
                details["divergentFraction"] = m.DivergentFraction.ToString("G17", CultureInfo.InvariantCulture);
                details["maxChannelError"] = m.MaxChannelError.ToString(CultureInfo.InvariantCulture);
                details["meanChannelError"] = m.MeanChannelError.ToString("G17", CultureInfo.InvariantCulture);
                if (m.DiffBounds is { } b)
                    details["diffBounds"] = $"{b.X},{b.Y},{b.Width}x{b.Height}";
            }
            issues.Add(new VisualIssue(
                result.FailureCode ?? VisualImageComparer.RegressionCode,
                "error",
                result.FailureMessage ?? "Visual comparison failed.",
                Details: details));
        }

        var report = new VisualReportDocument
        {
            Scenario = scenario,
            Checkpoint = checkpoint,
            FrameIndex = frameIndex,
            SimulationStep = simulationStep,
            PresentedFrameIndex = presentedFrameIndex,
            Status = result.Passed ? "passed" : "failed",
            Mode = "compare",
            View = view,
            Capture = capture,
            Reference = referenceMetadata,
            Tolerances = options,
            Metrics = result.Metrics,
            Issues = issues,
            Artifacts = new VisualArtifactsMetadata(
                "visual.json",
                "actual.png",
                writtenDiffPath is null ? null : "diff.png",
                referenceRelative)
        };
        VisualReportWriter.WriteToFileAtomic(reportPath, report);
        return new VisualEvaluationOutcome(report, reportPath, actualPath, writtenDiffPath);
    }
}
