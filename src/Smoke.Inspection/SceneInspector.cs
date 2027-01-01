using Smoke.Hosting;
using Smoke.Mathematics;
using System.Globalization;
using System.Numerics;

namespace Smoke.Inspection;

/// <summary>Captures structured, immutable, read-only snapshots of a <see cref="GameScene"/> on its owning thread.</summary>
public static class SceneInspector
{
    private readonly record struct ResolvedEntity(Entity Handle, string Id, EntityIdKind IdKind);

    private readonly record struct CameraEvaluation(
        CameraInspection? Inspection,
        ViewFrustum? Frustum,
        Matrix4x4 WorldToClip,
        string? FrustumUnavailableReason);

    /// <summary>Captures a full or filtered snapshot without invoking <see cref="GameScene.Seal"/>, <see cref="GameScene.Initialize"/>, or <see cref="GameScene.Draw"/>.</summary>
    public static SceneInspectionSnapshot Capture(GameScene scene, SceneInspectionRequest? request = null)
    {
        ArgumentNullException.ThrowIfNull(scene);

        request ??= new SceneInspectionRequest();
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Scenario);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Checkpoint);
        if (request.FrameIndex is < 0)
            throw new ArgumentOutOfRangeException(nameof(request), "FrameIndex must be non-negative.");
        if (request.SimulationStep is < 0)
            throw new ArgumentOutOfRangeException(nameof(request), "SimulationStep must be non-negative.");
        if (request.PresentedFrameIndex is < 0)
            throw new ArgumentOutOfRangeException(nameof(request), "PresentedFrameIndex must be non-negative.");

        var issues = new List<InspectionIssue>();

        // Read the scene state in one deterministic pass on the caller's thread.
        var isSealed = scene.IsSealed;
        var entityCount = scene.EntityCount;
        var handles = entityCount > 0 ? new Entity[entityCount] : [];
        if (entityCount > 0)
            scene.CopyEntities(handles);

        var idByEntity = ResolveBindings(scene, request.Bindings, issues);
        var resolvedEntities = AssignEntityIds(handles, idByEntity, issues);

        var cameraEval = EvaluateCamera(request.Camera, issues);

        var captureMode = InspectionCaptureMode.Full;
        List<ResolvedEntity> targets;
        if (request.EntityIds is null)
        {
            targets = new List<ResolvedEntity>(resolvedEntities);
        }
        else
        {
            captureMode = InspectionCaptureMode.Filtered;
            targets = FilterEntities(resolvedEntities, request.EntityIds, issues);
        }

        var inspected = new EntityInspection[targets.Count];
        EntityPart[] scratchParts = [];

        for (var i = 0; i < targets.Count; i++)
        {
            var entry = targets[i];
            inspected[i] = InspectEntity(scene, entry, in cameraEval, issues, ref scratchParts);
        }

        Array.Sort(inspected, static (left, right) => StringComparer.Ordinal.Compare(left.Id, right.Id));

        var counts = SceneInspectionSnapshot.ComputeCounts(entityCount, inspected);
        var issueArray = issues.ToArray();
        var status = SceneInspectionSnapshot.HasErrorIssue(issueArray)
            ? InspectionStatus.Failed
            : InspectionStatus.Passed;

        return new SceneInspectionSnapshot(
            request.Scenario,
            request.Checkpoint,
            request.FrameIndex,
            request.SimulationStep,
            request.PresentedFrameIndex,
            status,
            issueArray,
            isSealed,
            captureMode,
            counts,
            cameraEval.Inspection,
            inspected,
            request.Subsystems);
    }

    /// <summary>Captures a filtered snapshot targeting a single entity identifier.</summary>
    public static SceneInspectionSnapshot CaptureEntity(
        GameScene scene,
        string entityId,
        SceneInspectionRequest? request = null)
    {
        var baseRequest = request ?? new SceneInspectionRequest();
        return Capture(scene, new SceneInspectionRequest
        {
            Scenario = baseRequest.Scenario,
            Checkpoint = baseRequest.Checkpoint,
            FrameIndex = baseRequest.FrameIndex,
            SimulationStep = baseRequest.SimulationStep,
            PresentedFrameIndex = baseRequest.PresentedFrameIndex,
            Bindings = baseRequest.Bindings,
            Camera = baseRequest.Camera,
            EntityIds = [entityId],
            Subsystems = baseRequest.Subsystems
        });
    }

    private static Dictionary<Entity, string> ResolveBindings(
        GameScene scene,
        IReadOnlyList<EntityBinding>? bindings,
        List<InspectionIssue> issues)
    {
        var capacity = bindings?.Count ?? 0;
        var seenIds = new HashSet<string>(capacity, StringComparer.Ordinal);
        var idByEntity = new Dictionary<Entity, string>(capacity);

        if (bindings is null)
            return idByEntity;

        for (var i = 0; i < bindings.Count; i++)
        {
            var binding = bindings[i];
            if (string.IsNullOrWhiteSpace(binding.Id) || !string.Equals(binding.Id, binding.Id.Trim(), StringComparison.Ordinal))
            {
                issues.Add(new InspectionIssue(
                    code: "binding.invalid_id",
                    severity: InspectionIssueSeverity.Error,
                    message: "Binding identifier must be non-empty and must not contain leading or trailing whitespace.",
                    entityId: null,
                    details:
                    [
                        new("bindingIndex", InspectionDetailValue.FromInt64(i)),
                        new("field", InspectionDetailValue.FromString("id"))
                    ]));
                continue;
            }

            if (!seenIds.Add(binding.Id))
            {
                issues.Add(new InspectionIssue(
                    code: "binding.duplicate_id",
                    severity: InspectionIssueSeverity.Error,
                    message: $"Duplicate semantic identifier '{binding.Id}' was provided; ignoring duplicate entry.",
                    entityId: binding.Id,
                    details:
                    [
                        new("bindingIndex", InspectionDetailValue.FromInt64(i)),
                        new("field", InspectionDetailValue.FromString("id"))
                    ]));
                continue;
            }

            if (!binding.Entity.IsValid)
            {
                issues.Add(new InspectionIssue(
                    code: "entity.absent",
                    severity: InspectionIssueSeverity.Error,
                    message: $"Binding '{binding.Id}' refers to a default/absent entity handle.",
                    entityId: binding.Id,
                    details:
                    [
                        new("bindingIndex", InspectionDetailValue.FromInt64(i)),
                        new("field", InspectionDetailValue.FromString("entity"))
                    ]));
                continue;
            }

            if (!scene.Contains(binding.Entity))
            {
                issues.Add(new InspectionIssue(
                    code: "entity.foreign_scene",
                    severity: InspectionIssueSeverity.Error,
                    message: $"Binding '{binding.Id}' refers to an entity that does not belong to the inspected scene.",
                    entityId: binding.Id,
                    details:
                    [
                        new("bindingIndex", InspectionDetailValue.FromInt64(i)),
                        new("field", InspectionDetailValue.FromString("entity"))
                    ]));
                continue;
            }

            if (idByEntity.TryGetValue(binding.Entity, out var existingId))
            {
                issues.Add(new InspectionIssue(
                    code: "binding.duplicate_entity",
                    severity: InspectionIssueSeverity.Error,
                    message: $"Binding '{binding.Id}' refers to an entity already bound to '{existingId}'.",
                    entityId: binding.Id,
                    details:
                    [
                        new("bindingIndex", InspectionDetailValue.FromInt64(i)),
                        new("existingId", InspectionDetailValue.FromString(existingId)),
                        new("field", InspectionDetailValue.FromString("entity"))
                    ]));
                continue;
            }

            idByEntity.Add(binding.Entity, binding.Id);
        }

        return idByEntity;
    }

    private static ResolvedEntity[] AssignEntityIds(
        Entity[] handles,
        Dictionary<Entity, string> idByEntity,
        List<InspectionIssue> issues)
    {
        var usedIds = new HashSet<string>(idByEntity.Values, StringComparer.Ordinal);
        var resolved = new ResolvedEntity[handles.Length];

        for (var ordinal = 0; ordinal < handles.Length; ordinal++)
        {
            var handle = handles[ordinal];
            if (idByEntity.TryGetValue(handle, out var semanticId))
            {
                resolved[ordinal] = new ResolvedEntity(handle, semanticId, EntityIdKind.Semantic);
                continue;
            }

            var localId = string.Create(CultureInfo.InvariantCulture, $"entity:{ordinal}");
            if (!usedIds.Add(localId))
            {
                issues.Add(new InspectionIssue(
                    code: "binding.local_id_collision",
                    severity: InspectionIssueSeverity.Error,
                    message: $"Generated local identifier '{localId}' collides with a caller-supplied semantic identifier; disambiguating unnamed entity.",
                    entityId: localId,
                    details:
                    [
                        new("field", InspectionDetailValue.FromString("id")),
                        new("ordinal", InspectionDetailValue.FromInt64(ordinal))
                    ]));

                var suffix = 1;
                string candidate;
                do
                {
                    candidate = string.Create(CultureInfo.InvariantCulture, $"entity:{ordinal}~{suffix++}");
                }
                while (!usedIds.Add(candidate));
                localId = candidate;
            }

            resolved[ordinal] = new ResolvedEntity(handle, localId, EntityIdKind.Local);
        }

        return resolved;
    }

    private static List<ResolvedEntity> FilterEntities(
        ResolvedEntity[] resolvedEntities,
        IReadOnlyList<string> requestedIds,
        List<InspectionIssue> issues)
    {
        var byId = new Dictionary<string, ResolvedEntity>(resolvedEntities.Length, StringComparer.Ordinal);
        for (var i = 0; i < resolvedEntities.Length; i++)
            byId.Add(resolvedEntities[i].Id, resolvedEntities[i]);

        var matched = new List<ResolvedEntity>(Math.Min(requestedIds.Count, resolvedEntities.Length));
        var seenRequested = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < requestedIds.Count; i++)
        {
            var requestedId = requestedIds[i];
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

            if (byId.TryGetValue(requestedId, out var entry))
            {
                matched.Add(entry);
            }
            else
            {
                issues.Add(new InspectionIssue(
                    code: "query.unknown_id",
                    severity: InspectionIssueSeverity.Error,
                    message: $"Entity identifier '{requestedId}' was not found in the inspected scene.",
                    entityId: requestedId,
                    details:
                    [
                        new("field", InspectionDetailValue.FromString("entityIds")),
                        new("requestedIndex", InspectionDetailValue.FromInt64(i))
                    ]));
            }
        }

        return matched;
    }

    private static CameraEvaluation EvaluateCamera(InspectionCameraInput? cameraInput, List<InspectionIssue> issues)
    {
        if (cameraInput is not { } input)
            return new CameraEvaluation(null, null, default, "Camera was not provided.");

        var cam = input.Camera;
        var eyeValid = IsFinite(cam.Eye);
        if (!eyeValid)
        {
            issues.Add(new InspectionIssue(
                code: "camera.invalid_field",
                severity: InspectionIssueSeverity.Error,
                message: "Camera position contains non-finite coordinates.",
                entityId: null,
                details:
                [
                    new("field", InspectionDetailValue.FromString("camera.position")),
                    new("value", InspectionDetailValue.FromVector3(cam.Eye))
                ]));
        }

        var targetFinite = IsFinite(cam.Target);
        if (!targetFinite)
        {
            issues.Add(new InspectionIssue(
                code: "camera.invalid_field",
                severity: InspectionIssueSeverity.Error,
                message: "Camera target contains non-finite coordinates.",
                entityId: null,
                details:
                [
                    new("field", InspectionDetailValue.FromString("camera.target")),
                    new("value", InspectionDetailValue.FromVector3(cam.Target))
                ]));
        }

        var lookDirectionValid = targetFinite;
        if (eyeValid && targetFinite && (cam.Target - cam.Eye).LengthSquared() <= 1e-12f)
        {
            lookDirectionValid = false;
            issues.Add(new InspectionIssue(
                code: "camera.invalid_field",
                severity: InspectionIssueSeverity.Error,
                message: "Camera target coincides with camera position.",
                entityId: null,
                details:
                [
                    new("field", InspectionDetailValue.FromString("camera.target")),
                    new("position", InspectionDetailValue.FromVector3(cam.Eye)),
                    new("target", InspectionDetailValue.FromVector3(cam.Target))
                ]));
        }

        var upValid = IsFinite(cam.Up) && cam.Up.LengthSquared() > 1e-12f;
        if (!upValid)
        {
            issues.Add(new InspectionIssue(
                code: "camera.invalid_field",
                severity: InspectionIssueSeverity.Error,
                message: "Camera up vector must be finite and non-zero.",
                entityId: null,
                details:
                [
                    new("field", InspectionDetailValue.FromString("camera.up")),
                    new("value", InspectionDetailValue.FromVector3(cam.Up))
                ]));
        }

        var fovValid = float.IsFinite(cam.VerticalFovRadians) && cam.VerticalFovRadians > 0f && cam.VerticalFovRadians < MathF.PI;
        if (!fovValid)
        {
            issues.Add(new InspectionIssue(
                code: "camera.invalid_field",
                severity: InspectionIssueSeverity.Error,
                message: "Camera vertical field of view must be finite and lie in (0, pi) radians.",
                entityId: null,
                details:
                [
                    new("field", InspectionDetailValue.FromString("camera.projection.verticalFovRadians")),
                    new("value", InspectionDetailValue.FromDouble(cam.VerticalFovRadians))
                ]));
        }

        var nearValid = float.IsFinite(cam.NearPlane) && cam.NearPlane > 0f;
        if (!nearValid)
        {
            issues.Add(new InspectionIssue(
                code: "camera.invalid_field",
                severity: InspectionIssueSeverity.Error,
                message: "Camera near plane must be finite and positive.",
                entityId: null,
                details:
                [
                    new("field", InspectionDetailValue.FromString("camera.projection.nearPlane")),
                    new("value", InspectionDetailValue.FromDouble(cam.NearPlane))
                ]));
        }

        var farValid = float.IsFinite(cam.FarPlane) && (nearValid ? cam.FarPlane > cam.NearPlane : cam.FarPlane > 0f);
        if (!farValid)
        {
            issues.Add(new InspectionIssue(
                code: "camera.invalid_field",
                severity: InspectionIssueSeverity.Error,
                message: "Camera far plane must be finite and greater than the near plane.",
                entityId: null,
                details:
                [
                    new("field", InspectionDetailValue.FromString("camera.projection.farPlane")),
                    new("nearPlane", InspectionDetailValue.FromDouble(cam.NearPlane)),
                    new("value", InspectionDetailValue.FromDouble(cam.FarPlane))
                ]));
        }

        int? viewportWidth = null;
        int? viewportHeight = null;
        float? aspectRatio = null;
        var viewportValid = false;
        string? frustumUnavailableReason = null;

        if (input.Viewport is not { } viewport)
        {
            frustumUnavailableReason = "Observed viewport dimensions were not provided; aspect ratio is required for frustum evaluation.";
        }
        else
        {
            viewportWidth = viewport.Width;
            viewportHeight = viewport.Height;
            if (!viewport.IsValid)
            {
                issues.Add(new InspectionIssue(
                    code: "camera.invalid_field",
                    severity: InspectionIssueSeverity.Error,
                    message: "Observed viewport dimensions must be positive.",
                    entityId: null,
                    details:
                    [
                        new("field", InspectionDetailValue.FromString("camera.projection.viewport")),
                        new("height", InspectionDetailValue.FromInt64(viewport.Height)),
                        new("width", InspectionDetailValue.FromInt64(viewport.Width))
                    ]));
                frustumUnavailableReason = "Observed viewport dimensions must be positive.";
            }
            else
            {
                var computedAspect = (float)viewport.Width / viewport.Height;
                if (float.IsFinite(computedAspect) && computedAspect > 0f)
                {
                    aspectRatio = computedAspect;
                    viewportValid = true;
                }
                else
                {
                    frustumUnavailableReason = "Computed viewport aspect ratio is not finite.";
                }
            }
        }

        Vector3? basisUp = null;
        Vector3? forward = null;
        Vector3? right = null;
        var basisValid = false;
        if (eyeValid && lookDirectionValid && upValid)
        {
            cam.ComputeBasis(out var computedRight, out var computedUp, out var computedForward);
            if (IsFinite(computedRight) && IsFinite(computedUp) && IsFinite(computedForward))
            {
                right = computedRight;
                basisUp = computedUp;
                forward = computedForward;
                basisValid = true;
            }
            else
            {
                issues.Add(new InspectionIssue(
                    code: "camera.invalid_field",
                    severity: InspectionIssueSeverity.Error,
                    message: "Camera basis vectors could not be computed because up is collinear with the view direction.",
                    entityId: null,
                    details:
                    [
                        new("field", InspectionDetailValue.FromString("camera.up"))
                    ]));
            }
        }

        var projection = new CameraProjectionInspection(
            type: "perspective",
            verticalFovRadians: fovValid ? cam.VerticalFovRadians : null,
            nearPlane: nearValid ? cam.NearPlane : null,
            farPlane: farValid ? cam.FarPlane : null,
            viewportWidth: viewportWidth,
            viewportHeight: viewportHeight,
            aspectRatio: aspectRatio);

        ViewFrustum? frustum = null;
        Matrix4x4 worldToClip = default;
        var frustumAvailable = false;

        if (basisValid && fovValid && nearValid && farValid && viewportValid && aspectRatio is { } aspect)
        {
            var matrix = cam.CreateVulkanViewProjection(aspect);
            if (IsFinite(matrix))
            {
                worldToClip = matrix;
                frustum = new ViewFrustum(matrix);
                frustumAvailable = true;
                frustumUnavailableReason = null;
            }
            else
            {
                frustumUnavailableReason = "Camera view-projection matrix produced non-finite values.";
                issues.Add(new InspectionIssue(
                    code: "camera.invalid_field",
                    severity: InspectionIssueSeverity.Error,
                    message: frustumUnavailableReason,
                    entityId: null,
                    details:
                    [
                        new("field", InspectionDetailValue.FromString("camera.projection"))
                    ]));
            }
        }
        else if (frustumUnavailableReason is null)
        {
            frustumUnavailableReason = "Camera pose or projection parameters are invalid.";
        }

        var inspection = new CameraInspection(
            position: eyeValid ? cam.Eye : null,
            target: targetFinite ? cam.Target : null,
            up: basisUp ?? (upValid ? cam.Up : null),
            forward: forward,
            right: right,
            projection: projection,
            frustumAvailable: frustumAvailable,
            frustumUnavailableReason: frustumUnavailableReason);

        return new CameraEvaluation(inspection, frustum, worldToClip, frustumUnavailableReason);
    }

    private static EntityInspection InspectEntity(
        GameScene scene,
        ResolvedEntity entry,
        in CameraEvaluation cameraEval,
        List<InspectionIssue> issues,
        ref EntityPart[] scratchParts)
    {
        var position = entry.Handle.Position;
        var visible = entry.Handle.Visible;
        var orientation = entry.Handle.Orientation;
        var rootScale = entry.Handle.Scale;
        var positionValid = IsFinite(position);
        if (!positionValid)
        {
            issues.Add(new InspectionIssue(
                code: "entity.invalid_field",
                severity: InspectionIssueSeverity.Error,
                message: $"Entity '{entry.Id}' has a non-finite position.",
                entityId: entry.Id,
                details:
                [
                    new("field", InspectionDetailValue.FromString("position")),
                    new("value", InspectionDetailValue.FromVector3(position))
                ]));
        }

        var partCount = scene.GetPartCount(entry.Handle);
        if (scratchParts.Length < partCount)
            scratchParts = new EntityPart[partCount];

        if (partCount > 0)
            scene.CopyParts(entry.Handle, scratchParts.AsSpan(0, partCount));

        var parts = partCount > 0 ? new EntityPartInspection[partCount] : [];
        var hasValidEntityBounds = partCount > 0;
        var entityMin = new Vector3(float.PositiveInfinity);
        var entityMax = new Vector3(float.NegativeInfinity);
        var invalidBoundsLogged = false;

        for (var p = 0; p < partCount; p++)
        {
            var raw = scratchParts[p];
            var role = p == 0 ? "primary" : "attachment";
            var worldPos = position + Vector3.Transform(raw.Offset * rootScale, orientation);
            if (!positionValid || !IsFinite(raw.Offset) || !IsFinite(worldPos))
            {
                issues.Add(new InspectionIssue(
                    code: "entity.invalid_field",
                    severity: InspectionIssueSeverity.Error,
                    message: $"Entity '{entry.Id}' part {p} world position overflowed to a non-finite value.",
                    entityId: entry.Id,
                    details:
                    [
                        new("field", InspectionDetailValue.FromString($"parts[{p}].worldPosition")),
                        new("partIndex", InspectionDetailValue.FromInt64(p))
                    ]));

                parts[p] = new EntityPartInspection(
                    p,
                    role,
                    raw.MeshName,
                    raw.Offset,
                    worldPosition: null,
                    raw.Scale,
                    boundsWorld: null,
                    boundsUnavailableReason: "Part world position overflowed to a non-finite value.");
                hasValidEntityBounds = false;
                continue;
            }

            var scaledMin = raw.LocalBounds.Min * raw.Scale * rootScale;
            var scaledMax = raw.LocalBounds.Max * raw.Scale * rootScale;
            var partMin = worldPos + Vector3.Min(scaledMin, scaledMax);
            var partMax = worldPos + Vector3.Max(scaledMin, scaledMax);
            if (orientation != Quaternion.Identity)
            {
                var center = worldPos + Vector3.Transform((scaledMin + scaledMax) * 0.5f, orientation);
                var half = Vector3.Abs(scaledMax - scaledMin) * 0.5f;
                var extents = Vector3.Abs(Vector3.Transform(Vector3.UnitX, orientation)) * half.X +
                    Vector3.Abs(Vector3.Transform(Vector3.UnitY, orientation)) * half.Y +
                    Vector3.Abs(Vector3.Transform(Vector3.UnitZ, orientation)) * half.Z;
                partMin = center - extents;
                partMax = center + extents;
            }

            if (!IsFinite(partMin) || !IsFinite(partMax) ||
                partMin.X > partMax.X || partMin.Y > partMax.Y || partMin.Z > partMax.Z)
            {
                issues.Add(new InspectionIssue(
                    code: "entity.invalid_bounds",
                    severity: InspectionIssueSeverity.Error,
                    message: $"Entity '{entry.Id}' part {p} produced non-finite or inverted world bounds.",
                    entityId: entry.Id,
                    details:
                    [
                        new("field", InspectionDetailValue.FromString("boundsWorld")),
                        new("partIndex", InspectionDetailValue.FromInt64(p))
                    ]));
                invalidBoundsLogged = true;

                parts[p] = new EntityPartInspection(
                    p,
                    role,
                    raw.MeshName,
                    raw.Offset,
                    worldPos,
                    raw.Scale,
                    boundsWorld: null,
                    boundsUnavailableReason: "Part world bounds overflowed to non-finite coordinates.");
                hasValidEntityBounds = false;
                continue;
            }

            var partBounds = new BoundingBox3(partMin, partMax);
            parts[p] = new EntityPartInspection(
                p,
                role,
                raw.MeshName,
                raw.Offset,
                worldPos,
                raw.Scale,
                partBounds,
                boundsUnavailableReason: null);

            entityMin = Vector3.Min(entityMin, partMin);
            entityMax = Vector3.Max(entityMax, partMax);
        }

        BoundingBox3? boundsWorld = null;
        string? boundsUnavailableReason = null;

        if (partCount == 0)
        {
            boundsUnavailableReason = "Entity has no visual parts.";
            issues.Add(new InspectionIssue(
                code: "entity.invalid_bounds",
                severity: InspectionIssueSeverity.Error,
                message: $"Entity '{entry.Id}' has no visual parts to compute world bounds.",
                entityId: entry.Id,
                details:
                [
                    new("field", InspectionDetailValue.FromString("boundsWorld"))
                ]));
        }
        else if (!hasValidEntityBounds || !IsFinite(entityMin) || !IsFinite(entityMax))
        {
            boundsUnavailableReason = "One or more entity parts produced non-finite world bounds.";
            if (!invalidBoundsLogged)
            {
                issues.Add(new InspectionIssue(
                    code: "entity.invalid_bounds",
                    severity: InspectionIssueSeverity.Error,
                    message: $"Entity '{entry.Id}' world bounds are unavailable because a part produced non-finite coordinates.",
                    entityId: entry.Id,
                    details:
                    [
                        new("field", InspectionDetailValue.FromString("boundsWorld"))
                    ]));
            }
        }
        else
        {
            boundsWorld = new BoundingBox3(entityMin, entityMax);
        }

        FrustumIntersection frustumState;
        string? frustumReason;
        if (boundsWorld is not { } box)
        {
            frustumState = FrustumIntersection.Unknown;
            frustumReason = "Entity world bounds are unavailable.";
        }
        else if (cameraEval.Frustum is not { } frustum)
        {
            frustumState = FrustumIntersection.Unknown;
            frustumReason = cameraEval.FrustumUnavailableReason;
        }
        else
        {
            var worldToClip = cameraEval.WorldToClip;
            frustumState = EvaluateFrustum(in box, in frustum, in worldToClip);
            frustumReason = frustumState == FrustumIntersection.Unknown
                ? "Projected world bounds produced non-finite clip coordinates."
                : null;
        }

        var visibility = new EntityVisibilityInspection(
            drawEnabled: visible,
            frustumIntersection: frustumState,
            frustumUnavailableReason: frustumReason);

        return new EntityInspection(
            entry.Id,
            entry.IdKind,
            positionValid ? position : null,
            visible,
            boundsWorld,
            boundsUnavailableReason,
            visibility,
            parts);
    }

    private static FrustumIntersection EvaluateFrustum(
        in BoundingBox3 worldBounds,
        in ViewFrustum frustum,
        in Matrix4x4 worldToClip)
    {
        var identity = Transform3.Identity;
        if (!frustum.Intersects(in worldBounds, in identity))
            return FrustumIntersection.Outside;

        for (var corner = 0; corner < 8; corner++)
        {
            var point = new Vector4(
                (corner & 1) == 0 ? worldBounds.Min.X : worldBounds.Max.X,
                (corner & 2) == 0 ? worldBounds.Min.Y : worldBounds.Max.Y,
                (corner & 4) == 0 ? worldBounds.Min.Z : worldBounds.Max.Z,
                1f);
            var clip = Vector4.Transform(point, worldToClip);
            if (!IsFinite(clip))
                return FrustumIntersection.Unknown;

            var tol = 1e-5f * (1f + MathF.Abs(clip.X) + MathF.Abs(clip.Y) + MathF.Abs(clip.Z) + MathF.Abs(clip.W));
            var inside = clip.W > 0f &&
                         clip.X >= -clip.W - tol && clip.X <= clip.W + tol &&
                         clip.Y >= -clip.W - tol && clip.Y <= clip.W + tol &&
                         clip.Z >= -tol && clip.Z <= clip.W + tol;
            if (!inside)
                return FrustumIntersection.Partial;
        }

        return FrustumIntersection.Inside;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsFinite(Vector4 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z) && float.IsFinite(value.W);

    private static bool IsFinite(Matrix4x4 m) =>
        float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14) &&
        float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24) &&
        float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34) &&
        float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);
}
