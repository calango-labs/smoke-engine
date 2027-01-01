using Smoke.Camera;
using Smoke.Hosting;
using Smoke.Mathematics;
using System.Globalization;
using System.Numerics;

namespace Smoke.Inspection;

public enum InspectionStatus
{
    Passed,
    Failed,
    Skipped,
    Error
}

public enum InspectionIssueSeverity
{
    Info,
    Warning,
    Error
}

public enum InspectionCaptureMode
{
    Full,
    Filtered
}

public enum EntityIdKind
{
    Semantic,
    Local
}

public enum FrustumIntersection
{
    Unknown,
    Outside,
    Partial,
    Inside
}

public enum OcclusionStatus
{
    Unknown
}

public enum InspectionDetailKind
{
    Null,
    String,
    Int64,
    Double,
    Boolean,
    Vector3
}

/// <summary>A trimming-safe typed value stored in <see cref="InspectionIssue.Details"/>.</summary>
public readonly struct InspectionDetailValue
{
    private InspectionDetailValue(
        InspectionDetailKind kind,
        string? stringValue = null,
        long int64Value = 0,
        double doubleValue = 0,
        bool booleanValue = false,
        Vector3 vector3Value = default)
    {
        Kind = kind;
        StringValue = stringValue;
        Int64Value = int64Value;
        DoubleValue = doubleValue;
        BooleanValue = booleanValue;
        Vector3Value = vector3Value;
    }

    public InspectionDetailKind Kind { get; }
    public string? StringValue { get; }
    public long Int64Value { get; }
    public double DoubleValue { get; }
    public bool BooleanValue { get; }
    public Vector3 Vector3Value { get; }

    public static InspectionDetailValue Null { get; } = new(InspectionDetailKind.Null);

    public static InspectionDetailValue FromString(string? value) =>
        value is null ? Null : new(InspectionDetailKind.String, stringValue: value);

    public static InspectionDetailValue FromInt64(long value) =>
        new(InspectionDetailKind.Int64, int64Value: value);

    public static InspectionDetailValue FromDouble(double value)
    {
        if (!double.IsFinite(value))
            return new(InspectionDetailKind.String, stringValue: FormatNonFinite(value));
        return new(InspectionDetailKind.Double, doubleValue: value == 0d ? 0d : value);
    }

    public static InspectionDetailValue FromBoolean(bool value) =>
        new(InspectionDetailKind.Boolean, booleanValue: value);

    public static InspectionDetailValue FromVector3(Vector3 value)
    {
        if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z))
        {
            return new(
                InspectionDetailKind.String,
                stringValue: string.Create(
                    CultureInfo.InvariantCulture,
                    $"[{FormatFloat(value.X)}, {FormatFloat(value.Y)}, {FormatFloat(value.Z)}]"));
        }

        var normalized = new Vector3(
            value.X == 0f ? 0f : value.X,
            value.Y == 0f ? 0f : value.Y,
            value.Z == 0f ? 0f : value.Z);
        return new(InspectionDetailKind.Vector3, vector3Value: normalized);
    }

    private static string FormatNonFinite(double value) =>
        double.IsNaN(value) ? "NaN" : double.IsPositiveInfinity(value) ? "Infinity" : "-Infinity";

    private static string FormatFloat(float value) =>
        float.IsNaN(value) ? "NaN" : float.IsPositiveInfinity(value) ? "Infinity" : float.IsNegativeInfinity(value) ? "-Infinity" : value.ToString("R", CultureInfo.InvariantCulture);
}

/// <summary>A single key/value diagnostic entry attached to an <see cref="InspectionIssue"/>.</summary>
public readonly record struct InspectionDetail(string Key, InspectionDetailValue Value);

/// <summary>An actionable diagnostic emitted during scene inspection.</summary>
public sealed class InspectionIssue
{
    private readonly InspectionDetail[] _details;

    public InspectionIssue(
        string code,
        InspectionIssueSeverity severity,
        string message,
        string? entityId = null,
        IReadOnlyList<InspectionDetail>? details = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        Code = code;
        Severity = severity;
        Message = message;
        EntityId = entityId;

        if (details is null || details.Count == 0)
        {
            _details = [];
        }
        else
        {
            var copy = new InspectionDetail[details.Count];
            for (var i = 0; i < details.Count; i++)
                copy[i] = details[i];
            Array.Sort(copy, static (left, right) => StringComparer.Ordinal.Compare(left.Key, right.Key));
            _details = copy;
        }
    }

    public string Code { get; }
    public InspectionIssueSeverity Severity { get; }
    public string Message { get; }
    public string? EntityId { get; }
    public IReadOnlyList<InspectionDetail> Details => _details;

    public bool TryGetDetail(string key, out InspectionDetailValue value)
    {
        ArgumentNullException.ThrowIfNull(key);
        for (var i = 0; i < _details.Length; i++)
        {
            if (string.Equals(_details[i].Key, key, StringComparison.Ordinal))
            {
                value = _details[i].Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}

/// <summary>Explicit coordinate system, axis orientation, units, and projection conventions for reported vectors.</summary>
public sealed class InspectionCoordinateSpace
{
    public static InspectionCoordinateSpace SmokeWorld { get; } = new(
        space: "world",
        handedness: "right-handed",
        units: "meters",
        rightAxis: "+X",
        upAxis: "+Y",
        forwardAxis: "-Z",
        clipDepthRange: "[0, 1]",
        matrixConvention: "row-vector");

    public InspectionCoordinateSpace(
        string space,
        string handedness,
        string units,
        string rightAxis,
        string upAxis,
        string forwardAxis,
        string clipDepthRange,
        string matrixConvention)
    {
        Space = space;
        Handedness = handedness;
        Units = units;
        RightAxis = rightAxis;
        UpAxis = upAxis;
        ForwardAxis = forwardAxis;
        ClipDepthRange = clipDepthRange;
        MatrixConvention = matrixConvention;
    }

    public string Space { get; }
    public string Handedness { get; }
    public string Units { get; }
    public string RightAxis { get; }
    public string UpAxis { get; }
    public string ForwardAxis { get; }
    public string ClipDepthRange { get; }
    public string MatrixConvention { get; }
}

/// <summary>Summary counts for a scene inspection snapshot. Attachments never increment entity counts.</summary>
public readonly record struct InspectionCounts(
    int TotalEntities,
    int ReportedEntities,
    int VisibleEntities,
    int HiddenEntities,
    int NamedEntities,
    int UnnamedEntities,
    int TotalParts);

/// <summary>Observed viewport dimensions in pixels used to compute camera aspect ratio.</summary>
public readonly record struct InspectionViewport(int Width, int Height)
{
    public bool IsValid => Width > 0 && Height > 0;
    public float? AspectRatio => IsValid ? (float)Width / Height : null;
}

/// <summary>Caller-supplied camera state and optional observed viewport dimensions.</summary>
public readonly record struct InspectionCameraInput(Camera3D Camera, InspectionViewport? Viewport = null)
{
    /// <summary>Reads a <see cref="FollowCameraController"/> pose without mutating the controller.</summary>
    public static InspectionCameraInput FromFollowCamera(
        FollowCameraController controller,
        InspectionViewport? viewport = null)
    {
        ArgumentNullException.ThrowIfNull(controller);
        return new InspectionCameraInput(controller.GetCamera(), viewport);
    }
}

/// <summary>Observed perspective projection parameters.</summary>
public sealed class CameraProjectionInspection
{
    public CameraProjectionInspection(
        string type,
        float? verticalFovRadians,
        float? nearPlane,
        float? farPlane,
        int? viewportWidth,
        int? viewportHeight,
        float? aspectRatio)
    {
        Type = type;
        VerticalFovRadians = verticalFovRadians;
        NearPlane = nearPlane;
        FarPlane = farPlane;
        ViewportWidth = viewportWidth;
        ViewportHeight = viewportHeight;
        AspectRatio = aspectRatio;
    }

    public string Type { get; }
    public float? VerticalFovRadians { get; }
    public float? NearPlane { get; }
    public float? FarPlane { get; }
    public int? ViewportWidth { get; }
    public int? ViewportHeight { get; }
    public float? AspectRatio { get; }
}

/// <summary>Immutable copy of the observed camera state and derived orthonormal basis.</summary>
public sealed class CameraInspection
{
    public CameraInspection(
        Vector3? position,
        Vector3? target,
        Vector3? up,
        Vector3? forward,
        Vector3? right,
        CameraProjectionInspection projection,
        bool frustumAvailable,
        string? frustumUnavailableReason)
    {
        Position = position;
        Target = target;
        Up = up;
        Forward = forward;
        Right = right;
        Projection = projection;
        FrustumAvailable = frustumAvailable;
        FrustumUnavailableReason = frustumUnavailableReason;
    }

    public Vector3? Position { get; }
    public Vector3? Target { get; }
    public Vector3? Up { get; }
    public Vector3? Forward { get; }
    public Vector3? Right { get; }
    public CameraProjectionInspection Projection { get; }
    public bool FrustumAvailable { get; }
    public string? FrustumUnavailableReason { get; }
}

/// <summary>Separates the CPU draw-enabled flag, conservative frustum intersection, and pixel occlusion.</summary>
public sealed class EntityVisibilityInspection
{
    public const string DefaultOcclusionReason =
        "Scene inspection observes CPU state only and does not evaluate rasterized depth or pixel occlusion.";

    public EntityVisibilityInspection(
        bool drawEnabled,
        FrustumIntersection frustumIntersection,
        string? frustumUnavailableReason,
        OcclusionStatus occlusion = OcclusionStatus.Unknown,
        string occlusionReason = DefaultOcclusionReason)
    {
        DrawEnabled = drawEnabled;
        FrustumIntersection = frustumIntersection;
        FrustumUnavailableReason = frustumUnavailableReason;
        Occlusion = occlusion;
        OcclusionReason = occlusionReason;
    }

    public bool DrawEnabled { get; }
    public FrustumIntersection FrustumIntersection { get; }
    public string? FrustumUnavailableReason { get; }
    public OcclusionStatus Occlusion { get; }
    public string OcclusionReason { get; }

    public bool? IntersectsFrustum => FrustumIntersection switch
    {
        FrustumIntersection.Inside or FrustumIntersection.Partial => true,
        FrustumIntersection.Outside => false,
        _ => null
    };
}

/// <summary>Immutable snapshot of one visual part (primary visual or attachment) owned by an entity.</summary>
public sealed class EntityPartInspection
{
    public EntityPartInspection(
        int partIndex,
        string role,
        string meshName,
        Vector3 offset,
        Vector3? worldPosition,
        Vector3 scale,
        BoundingBox3? boundsWorld,
        string? boundsUnavailableReason)
    {
        PartIndex = partIndex;
        Role = role;
        MeshName = meshName;
        Offset = offset;
        WorldPosition = worldPosition;
        Scale = scale;
        BoundsWorld = boundsWorld;
        BoundsUnavailableReason = boundsUnavailableReason;
    }

    public int PartIndex { get; }
    public string Role { get; }
    public string MeshName { get; }
    public Vector3 Offset { get; }
    public Vector3? WorldPosition { get; }
    public Vector3 Scale { get; }
    public BoundingBox3? BoundsWorld { get; }
    public string? BoundsUnavailableReason { get; }
}

/// <summary>Immutable snapshot of a single gameplay entity and its visual parts.</summary>
public sealed class EntityInspection
{
    private readonly EntityPartInspection[] _parts;

    public EntityInspection(
        string id,
        EntityIdKind idKind,
        Vector3? position,
        bool visible,
        BoundingBox3? boundsWorld,
        string? boundsUnavailableReason,
        EntityVisibilityInspection visibility,
        IReadOnlyList<EntityPartInspection> parts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(visibility);
        ArgumentNullException.ThrowIfNull(parts);

        Id = id;
        IdKind = idKind;
        Position = position;
        Visible = visible;
        BoundsWorld = boundsWorld;
        BoundsUnavailableReason = boundsUnavailableReason;
        Visibility = visibility;

        if (parts.Count == 0)
        {
            _parts = [];
        }
        else
        {
            var copy = new EntityPartInspection[parts.Count];
            for (var i = 0; i < parts.Count; i++)
                copy[i] = parts[i];
            _parts = copy;
        }
    }

    public string Id { get; }
    public EntityIdKind IdKind { get; }
    public Vector3? Position { get; }
    public bool Visible { get; }
    public BoundingBox3? BoundsWorld { get; }
    public string? BoundsUnavailableReason { get; }
    public EntityVisibilityInspection Visibility { get; }
    public IReadOnlyList<EntityPartInspection> Parts => _parts;
}

/// <summary>Associates a caller-provided semantic identifier with an <see cref="Entity"/> handle.</summary>
public readonly record struct EntityBinding(string Id, Entity Entity);

/// <summary>Parameters controlling a single on-demand <see cref="SceneInspector.Capture"/> call.</summary>
public sealed class SceneInspectionRequest
{
    public string Scenario { get; init; } = "default";
    public string Checkpoint { get; init; } = "snapshot";
    public long? FrameIndex { get; init; }
    public long? SimulationStep { get; init; }
    public long? PresentedFrameIndex { get; init; }
    public IReadOnlyList<EntityBinding> Bindings { get; init; } = [];
    public InspectionCameraInput? Camera { get; init; }
    public IReadOnlyList<string>? EntityIds { get; init; }
    public SubsystemInspectionBundle? Subsystems { get; init; }
}

/// <summary>Immutable, detached, read-only snapshot of a <see cref="GameScene"/> and optional camera state.</summary>
public sealed class SceneInspectionSnapshot
{
    public const int CurrentSchemaVersion = 1;
    public const string InspectionKind = "inspection";

    private readonly EntityInspection[] _entities;
    private readonly InspectionIssue[] _issues;
    private readonly Dictionary<string, EntityInspection> _entitiesById;

    internal SceneInspectionSnapshot(
        string scenario,
        string checkpoint,
        long? frameIndex,
        long? simulationStep,
        long? presentedFrameIndex,
        InspectionStatus status,
        InspectionIssue[] issues,
        bool sceneIsSealed,
        InspectionCaptureMode captureMode,
        InspectionCounts counts,
        CameraInspection? camera,
        EntityInspection[] entities,
        SubsystemInspectionBundle? subsystems = null)
    {
        Scenario = scenario;
        Checkpoint = checkpoint;
        FrameIndex = frameIndex;
        SimulationStep = simulationStep;
        PresentedFrameIndex = presentedFrameIndex;
        Status = status;
        _issues = issues;
        CoordinateSpace = InspectionCoordinateSpace.SmokeWorld;
        SceneIsSealed = sceneIsSealed;
        CaptureMode = captureMode;
        Counts = counts;
        Camera = camera;
        _entities = entities;
        Subsystems = subsystems;

        _entitiesById = new Dictionary<string, EntityInspection>(entities.Length, StringComparer.Ordinal);
        for (var i = 0; i < entities.Length; i++)
            _entitiesById.Add(entities[i].Id, entities[i]);
    }

    public int SchemaVersion => CurrentSchemaVersion;
    public string Kind => InspectionKind;
    public string Scenario { get; }
    public string Checkpoint { get; }
    public long? FrameIndex { get; }
    public long? SimulationStep { get; }
    public long? PresentedFrameIndex { get; }
    public InspectionStatus Status { get; }
    public IReadOnlyList<InspectionIssue> Issues => _issues;
    public InspectionCoordinateSpace CoordinateSpace { get; }
    public bool SceneIsSealed { get; }
    public InspectionCaptureMode CaptureMode { get; }
    public InspectionCounts Counts { get; }
    public CameraInspection? Camera { get; }
    public IReadOnlyList<EntityInspection> Entities => _entities;
    public SubsystemInspectionBundle? Subsystems { get; }

    public bool TryGetEntity(string id, out EntityInspection? entity)
    {
        if (id is null)
        {
            entity = null;
            return false;
        }
        return _entitiesById.TryGetValue(id, out entity);
    }

    /// <summary>
    /// Creates an immutable snapshot directly from pre-inspected entities (for example, offline world assets)
    /// without instantiating a runtime <see cref="GameScene"/>.
    /// </summary>
    public static SceneInspectionSnapshot CreateFromEntities(
        string scenario,
        string checkpoint,
        IReadOnlyList<EntityInspection> entities,
        SubsystemInspectionBundle? subsystems = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scenario);
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpoint);
        ArgumentNullException.ThrowIfNull(entities);

        var sorted = new EntityInspection[entities.Count];
        for (var i = 0; i < entities.Count; i++)
            sorted[i] = entities[i] ?? throw new ArgumentException("Entity entries must not be null.", nameof(entities));
        Array.Sort(sorted, static (left, right) => StringComparer.Ordinal.Compare(left.Id, right.Id));

        var counts = ComputeCounts(sorted.Length, sorted);
        return new SceneInspectionSnapshot(
            scenario,
            checkpoint,
            frameIndex: null,
            simulationStep: null,
            presentedFrameIndex: null,
            InspectionStatus.Passed,
            [],
            sceneIsSealed: true,
            InspectionCaptureMode.Full,
            counts,
            camera: null,
            sorted,
            subsystems);
    }

    public EntityInspection GetRequiredEntity(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return _entitiesById.TryGetValue(id, out var entity)
            ? entity
            : throw new KeyNotFoundException($"Entity '{id}' was not found in inspection snapshot '{Scenario}/{Checkpoint}'.");
    }

    /// <summary>Creates an independent filtered snapshot containing only the requested entity identifiers.</summary>
    public SceneInspectionSnapshot CreateFiltered(IReadOnlyList<string> entityIds)
    {
        ArgumentNullException.ThrowIfNull(entityIds);

        var issues = new List<InspectionIssue>(_issues.Length + entityIds.Count);
        issues.AddRange(_issues);

        var matched = new List<EntityInspection>(Math.Min(entityIds.Count, _entities.Length));
        var seenRequested = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < entityIds.Count; i++)
        {
            var requestedId = entityIds[i];
            if (string.IsNullOrWhiteSpace(requestedId) || !string.Equals(requestedId, requestedId.Trim(), StringComparison.Ordinal))
            {
                issues.Add(new InspectionIssue(
                    code: "query.invalid_id",
                    severity: InspectionIssueSeverity.Error,
                    message: "Requested entity identifier must be non-empty and must not contain leading or trailing whitespace.",
                    entityId: null,
                    details:
                    [
                        new("field", InspectionDetailValue.FromString("entityIds")),
                        new("requestedIndex", InspectionDetailValue.FromInt64(i))
                    ]));
                continue;
            }

            if (!seenRequested.Add(requestedId))
            {
                issues.Add(new InspectionIssue(
                    code: "query.duplicate_requested_id",
                    severity: InspectionIssueSeverity.Warning,
                    message: $"Entity identifier '{requestedId}' was requested more than once; returning a single entry.",
                    entityId: requestedId,
                    details:
                    [
                        new("field", InspectionDetailValue.FromString("entityIds")),
                        new("requestedIndex", InspectionDetailValue.FromInt64(i))
                    ]));
                continue;
            }

            if (_entitiesById.TryGetValue(requestedId, out var entity))
            {
                matched.Add(entity);
            }
            else
            {
                issues.Add(new InspectionIssue(
                    code: "query.unknown_id",
                    severity: InspectionIssueSeverity.Error,
                    message: $"Entity identifier '{requestedId}' was not found in the inspected snapshot.",
                    entityId: requestedId,
                    details:
                    [
                        new("field", InspectionDetailValue.FromString("entityIds")),
                        new("requestedIndex", InspectionDetailValue.FromInt64(i))
                    ]));
            }
        }

        var filteredEntities = matched.ToArray();
        Array.Sort(filteredEntities, static (left, right) => StringComparer.Ordinal.Compare(left.Id, right.Id));

        var counts = ComputeCounts(Counts.TotalEntities, filteredEntities);
        var issueArray = issues.ToArray();
        var status = HasErrorIssue(issueArray) ? InspectionStatus.Failed : InspectionStatus.Passed;

        return new SceneInspectionSnapshot(
            Scenario,
            Checkpoint,
            FrameIndex,
            SimulationStep,
            PresentedFrameIndex,
            status,
            issueArray,
            SceneIsSealed,
            InspectionCaptureMode.Filtered,
            counts,
            Camera,
            filteredEntities,
            Subsystems);
    }

    internal static InspectionCounts ComputeCounts(int totalEntities, EntityInspection[] reportedEntities)
    {
        var visible = 0;
        var hidden = 0;
        var named = 0;
        var unnamed = 0;
        var totalParts = 0;

        for (var i = 0; i < reportedEntities.Length; i++)
        {
            var entity = reportedEntities[i];
            if (entity.Visible)
                visible++;
            else
                hidden++;

            if (entity.IdKind == EntityIdKind.Semantic)
                named++;
            else
                unnamed++;

            totalParts += entity.Parts.Count;
        }

        return new InspectionCounts(
            TotalEntities: totalEntities,
            ReportedEntities: reportedEntities.Length,
            VisibleEntities: visible,
            HiddenEntities: hidden,
            NamedEntities: named,
            UnnamedEntities: unnamed,
            TotalParts: totalParts);
    }

    internal static bool HasErrorIssue(InspectionIssue[] issues)
    {
        for (var i = 0; i < issues.Length; i++)
        {
            if (issues[i].Severity == InspectionIssueSeverity.Error)
                return true;
        }
        return false;
    }
}
