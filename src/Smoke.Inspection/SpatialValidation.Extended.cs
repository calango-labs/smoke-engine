using Smoke.Extensions;
using Smoke.Mathematics;
using Smoke.Navigation;
using Smoke.Physics;
using Smoke.UI;
using System.Numerics;

namespace Smoke.Inspection;

/// <summary>Aggregation policy for multi-point ground support checks.</summary>
public enum GroundSupportPolicy
{
    All,
    Any,
    Majority
}

/// <summary>Planar surface descriptor used to detect coplanar z-fighting suspects.</summary>
public readonly record struct PlanarSurfaceDescriptor(
    string EntityId,
    Vector3 Center,
    Vector3 Normal,
    Vector3 Tangent,
    Vector2 HalfExtents);

public sealed partial class SpatialValidation
{
    // ---- 1. Physics-backed Spawn Checks (Capsule, Sphere, Oriented Box) ----

    /// <summary>
    /// Validates that an upright capsule at <paramref name="feetPosition"/> fits in <paramref name="world"/>
    /// without penetrating obstacles. Allows floor contact within <paramref name="supportClearance"/>.
    /// Does not teleport the character.
    /// </summary>
    public void SpawnCapsule(
        string id,
        PhysicsWorld? world,
        Vector3 feetPosition,
        float radius,
        float height,
        CollisionLayer layerMask = CollisionLayer.All,
        bool ignoreTriggers = true,
        CharacterController? ignoredCharacter = null,
        PhysicsBodyId? ignoredBody = null,
        float supportClearance = 0.005f,
        bool required = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentOutOfRangeException.ThrowIfNotFinite(feetPosition.X);
        ArgumentOutOfRangeException.ThrowIfNotFinite(feetPosition.Y);
        ArgumentOutOfRangeException.ThrowIfNotFinite(feetPosition.Z);
        if (!float.IsFinite(radius) || radius <= 0f)
            throw new ArgumentOutOfRangeException(nameof(radius));
        if (!float.IsFinite(height) || height < radius * 2f)
            throw new ArgumentOutOfRangeException(nameof(height), "Capsule height must be at least 2 * radius.");
        NonNegative(supportClearance);

        Count("spawn_capsule");
        if (world is null)
        {
            Missing(id, "PhysicsWorld is unavailable for capsule spawn validation.", required);
            return;
        }

        // Lift slightly above support surface and inset radius by a tiny epsilon so flush floor contact is allowed,
        // while ceiling, side-wall, and cylindrical-section penetrations are detected accurately.
        var effectiveHalfLength = MathF.Max(0f, (height - 2f * radius) * 0.5f - supportClearance * 0.5f);
        var effectiveRadius = MathF.Max(1e-4f, radius - supportClearance * 0.25f);
        var center = feetPosition + Vector3.UnitY * (radius + effectiveHalfLength + supportClearance);

        var blocked = world.CheckCapsuleOverlap(
            center,
            effectiveRadius,
            effectiveHalfLength,
            layerMask,
            ignoreTriggers,
            ignoredCharacter,
            ignoredBody);

        if (!blocked)
            return;

        _issues.Add(new(
            "SPATIAL_SPAWN_BLOCKED",
            InspectionIssueSeverity.Error,
            $"Capsule spawn at {feetPosition} (r={radius:F3}m, h={height:F3}m) penetrates a collider.",
            id,
            [
                new("feetPosition", InspectionDetailValue.FromVector3(feetPosition)),
                Number("radius", radius),
                Number("height", height),
                Number("supportClearance", supportClearance),
                Text("shape", "capsule")
            ]));
    }

    /// <summary>Validates that a sphere at <paramref name="center"/> does not penetrate colliders in <paramref name="world"/>.</summary>
    public void SpawnSphere(
        string id,
        PhysicsWorld? world,
        Vector3 center,
        float radius,
        CollisionLayer layerMask = CollisionLayer.All,
        bool ignoreTriggers = true,
        CharacterController? ignoredCharacter = null,
        PhysicsBodyId? ignoredBody = null,
        bool required = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentOutOfRangeException.ThrowIfNotFinite(center.X);
        ArgumentOutOfRangeException.ThrowIfNotFinite(center.Y);
        ArgumentOutOfRangeException.ThrowIfNotFinite(center.Z);
        if (!float.IsFinite(radius) || radius <= 0f)
            throw new ArgumentOutOfRangeException(nameof(radius));

        Count("spawn_sphere");
        if (world is null)
        {
            Missing(id, "PhysicsWorld is unavailable for sphere spawn validation.", required);
            return;
        }

        if (!world.CheckSphereOverlap(center, radius, layerMask, ignoreTriggers, ignoredCharacter, ignoredBody))
            return;

        _issues.Add(new(
            "SPATIAL_SPAWN_BLOCKED",
            InspectionIssueSeverity.Error,
            $"Sphere spawn at {center} (r={radius:F3}m) penetrates a collider.",
            id,
            [
                new("center", InspectionDetailValue.FromVector3(center)),
                Number("radius", radius),
                Text("shape", "sphere")
            ]));
    }

    // ---- 2. Multi-point Ground Support with Raycast or Sampler ----

    /// <summary>
    /// Evaluates multiple support points against real downward raycasts in <paramref name="world"/>.
    /// Never substitutes Y=0 for missing samples.
    /// </summary>
    public void GroundSupport(
        string id,
        PhysicsWorld? world,
        IReadOnlyList<Vector3> supportPoints,
        float gapLimit,
        float burialLimit,
        GroundSupportPolicy policy = GroundSupportPolicy.All,
        float probeOriginLift = 0.5f,
        float maxProbeDistance = 5.0f,
        CollisionLayer layerMask = CollisionLayer.All & ~CollisionLayer.Character & ~CollisionLayer.Trigger,
        CharacterController? ignoredCharacter = null,
        bool required = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(supportPoints);
        if (supportPoints.Count == 0)
            throw new ArgumentException("At least one support point is required.", nameof(supportPoints));

        if (world is null)
        {
            Count("ground_support");
            Missing(id, "PhysicsWorld is unavailable for ground support raycasts.", required);
            return;
        }

        GroundSupport(
            id,
            supportPoints,
            point =>
            {
                var origin = point + Vector3.UnitY * probeOriginLift;
                return world.Raycast(origin, -Vector3.UnitY, probeOriginLift + maxProbeDistance, layerMask, ignoredCharacter, out var hit)
                    ? hit.Position.Y
                    : null;
            },
            gapLimit,
            burialLimit,
            policy,
            required);
    }

    /// <summary>Evaluates multiple support points against a caller-supplied height sampler with an explicit aggregation policy.</summary>
    public void GroundSupport(
        string id,
        IReadOnlyList<Vector3> supportPoints,
        Func<Vector3, float?> heightSampler,
        float gapLimit,
        float burialLimit,
        GroundSupportPolicy policy = GroundSupportPolicy.All,
        bool required = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(supportPoints);
        ArgumentNullException.ThrowIfNull(heightSampler);
        if (supportPoints.Count == 0)
            throw new ArgumentException("At least one support point is required.", nameof(supportPoints));
        NonNegative(gapLimit);
        NonNegative(burialLimit);

        Count("ground_support");

        var validCount = 0;
        var missingCount = 0;
        var gapViolations = 0;
        var burialViolations = 0;
        var worstGap = 0.0;
        var worstBurial = 0.0;

        for (var i = 0; i < supportPoints.Count; i++)
        {
            var pt = supportPoints[i];
            ArgumentOutOfRangeException.ThrowIfNotFinite(pt.X);
            ArgumentOutOfRangeException.ThrowIfNotFinite(pt.Y);
            ArgumentOutOfRangeException.ThrowIfNotFinite(pt.Z);

            var sampled = heightSampler(pt);
            if (sampled is not float y)
            {
                missingCount++;
                continue;
            }
            ArgumentOutOfRangeException.ThrowIfNotFinite(y);

            double gap = (double)pt.Y - y;
            if (gap > gapLimit)
            {
                gapViolations++;
                if (gap > worstGap) worstGap = gap;
            }
            else if (gap < -burialLimit)
            {
                burialViolations++;
                if (-gap > worstBurial) worstBurial = -gap;
            }
            else
            {
                validCount++;
            }
        }

        if (missingCount == supportPoints.Count)
        {
            Missing(id, $"All {missingCount} ground support samples missed terrain/colliders.", required);
            return;
        }

        var passed = policy switch
        {
            GroundSupportPolicy.All => validCount == supportPoints.Count,
            GroundSupportPolicy.Any => validCount >= 1,
            GroundSupportPolicy.Majority => validCount * 2 > supportPoints.Count,
            _ => throw new ArgumentOutOfRangeException(nameof(policy))
        };

        if (passed)
            return;

        if (missingCount > 0 && gapViolations == 0 && burialViolations == 0)
        {
            Missing(id, $"Ground support policy '{policy}' failed because {missingCount}/{supportPoints.Count} samples had no ground.", required);
            return;
        }

        var code = burialViolations > 0 && worstBurial >= worstGap ? "SPATIAL_EMBEDDED" : "SPATIAL_GROUND_GAP";
        _issues.Add(new(
            code,
            InspectionIssueSeverity.Error,
            $"Ground support policy '{policy}' failed: valid={validCount}/{supportPoints.Count}, gaps={gapViolations}, buried={burialViolations}, missing={missingCount}.",
            id,
            [
                Text("policy", policy.ToString()),
                new("totalSamples", InspectionDetailValue.FromInt64(supportPoints.Count)),
                new("validSamples", InspectionDetailValue.FromInt64(validCount)),
                new("missingSamples", InspectionDetailValue.FromInt64(missingCount)),
                Number("worstGap", worstGap),
                Number("worstBurial", worstBurial),
                Number("gapLimit", gapLimit),
                Number("burialLimit", burialLimit)
            ]));
    }

    // ---- 3. Camera Obstruction & Interaction Reach ----

    public void CameraObstruction(
        string id,
        PhysicsWorld? world,
        Vector3 cameraEye,
        IReadOnlyList<Vector3> targetSamplePoints,
        CollisionLayer layerMask = CollisionLayer.All & ~CollisionLayer.Trigger,
        CharacterController? ignoredCharacter = null,
        bool required = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(targetSamplePoints);

        Count("camera_obstruction");
        var eval = CameraVisibilityInspector.EvaluateLineOfSight(id, world, cameraEye, targetSamplePoints, layerMask, ignoredCharacter);
        if (eval.LineOfSight == LineOfSightStatus.Unavailable)
        {
            Missing(id, eval.UnavailableReason ?? "Camera sightline check is unavailable.", required);
            return;
        }

        if (eval.LineOfSight == LineOfSightStatus.Clear)
            return;

        _issues.Add(new(
            "SPATIAL_CAMERA_OBSTRUCTED",
            InspectionIssueSeverity.Error,
            $"Camera line of sight to '{id}' is obstructed across all {eval.SampledTargetPoints.Count} sampled point(s).",
            id,
            [
                new("cameraEye", InspectionDetailValue.FromVector3(cameraEye)),
                Number("blockerDistance", eval.BlockerDistance ?? 0.0),
                Text("blockerLayer", eval.BlockerLayer ?? "unknown"),
                new("sampledPoints", InspectionDetailValue.FromInt64(eval.SampledTargetPoints.Count))
            ]));
    }

    /// <summary>
    /// Validates interaction feasibility at an explicit <paramref name="interactionPoint"/> (which may lie outside the target entity's center),
    /// separating distance reach, physical line-of-sight obstruction, and optional NavMesh route reachability.
    /// </summary>
    public void InteractionReach(
        string id,
        Vector3 actorPosition,
        Vector3 interactionPoint,
        float maxReach,
        PhysicsWorld? world = null,
        CollisionLayer sightlineMask = CollisionLayer.All & ~CollisionLayer.Trigger,
        CharacterController? ignoredCharacter = null,
        NavMeshQuery? navQuery = null,
        float navTolerance = 1.0f,
        NavMeshFilterConfig? navFilter = null,
        int navMaxWaypoints = 256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        NonNegative(maxReach);
        Count("interaction");

        var distance = Vector3.Distance(actorPosition, interactionPoint);
        if (distance > maxReach)
        {
            _issues.Add(new(
                "SPATIAL_INTERACTION_OUT_OF_REACH",
                InspectionIssueSeverity.Error,
                $"Interaction point for '{id}' is {distance:F3}m away (maxReach={maxReach:F3}m).",
                id,
                [
                    Number("distance", distance),
                    Number("maxReach", maxReach),
                    new("actorPosition", InspectionDetailValue.FromVector3(actorPosition)),
                    new("interactionPoint", InspectionDetailValue.FromVector3(interactionPoint))
                ]));
        }

        if (world is not null && distance > 1e-4f)
        {
            var dir = (interactionPoint - actorPosition) / distance;
            if (world.Raycast(actorPosition, dir, distance - 1e-3f, sightlineMask, ignoredCharacter, out var hit))
            {
                _issues.Add(new(
                    "SPATIAL_INTERACTION_OBSTRUCTED",
                    InspectionIssueSeverity.Error,
                    $"Interaction sightline to '{id}' is blocked at {hit.Distance:F3}m by layer {hit.Layer}.",
                    id,
                    [
                        Number("blockerDistance", hit.Distance),
                        Text("blockerLayer", hit.Layer.ToString()),
                        new("blockerPoint", InspectionDetailValue.FromVector3(hit.Position))
                    ]));
            }
        }

        if (navQuery is not null)
        {
            var route = NavigationInspectionProvider.QueryRoute(
                id,
                navQuery,
                actorPosition,
                interactionPoint,
                navTolerance,
                navFilter,
                navMaxWaypoints);
            EvaluateNavigationRoute(
                id,
                route,
                unreachableCode: "SPATIAL_INTERACTION_UNREACHABLE",
                required: true,
                extraDetails:
                [
                    new("actorPosition", InspectionDetailValue.FromVector3(actorPosition)),
                    new("interactionPoint", InspectionDetailValue.FromVector3(interactionPoint))
                ]);
        }
    }

    // ---- 5. Scene Hygiene: Duplicates, Scale Bounds, Coplanar Z-Fighting ----

    /// <summary>
    /// Detects duplicate entity candidates sharing primary mesh identity and transform within tolerances,
    /// using spatial cell hashing to avoid O(N^2) all-pairs checks on large batches.
    /// </summary>
    public void SceneDuplicates(
        float positionTolerance = 0.01f,
        float scaleTolerance = 0.01f,
        IReadOnlySet<(string, string)>? intentionalPairs = null,
        float cellSize = 2.0f)
    {
        NonNegative(positionTolerance);
        NonNegative(scaleTolerance);
        if (!float.IsFinite(cellSize) || cellSize <= 0f)
            throw new ArgumentOutOfRangeException(nameof(cellSize));

        Count("scene_duplicates");
        var entities = _snapshot.Entities;
        _candidatesEvaluated += entities.Count;

        var buckets = new Dictionary<(string Mesh, int PartCount, int Cx, int Cy, int Cz), List<EntityInspection>>();
        for (var i = 0; i < entities.Count; i++)
        {
            var e = entities[i];
            if (e.Position is not { } pos || e.Parts.Count == 0)
                continue;
            var mesh = e.Parts[0].MeshName;
            var cx = (int)MathF.Floor(pos.X / cellSize);
            var cy = (int)MathF.Floor(pos.Y / cellSize);
            var cz = (int)MathF.Floor(pos.Z / cellSize);
            var key = (mesh, e.Parts.Count, cx, cy, cz);
            if (!buckets.TryGetValue(key, out var list))
                buckets[key] = list = [];
            list.Add(e);
        }

        var checkedPairs = new HashSet<(string, string)>();
        foreach (var (key, list) in buckets)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var a = list[i];
                for (var dx = -1; dx <= 1; dx++)
                for (var dy = -1; dy <= 1; dy++)
                for (var dz = -1; dz <= 1; dz++)
                {
                    if (!buckets.TryGetValue((key.Mesh, key.PartCount, key.Cx + dx, key.Cy + dy, key.Cz + dz), out var neighbors))
                        continue;
                    for (var j = 0; j < neighbors.Count; j++)
                    {
                        var b = neighbors[j];
                        if (string.CompareOrdinal(a.Id, b.Id) >= 0)
                            continue;
                        var pair = (a.Id, b.Id);
                        if (!checkedPairs.Add(pair))
                            continue;
                        _pairsEvaluated++;

                        if (intentionalPairs is not null && (intentionalPairs.Contains(pair) || intentionalPairs.Contains((b.Id, a.Id))))
                        {
                            _skipped++;
                            continue;
                        }

                        var dist = Vector3.Distance(a.Position!.Value, b.Position!.Value);
                        var scaleDiff = Vector3.Distance(a.Parts[0].Scale, b.Parts[0].Scale);
                        if (dist <= positionTolerance && scaleDiff <= scaleTolerance)
                        {
                            _issues.Add(new(
                                "SPATIAL_DUPLICATE_CANDIDATE",
                                InspectionIssueSeverity.Warning,
                                $"Entity '{a.Id}' and '{b.Id}' share mesh '{key.Mesh}' and nearly identical transform (dist={dist:F4}m).",
                                a.Id,
                                [
                                    Text("other", b.Id),
                                    Text("meshName", key.Mesh),
                                    Number("distance", dist),
                                    Number("scaleDiff", scaleDiff)
                                ]));
                        }
                    }
                }
            }
        }
    }

    /// <summary>Validates that every inspected entity part scale lies within [<paramref name="minScale"/>, <paramref name="maxScale"/>].</summary>
    public void SceneScaleBounds(float minScale, float maxScale, IReadOnlySet<string>? excludedEntityIds = null)
    {
        if (!float.IsFinite(minScale) || minScale <= 0f)
            throw new ArgumentOutOfRangeException(nameof(minScale));
        if (!float.IsFinite(maxScale) || maxScale < minScale)
            throw new ArgumentOutOfRangeException(nameof(maxScale));

        Count("scene_scale");
        var entities = _snapshot.Entities;
        _candidatesEvaluated += entities.Count;

        for (var i = 0; i < entities.Count; i++)
        {
            var e = entities[i];
            if (excludedEntityIds is not null && excludedEntityIds.Contains(e.Id))
            {
                _skipped++;
                continue;
            }

            for (var p = 0; p < e.Parts.Count; p++)
            {
                var scale = e.Parts[p].Scale;
                var minAxis = MathF.Min(MathF.Abs(scale.X), MathF.Min(MathF.Abs(scale.Y), MathF.Abs(scale.Z)));
                var maxAxis = MathF.Max(MathF.Abs(scale.X), MathF.Max(MathF.Abs(scale.Y), MathF.Abs(scale.Z)));
                if (minAxis < minScale || maxAxis > maxScale)
                {
                    _issues.Add(new(
                        "SPATIAL_SCALE_OUT_OF_BOUNDS",
                        InspectionIssueSeverity.Error,
                        $"Entity '{e.Id}' part {p} scale {scale} is outside [{minScale}, {maxScale}].",
                        e.Id,
                        [
                            new("partIndex", InspectionDetailValue.FromInt64(p)),
                            new("scale", InspectionDetailValue.FromVector3(scale)),
                            Number("minScale", minScale),
                            Number("maxScale", maxScale)
                        ]));
                }
            }
        }
    }

    /// <summary>
    /// Detects coplanar overlapping planar surfaces that risk z-fighting. AABB overlap alone never triggers this rule.
    /// Emits warnings (suspects) unless <c>warningsAsErrors</c> is enabled. Uses spatial cell bucketing.
    /// </summary>
    public void SceneZFighting(
        IReadOnlyList<PlanarSurfaceDescriptor> surfaces,
        float planeOffsetTolerance = 0.002f,
        float minNormalAlignmentCosine = 0.9995f,
        float minOverlapExtent = 0.001f,
        IReadOnlySet<(string, string)>? excludedPairs = null,
        float cellSize = 4.0f)
    {
        ArgumentNullException.ThrowIfNull(surfaces);
        NonNegative(planeOffsetTolerance);
        NonNegative(minOverlapExtent);
        if (!float.IsFinite(cellSize) || cellSize <= 0f)
            throw new ArgumentOutOfRangeException(nameof(cellSize));

        Count("scene_zfighting");
        _candidatesEvaluated += surfaces.Count;

        var buckets = new Dictionary<(int Cx, int Cy, int Cz), List<int>>();
        for (var i = 0; i < surfaces.Count; i++)
        {
            var s = surfaces[i];
            var r = MathF.Max(s.HalfExtents.X, s.HalfExtents.Y);
            var minX = (int)MathF.Floor((s.Center.X - r) / cellSize);
            var maxX = (int)MathF.Floor((s.Center.X + r) / cellSize);
            var minY = (int)MathF.Floor((s.Center.Y - r) / cellSize);
            var maxY = (int)MathF.Floor((s.Center.Y + r) / cellSize);
            var minZ = (int)MathF.Floor((s.Center.Z - r) / cellSize);
            var maxZ = (int)MathF.Floor((s.Center.Z + r) / cellSize);

            for (var cx = minX; cx <= maxX; cx++)
            for (var cy = minY; cy <= maxY; cy++)
            for (var cz = minZ; cz <= maxZ; cz++)
            {
                var key = (cx, cy, cz);
                if (!buckets.TryGetValue(key, out var list))
                    buckets[key] = list = [];
                list.Add(i);
            }
        }

        var evaluated = new HashSet<(int, int)>();
        foreach (var list in buckets.Values)
        {
            for (var ii = 0; ii < list.Count; ii++)
            {
                var i = list[ii];
                for (var jj = ii + 1; jj < list.Count; jj++)
                {
                    var j = list[jj];
                    var aIdx = Math.Min(i, j);
                    var bIdx = Math.Max(i, j);
                    if (!evaluated.Add((aIdx, bIdx)))
                        continue;

                    var a = surfaces[aIdx];
                    var b = surfaces[bIdx];
                    if (string.Equals(a.EntityId, b.EntityId, StringComparison.Ordinal))
                        continue;

                    _pairsEvaluated++;
                    var idPair = string.CompareOrdinal(a.EntityId, b.EntityId) <= 0
                        ? (a.EntityId, b.EntityId)
                        : (b.EntityId, a.EntityId);
                    if (excludedPairs is not null && (excludedPairs.Contains(idPair) || excludedPairs.Contains((idPair.Item2, idPair.Item1))))
                    {
                        _skipped++;
                        continue;
                    }

                    var nA = Vector3.Normalize(a.Normal);
                    var nB = Vector3.Normalize(b.Normal);
                    if (MathF.Abs(Vector3.Dot(nA, nB)) < minNormalAlignmentCosine)
                        continue;

                    var delta = b.Center - a.Center;
                    var planeDistance = MathF.Abs(Vector3.Dot(delta, nA));
                    if (planeDistance > planeOffsetTolerance)
                        continue;

                    // Project both oriented quads onto surface A's tangent/bitangent basis (2D OBB SAT).
                    var tA = Vector3.Normalize(a.Tangent - nA * Vector3.Dot(a.Tangent, nA));
                    var bA = Vector3.Cross(nA, tA);
                    var tB = Vector3.Normalize(b.Tangent - nA * Vector3.Dot(b.Tangent, nA));
                    var bB = Vector3.Cross(nA, tB);

                    var centerBInA = new Vector2(Vector3.Dot(delta, tA), Vector3.Dot(delta, bA));
                    var projBX = MathF.Abs(Vector3.Dot(tB, tA)) * b.HalfExtents.X + MathF.Abs(Vector3.Dot(bB, tA)) * b.HalfExtents.Y;
                    var projBY = MathF.Abs(Vector3.Dot(tB, bA)) * b.HalfExtents.X + MathF.Abs(Vector3.Dot(bB, bA)) * b.HalfExtents.Y;

                    var overlapX = (a.HalfExtents.X + projBX) - MathF.Abs(centerBInA.X);
                    var overlapY = (a.HalfExtents.Y + projBY) - MathF.Abs(centerBInA.Y);
                    if (overlapX > minOverlapExtent && overlapY > minOverlapExtent)
                    {
                        _issues.Add(new(
                            "SPATIAL_ZFIGHTING_SUSPECT",
                            InspectionIssueSeverity.Warning,
                            $"Coplanar surfaces on '{idPair.Item1}' and '{idPair.Item2}' overlap within {planeDistance:F5}m (overlap {overlapX:F3}x{overlapY:F3}m).",
                            idPair.Item1,
                            [
                                Text("other", idPair.Item2),
                                Number("planeDistance", planeDistance),
                                Number("overlapX", overlapX),
                                Number("overlapY", overlapY)
                            ]));
                    }
                }
            }
        }
    }

    // ---- 6. UI / HUD Layout Validation ----

    public void UISafeArea(UISubsystemInspection? ui, UIRect safeArea, float tolerance = 0.5f, bool required = true)
    {
        NonNegative(tolerance);
        Count("ui_safe_area");
        if (ui is null || !ui.Available)
        {
            Missing("ui", ui?.UnavailableReason ?? "UI layout inspection is unavailable.", required);
            return;
        }

        _candidatesEvaluated += ui.Elements.Count;
        for (var i = 0; i < ui.Elements.Count; i++)
        {
            var el = ui.Elements[i];
            if (!el.Visible || el.Bounds.IsEmpty)
                continue;

            var effective = el.ClipBounds is { IsEmpty: false } clip ? IntersectRect(el.Bounds, clip) : el.Bounds;
            if (effective.IsEmpty)
                continue;

            if (effective.X < safeArea.X - tolerance ||
                effective.Y < safeArea.Y - tolerance ||
                effective.Right > safeArea.Right + tolerance ||
                effective.Bottom > safeArea.Bottom + tolerance)
            {
                _issues.Add(new(
                    "UI_OUTSIDE_SAFE_AREA",
                    InspectionIssueSeverity.Error,
                    $"UI element '{el.Id}' ({effective.X:F1},{effective.Y:F1},{effective.Width:F1}x{effective.Height:F1}) exceeds safe area ({safeArea.X:F1},{safeArea.Y:F1},{safeArea.Width:F1}x{safeArea.Height:F1}).",
                    el.Id,
                    [
                        Number("dpiScale", ui.DpiScale),
                        Number("x", effective.X),
                        Number("y", effective.Y),
                        Number("right", effective.Right),
                        Number("bottom", effective.Bottom)
                    ]));
            }
        }
    }

    public void UIOverlap(
        UISubsystemInspection? ui,
        float tolerance = 0.5f,
        IReadOnlySet<(string, string)>? excludedPairs = null,
        bool required = true)
    {
        NonNegative(tolerance);
        Count("ui_overlap");
        if (ui is null || !ui.Available)
        {
            Missing("ui", ui?.UnavailableReason ?? "UI layout inspection is unavailable.", required);
            return;
        }

        var visible = new List<UIElementInspection>(ui.Elements.Count);
        for (var i = 0; i < ui.Elements.Count; i++)
        {
            var el = ui.Elements[i];
            if (el.Visible && !el.Bounds.IsEmpty && !el.IsScrollContainer)
                visible.Add(el);
        }

        _candidatesEvaluated += visible.Count;
        for (var i = 0; i < visible.Count; i++)
        {
            var a = visible[i];
            var rectA = a.ClipBounds is { IsEmpty: false } ca ? IntersectRect(a.Bounds, ca) : a.Bounds;
            if (rectA.IsEmpty) continue;

            for (var j = i + 1; j < visible.Count; j++)
            {
                var b = visible[j];
                _pairsEvaluated++;
                if (a.IntentionalOverlap || b.IntentionalOverlap)
                {
                    _skipped++;
                    continue;
                }
                if (excludedPairs is not null && (excludedPairs.Contains((a.Id, b.Id)) || excludedPairs.Contains((b.Id, a.Id))))
                {
                    _skipped++;
                    continue;
                }

                var rectB = b.ClipBounds is { IsEmpty: false } cb ? IntersectRect(b.Bounds, cb) : b.Bounds;
                if (rectB.IsEmpty) continue;

                var inter = IntersectRect(rectA, rectB);
                if (inter.Width > tolerance && inter.Height > tolerance)
                {
                    _issues.Add(new(
                        "UI_OVERLAP",
                        InspectionIssueSeverity.Error,
                        $"UI elements '{a.Id}' and '{b.Id}' overlap by {inter.Width:F1}x{inter.Height:F1}px.",
                        a.Id,
                        [
                            Text("other", b.Id),
                            Number("overlapWidth", inter.Width),
                            Number("overlapHeight", inter.Height),
                            Number("dpiScale", ui.DpiScale)
                        ]));
                }
            }
        }
    }

    public void UITextTruncation(UISubsystemInspection? ui, float tolerance = 0.5f, bool required = true)
    {
        NonNegative(tolerance);
        Count("ui_text_truncation");
        if (ui is null || !ui.Available)
        {
            Missing("ui", ui?.UnavailableReason ?? "UI layout inspection is unavailable.", required);
            return;
        }

        _candidatesEvaluated += ui.Elements.Count;
        for (var i = 0; i < ui.Elements.Count; i++)
        {
            var el = ui.Elements[i];
            if (!el.Visible || el.AllowsWrapping || el.HasEllipsis)
                continue;
            if (el.MeasuredTextWidth is not float measured || el.AvailableTextWidth is not float available)
                continue;

            if (measured > available + tolerance)
            {
                _issues.Add(new(
                    "UI_TEXT_TRUNCATED",
                    InspectionIssueSeverity.Error,
                    $"UI text in '{el.Id}' measures {measured:F1}px, exceeding available width {available:F1}px.",
                    el.Id,
                    [
                        Number("measuredWidth", measured),
                        Number("availableWidth", available),
                        Number("overflow", measured - available),
                        Number("dpiScale", ui.DpiScale)
                    ]));
            }
        }
    }

    private static UIRect IntersectRect(UIRect a, UIRect b)
    {
        var x = MathF.Max(a.X, b.X);
        var y = MathF.Max(a.Y, b.Y);
        var right = MathF.Min(a.Right, b.Right);
        var bottom = MathF.Min(a.Bottom, b.Bottom);
        return right > x && bottom > y ? new UIRect(x, y, right - x, bottom - y) : default;
    }
}
