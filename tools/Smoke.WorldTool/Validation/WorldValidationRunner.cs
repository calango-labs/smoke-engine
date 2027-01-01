using Smoke.Inspection;
using Smoke.Mathematics;
using Smoke.Navigation;
using Smoke.Physics;
using System.Globalization;
using System.Numerics;

namespace Smoke.WorldTool.Validation;

/// <summary>Execution result pairing the deterministic JSON report with non-serialized runtime resource counters.</summary>
public sealed record WorldValidationExecutionResult(
    WorldValidationPipelineReport Report,
    int PhysicsWorldsCreated,
    int PhysicsWorldsDisposed,
    int NavMeshesBuilt);

/// <summary>
/// Orchestrates modular, headless 3D world validation across structure, spatial, physics, and navigation groups.
/// Initializes optional subsystems lazily so disabled groups perform zero unnecessary work.
/// </summary>
public static class WorldValidationRunner
{
    public static WorldValidationExecutionResult Run(
        string inputPath,
        WorldValidationRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        options ??= new WorldValidationRunOptions();
        ValidateRunOptions(options);

        var fullInputPath = Path.GetFullPath(inputPath);
        if (!File.Exists(fullInputPath))
            throw new FileNotFoundException($"Input world file not found: '{inputPath}'.", inputPath);

        var detectedFormat = WorldValidationLoader.DetectInputFormat(fullInputPath);
        var inputName = Path.GetFileName(fullInputPath);
        var worldId = Path.GetFileNameWithoutExtension(fullInputPath);

        var allDiagnostics = new List<WorldValidationDiagnosticItem>();
        var groupOutcomes = new List<WorldValidationGroupOutcome>(4);

        var physicsCreated = 0;
        var physicsDisposed = 0;
        var navMeshesBuilt = 0;
        var structuralFatalError = false;

        // ---- 1. Structure group ----
        if (options.Groups.HasFlag(WorldValidationGroups.Structure))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (structDiags, resolvedWorldId, resolvedFormat, structChecks) =
                WorldValidationLoader.RunStructuralValidation(fullInputPath, options, cancellationToken);

            worldId = resolvedWorldId;
            detectedFormat = resolvedFormat;
            allDiagnostics.AddRange(structDiags);

            structuralFatalError = structDiags.Any(static d => d.Code is
                "GLB_FILE_NOT_FOUND" or "GLB_TRUNCATED_HEADER" or "GLB_INVALID_HEADER" or
                "GLB_LENGTH_MISMATCH" or "GLB_INVALID_JSON_CHUNK" or "GLB_MALFORMED_JSON" or
                "GLB_PARSE_ERROR" or "GLB_IMPORT_ERROR" or "GLB_UNSUPPORTED_FEATURE" or
                "COOKED_INDEX_INVALID" or "COOKED_REGION_INVALID" or "COOKED_REGION_FILE_MISSING" or
                "REGION_FILE_NOT_FOUND");

            groupOutcomes.Add(BuildGroupOutcome("structure", structChecks, structDiags, options.WarningsAsErrors, null));
        }
        else
        {
            groupOutcomes.Add(SkippedGroup("structure", "Disabled by caller."));
        }

        var needSpatial = options.Groups.HasFlag(WorldValidationGroups.Spatial);
        var needPhysics = options.Groups.HasFlag(WorldValidationGroups.Physics);
        var needNavigation = options.Groups.HasFlag(WorldValidationGroups.Navigation);

        LoadedValidationWorld? loadedWorld = null;
        if ((needSpatial || needPhysics || needNavigation) && !structuralFatalError)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                loadedWorld = WorldValidationLoader.LoadForValidation(
                    fullInputPath,
                    options,
                    includeMeshTriangles: needNavigation,
                    cancellationToken);
                worldId = loadedWorld.WorldId;
                detectedFormat = loadedWorld.InputFormat;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or System.Text.Json.JsonException)
            {
                structuralFatalError = true;
                allDiagnostics.Add(new WorldValidationDiagnosticItem(
                    Code: "WORLD_LOAD_FAILED",
                    Severity: "error",
                    Group: "structure",
                    Message: $"Unable to load world geometry/metadata for validation: {ex.Message}",
                    RelativeFile: inputName));
            }
        }

        var physicsByRegion = new Dictionary<string, PhysicsWorld>(StringComparer.Ordinal);
        var navByRegion = new Dictionary<string, NavMeshWorld>(StringComparer.Ordinal);
        NavMeshWorld? combinedNavMesh = null;

        try
        {
            // Helper to lazily construct PhysicsWorld for a region only when a physics check actually needs it.
            PhysicsWorld GetOrBuildPhysics(ValidationRegion region)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (physicsByRegion.TryGetValue(region.RegionId, out var existing))
                    return existing;

                var pw = BuildRegionPhysics(region, cancellationToken);
                physicsByRegion[region.RegionId] = pw;
                physicsCreated++;
                options.PhaseObserver?.Invoke($"physics-created:{region.RegionId}");
                return pw;
            }

            // Helper to lazily construct NavMeshWorld for a single region or the combined multi-region world.
            NavMeshWorld GetOrBuildRegionNav(ValidationRegion region)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (navByRegion.TryGetValue(region.RegionId, out var existing))
                    return existing;

                var nav = BuildNavMesh([region], options.Config.Navigation, cancellationToken);
                navByRegion[region.RegionId] = nav;
                navMeshesBuilt++;
                return nav;
            }

            NavMeshWorld GetOrBuildCombinedNav(LoadedValidationWorld world)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (combinedNavMesh is not null)
                    return combinedNavMesh;

                if (world.Regions.Length == 1)
                {
                    combinedNavMesh = GetOrBuildRegionNav(world.Regions[0]);
                    return combinedNavMesh;
                }

                combinedNavMesh = BuildNavMesh(world.Regions, options.Config.Navigation, cancellationToken);
                navMeshesBuilt++;
                return combinedNavMesh;
            }

            // ---- 2. Spatial group (metadata & geometric bounds, no PhysicsWorld or NavMesh required) ----
            if (!needSpatial)
            {
                groupOutcomes.Add(SkippedGroup("spatial", "Disabled by caller."));
            }
            else if (structuralFatalError || loadedWorld is null)
            {
                groupOutcomes.Add(UnavailableGroup("spatial", "Skipped because world could not be loaded."));
            }
            else
            {
                var spatialDiags = new List<WorldValidationDiagnosticItem>();
                var spatialChecks = RunSpatialChecks(loadedWorld, options, spatialDiags, cancellationToken);
                allDiagnostics.AddRange(spatialDiags);
                groupOutcomes.Add(spatialChecks == 0 && spatialDiags.Count == 0
                    ? SkippedGroup("spatial", "No spatial rules configured.")
                    : BuildGroupOutcome("spatial", spatialChecks, spatialDiags, options.WarningsAsErrors, null));
            }

            // ---- 3. Physics group (real PhysicsWorld collision/raycast checks via Smoke.Inspection) ----
            if (!needPhysics)
            {
                groupOutcomes.Add(SkippedGroup("physics", "Disabled by caller."));
            }
            else if (structuralFatalError || loadedWorld is null)
            {
                groupOutcomes.Add(UnavailableGroup("physics", "Skipped because world could not be loaded."));
            }
            else
            {
                var physicsDiags = new List<WorldValidationDiagnosticItem>();
                var physicsChecks = RunPhysicsChecks(
                    loadedWorld,
                    options,
                    GetOrBuildPhysics,
                    needNavigation ? GetOrBuildRegionNav : null,
                    physicsDiags,
                    cancellationToken);
                allDiagnostics.AddRange(physicsDiags);
                groupOutcomes.Add(physicsChecks == 0 && physicsDiags.Count == 0
                    ? SkippedGroup("physics", "No physics rules configured.")
                    : BuildGroupOutcome("physics", physicsChecks, physicsDiags, options.WarningsAsErrors, null));
            }

            // ---- 4. Navigation group (NavMeshQuery.PlanPath + NavigationInspectionProvider) ----
            if (!needNavigation)
            {
                groupOutcomes.Add(SkippedGroup("navigation", "Disabled by caller."));
            }
            else if (structuralFatalError || loadedWorld is null)
            {
                groupOutcomes.Add(UnavailableGroup("navigation", "Skipped because world could not be loaded."));
            }
            else
            {
                var navDiags = new List<WorldValidationDiagnosticItem>();
                var navChecks = RunNavigationChecks(
                    loadedWorld,
                    options,
                    GetOrBuildRegionNav,
                    GetOrBuildCombinedNav,
                    navDiags,
                    cancellationToken);
                allDiagnostics.AddRange(navDiags);
                groupOutcomes.Add(navChecks == 0 && navDiags.Count == 0
                    ? SkippedGroup("navigation", "No navigation rules or declared portals to validate.")
                    : BuildGroupOutcome("navigation", navChecks, navDiags, options.WarningsAsErrors, null));
            }
        }
        finally
        {
            foreach (var (regionId, pw) in physicsByRegion)
            {
                pw.Dispose();
                physicsDisposed++;
                options.PhaseObserver?.Invoke($"physics-disposed:{regionId}");
            }
        }

        var report = BuildFinalReport(inputName, detectedFormat, worldId, options, groupOutcomes, allDiagnostics);
        return new WorldValidationExecutionResult(report, physicsCreated, physicsDisposed, navMeshesBuilt);
    }

    private static int RunSpatialChecks(
        LoadedValidationWorld world,
        WorldValidationRunOptions options,
        List<WorldValidationDiagnosticItem> diagnostics,
        CancellationToken cancellationToken)
    {
        var cfg = options.Config.Spatial;
        var checksExecuted = 0;

        var hasSpatialRules =
            cfg.ForbiddenOverlaps.Length > 0 ||
            cfg.ScaleBounds is not null ||
            cfg.DimensionBounds is not null ||
            cfg.Clearances.Length > 0 ||
            cfg.Duplicates is not null;

        if (!hasSpatialRules)
            return 0;

        var entityById = BuildEntityLookup(world);

        // Build per-region snapshots for Smoke.Inspection.SpatialValidation
        foreach (var region in world.Regions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = BuildInspectionSnapshot(world.WorldId, region);
            var validator = new SpatialValidation(snapshot, options.WarningsAsErrors);

            if (cfg.ScaleBounds is { } scaleRule)
            {
                var excluded = new HashSet<string>(scaleRule.ExcludedSemanticIds, StringComparer.Ordinal);
                validator.SceneScaleBounds(scaleRule.MinScale, scaleRule.MaxScale, excluded);
                checksExecuted++;
            }

            if (cfg.Duplicates is { } dupRule)
            {
                var intentional = ParsePairs(dupRule.IntentionalPairs);
                validator.SceneDuplicates(dupRule.PositionTolerance, dupRule.ScaleTolerance, intentional, dupRule.CellSize);
                checksExecuted++;
            }

            if (cfg.DimensionBounds is { } dimRule)
            {
                var excluded = new HashSet<string>(dimRule.ExcludedSemanticIds, StringComparer.Ordinal);
                foreach (var entity in region.Entities)
                {
                    if (!entity.HasMesh && !entity.HasCollision)
                        continue;
                    if (excluded.Contains(entity.EffectiveId))
                        continue;

                    checksExecuted++;
                    var extent = entity.WorldBoundsMax - entity.WorldBoundsMin;
                    var minAxis = MathF.Min(extent.X, MathF.Min(extent.Y, extent.Z));
                    var maxAxis = MathF.Max(extent.X, MathF.Max(extent.Y, extent.Z));
                    if (minAxis < dimRule.MinExtentMeters || maxAxis > dimRule.MaxExtentMeters)
                    {
                        diagnostics.Add(new WorldValidationDiagnosticItem(
                            Code: "SPATIAL_DIMENSION_OUT_OF_BOUNDS",
                            Severity: "error",
                            Group: "spatial",
                            Message: $"Entity '{entity.EffectiveId}' dimensions ({extent.X:F3}x{extent.Y:F3}x{extent.Z:F3}m) are outside [{dimRule.MinExtentMeters:F3}, {dimRule.MaxExtentMeters:F3}]m.",
                            ElementId: entity.EffectiveId,
                            RegionId: region.RegionId,
                            RelativeFile: entity.RelativeFile,
                            Position: ToArray(entity.WorldPosition),
                            BoundsMin: ToArray(entity.WorldBoundsMin),
                            BoundsMax: ToArray(entity.WorldBoundsMax),
                            QueryData: new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["minExtentMeters"] = dimRule.MinExtentMeters.ToString("G", CultureInfo.InvariantCulture),
                                ["maxExtentMeters"] = dimRule.MaxExtentMeters.ToString("G", CultureInfo.InvariantCulture),
                                ["observedMinAxis"] = minAxis.ToString("F4", CultureInfo.InvariantCulture),
                                ["observedMaxAxis"] = maxAxis.ToString("F4", CultureInfo.InvariantCulture)
                            }));
                    }
                }
            }

            // Explicit forbidden overlaps within this region
            foreach (var overlapRule in cfg.ForbiddenOverlaps)
            {
                var excludedPairs = ParsePairs(overlapRule.ExcludedPairs);
                var pairs = ResolveOverlapPairs(region, overlapRule);
                foreach (var (first, second) in pairs)
                {
                    if (excludedPairs.Contains((first.EffectiveId, second.EffectiveId)) ||
                        excludedPairs.Contains((second.EffectiveId, first.EffectiveId)))
                    {
                        continue;
                    }

                    checksExecuted++;
                    validator.Overlap(first.EffectiveId, second.EffectiveId, overlapRule.Tolerance);
                }
            }

            // Explicit clearance checks
            foreach (var clearRule in cfg.Clearances)
            {
                if (!string.IsNullOrWhiteSpace(clearRule.SemanticId))
                {
                    var match = region.Entities.FirstOrDefault(e => string.Equals(e.SemanticId, clearRule.SemanticId, StringComparison.Ordinal));
                    if (match is null)
                        continue;

                    var size = match.WorldBoundsMax - match.WorldBoundsMin;
                    var width = clearRule.OpeningWidth ?? MathF.Max(size.X, size.Z);
                    var height = clearRule.OpeningHeight ?? size.Y;
                    validator.Clearance(
                        string.IsNullOrWhiteSpace(clearRule.Id) ? match.EffectiveId : clearRule.Id,
                        new Vector2(width, height),
                        new Vector2(clearRule.AgentWidth, clearRule.AgentHeight),
                        new Vector2(clearRule.MarginWidth, clearRule.MarginHeight));
                    checksExecuted++;
                }
                else if (region == world.Regions[0] && clearRule.OpeningWidth is float ow && clearRule.OpeningHeight is float oh)
                {
                    validator.Clearance(
                        string.IsNullOrWhiteSpace(clearRule.Id) ? "clearance" : clearRule.Id,
                        new Vector2(ow, oh),
                        new Vector2(clearRule.AgentWidth, clearRule.AgentHeight),
                        new Vector2(clearRule.MarginWidth, clearRule.MarginHeight));
                    checksExecuted++;
                }
            }

            AppendInspectionIssues(validator.Issues, "spatial", region, entityById, diagnostics,
                promoteOverlapToError: cfg.ForbiddenOverlaps.Any(static r => r.TreatAsError));
        }

        return checksExecuted;
    }

    private static int RunPhysicsChecks(
        LoadedValidationWorld world,
        WorldValidationRunOptions options,
        Func<ValidationRegion, PhysicsWorld> getPhysics,
        Func<ValidationRegion, NavMeshWorld>? getRegionNav,
        List<WorldValidationDiagnosticItem> diagnostics,
        CancellationToken cancellationToken)
    {
        var cfg = options.Config.Spatial;
        if (cfg.Placements.Length == 0 && cfg.Interactions.Length == 0)
            return 0;

        var checksExecuted = 0;
        var entityById = BuildEntityLookup(world);
        var regionById = world.Regions.ToDictionary(static r => r.RegionId, StringComparer.Ordinal);
        var navFilters = BuildNavFilters(options.Config.Navigation);

        // ---- Placement / character-volume / ground-support checks ----
        foreach (var rule in cfg.Placements)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targets = SelectEntities(world, rule.SemanticId, rule.Role, rule.RegionId);
            if (targets.Count == 0)
            {
                if (!string.IsNullOrWhiteSpace(rule.SemanticId) && rule.Required)
                {
                    checksExecuted++;
                    diagnostics.Add(new WorldValidationDiagnosticItem(
                        Code: "VALIDATION_TARGET_NOT_FOUND",
                        Severity: "error",
                        Group: "physics",
                        Message: $"Placement rule '{rule.Id ?? rule.SemanticId}' could not find entity '{rule.SemanticId}'.",
                        ElementId: rule.SemanticId,
                        RegionId: rule.RegionId));
                }
                continue;
            }

            foreach (var target in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var region = regionById[target.RegionId];
                var physics = getPhysics(region);
                var snapshot = BuildInspectionSnapshot(world.WorldId, region);
                var validator = new SpatialValidation(snapshot, options.WarningsAsErrors);
                var checkId = rule.Id is not null && targets.Count == 1 ? rule.Id : target.EffectiveId;

                if (rule.CapsuleRadius is float cRad && rule.CapsuleHeight is float cHeight)
                {
                    checksExecuted++;
                    validator.SpawnCapsule(
                        checkId,
                        physics,
                        target.WorldPosition,
                        cRad,
                        cHeight,
                        supportClearance: rule.SupportClearance,
                        required: rule.Required);
                }
                else if (rule.SphereRadius is float sRad)
                {
                    checksExecuted++;
                    validator.SpawnSphere(
                        checkId,
                        physics,
                        target.WorldPosition,
                        sRad,
                        required: rule.Required);
                }
                else if (rule.CheckInsideCollider)
                {
                    checksExecuted++;
                    // Point-inside-collider probe lifted slightly above floor contact
                    var probePos = target.WorldPosition + Vector3.UnitY * MathF.Max(rule.SupportClearance, 0.02f);
                    validator.SpawnSphere(
                        checkId,
                        physics,
                        probePos,
                        radius: 0.01f,
                        required: rule.Required);
                }

                if (rule.RequireGroundSupport)
                {
                    checksExecuted++;
                    var policy = WorldValidationRunOptions.ParseGroundPolicy(rule.GroundPolicy);
                    validator.GroundSupport(
                        checkId,
                        physics,
                        [target.WorldPosition],
                        rule.GroundGapLimit,
                        rule.GroundBurialLimit,
                        policy,
                        rule.GroundProbeLift,
                        rule.GroundMaxProbeDistance,
                        required: rule.Required);
                }

                AppendInspectionIssues(validator.Issues, "physics", region, entityById, diagnostics);
            }
        }

        // ---- Interaction reachability checks ----
        foreach (var rule in cfg.Interactions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targets = SelectEntities(world, rule.TargetSemanticId, rule.TargetRole, rule.RegionId);
            if (targets.Count == 0)
            {
                if (!string.IsNullOrWhiteSpace(rule.TargetSemanticId) && rule.Required)
                {
                    checksExecuted++;
                    diagnostics.Add(new WorldValidationDiagnosticItem(
                        Code: "VALIDATION_TARGET_NOT_FOUND",
                        Severity: "error",
                        Group: "physics",
                        Message: $"Interaction rule '{rule.Id ?? rule.TargetSemanticId}' could not find target '{rule.TargetSemanticId}'.",
                        ElementId: rule.TargetSemanticId,
                        RegionId: rule.RegionId));
                }
                continue;
            }

            foreach (var target in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var region = regionById[target.RegionId];
                var physics = getPhysics(region);
                var snapshot = BuildInspectionSnapshot(world.WorldId, region);
                var validator = new SpatialValidation(snapshot, options.WarningsAsErrors);
                var checkId = rule.Id is not null && targets.Count == 1 ? rule.Id : target.EffectiveId;

                Vector3 actorPos;
                if (!string.IsNullOrWhiteSpace(rule.ActorSemanticId))
                {
                    if (!entityById.TryGetValue(rule.ActorSemanticId, out var actorEntity))
                    {
                        checksExecuted++;
                        diagnostics.Add(new WorldValidationDiagnosticItem(
                            Code: "VALIDATION_TARGET_NOT_FOUND",
                            Severity: "error",
                            Group: "physics",
                            Message: $"Interaction rule '{checkId}' could not find actor '{rule.ActorSemanticId}'.",
                            ElementId: rule.ActorSemanticId,
                            RegionId: region.RegionId));
                        continue;
                    }
                    actorPos = actorEntity.WorldPosition;
                }
                else if (rule.ActorOffset is { Length: 3 } off)
                {
                    actorPos = target.WorldPosition + new Vector3(off[0], off[1], off[2]);
                }
                else
                {
                    checksExecuted++;
                    diagnostics.Add(new WorldValidationDiagnosticItem(
                        Code: "VALIDATION_CONFIG_INVALID",
                        Severity: "error",
                        Group: "physics",
                        Message: $"Interaction rule '{checkId}' requires either 'actorSemanticId' or a 3-element 'actorOffset'.",
                        ElementId: target.EffectiveId,
                        RegionId: region.RegionId));
                    continue;
                }

                NavMeshQuery? navQuery = null;
                if (rule.CheckNavigation)
                {
                    if (getRegionNav is null)
                    {
                        if (rule.Required)
                        {
                            checksExecuted++;
                            diagnostics.Add(new WorldValidationDiagnosticItem(
                                Code: "SPATIAL_INCONCLUSIVE",
                                Severity: "error",
                                Group: "physics",
                                Message: $"Interaction rule '{checkId}' requires navigation, but navigation group is disabled.",
                                ElementId: target.EffectiveId,
                                RegionId: region.RegionId,
                                Position: ToArray(target.WorldPosition)));
                            continue;
                        }
                    }
                    else
                    {
                        navQuery = CreateConfiguredQuery(getRegionNav(region), options, null);
                    }
                }

                NavMeshFilterConfig? filter = ResolveFilter(rule.NavFilter, navFilters);
                checksExecuted++;
                validator.InteractionReach(
                    checkId,
                    actorPos,
                    target.WorldPosition,
                    rule.MaxReach,
                    world: rule.CheckLineOfSight ? physics : null,
                    navQuery: navQuery,
                    navTolerance: options.NavToleranceOverride ?? rule.NavTolerance,
                    navFilter: filter);

                AppendInspectionIssues(validator.Issues, "physics", region, entityById, diagnostics);
            }
        }

        return checksExecuted;
    }

    private static int RunNavigationChecks(
        LoadedValidationWorld world,
        WorldValidationRunOptions options,
        Func<ValidationRegion, NavMeshWorld> getRegionNav,
        Func<LoadedValidationWorld, NavMeshWorld> getCombinedNav,
        List<WorldValidationDiagnosticItem> diagnostics,
        CancellationToken cancellationToken)
    {
        var cfg = options.Config.Navigation;
        var portalRole = options.Config.MappingProfile.PortalRole;
        var excludedPortals = new HashSet<string>(cfg.ExcludedPortalIds, StringComparer.Ordinal);
        var entityById = BuildEntityLookup(world);
        var regionById = world.Regions.ToDictionary(static r => r.RegionId, StringComparer.Ordinal);
        var navFilters = BuildNavFilters(cfg);

        // Collect declared cross-region portals if VerifyDeclaredPortals is enabled
        var declaredPortalPairs = new List<(ValidationEntity From, ValidationEntity To)>();
        if (cfg.VerifyDeclaredPortals)
        {
            foreach (var region in world.Regions)
            {
                foreach (var entity in region.Entities)
                {
                    if (!string.Equals(entity.Role, portalRole, StringComparison.Ordinal))
                        continue;
                    if (string.IsNullOrWhiteSpace(entity.SemanticId) || excludedPortals.Contains(entity.SemanticId))
                        continue;
                    if (string.IsNullOrWhiteSpace(entity.TargetPortal) || excludedPortals.Contains(entity.TargetPortal))
                        continue;
                    if (entityById.TryGetValue(entity.TargetPortal, out var targetPortal))
                        declaredPortalPairs.Add((entity, targetPortal));
                }
            }
        }

        var hasAnyNavWork =
            cfg.Projections.Length > 0 ||
            cfg.Routes.Length > 0 ||
            cfg.RegionConnections.Length > 0 ||
            declaredPortalPairs.Count > 0;

        if (!hasAnyNavWork)
            return 0;

        var checksExecuted = 0;
        var defaultTolerance = options.NavToleranceOverride ?? cfg.ProjectionTolerance;
        var defaultMaxWaypoints = options.MaxWaypointsOverride ?? cfg.MaxWaypoints;

        // ---- 1. Point projection checks ----
        foreach (var projRule in cfg.Projections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targets = SelectEntities(world, projRule.SemanticId, projRule.Role, projRule.RegionId);
            if (targets.Count == 0)
            {
                if (!string.IsNullOrWhiteSpace(projRule.SemanticId) && projRule.Required)
                {
                    checksExecuted++;
                    diagnostics.Add(new WorldValidationDiagnosticItem(
                        Code: "VALIDATION_TARGET_NOT_FOUND",
                        Severity: "error",
                        Group: "navigation",
                        Message: $"Navigation projection rule '{projRule.Id ?? projRule.SemanticId}' could not find entity '{projRule.SemanticId}'.",
                        ElementId: projRule.SemanticId,
                        RegionId: projRule.RegionId));
                }
                continue;
            }

            var filter = ResolveFilter(projRule.Filter, navFilters);
            var tolerance = options.NavToleranceOverride ?? projRule.Tolerance ?? defaultTolerance;

            foreach (var target in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                checksExecuted++;
                var region = regionById[target.RegionId];
                var navWorld = getRegionNav(region);
                var query = CreateConfiguredQuery(navWorld, options, null);
                var route = NavigationInspectionProvider.QueryRoute(
                    projRule.Id ?? target.EffectiveId,
                    query,
                    target.WorldPosition,
                    target.WorldPosition,
                    tolerance,
                    filter,
                    maxWaypoints: 8);

                if (route.Status == NavigationInspectionStatus.EmptyWorld)
                {
                    diagnostics.Add(new WorldValidationDiagnosticItem(
                        Code: "NAV_EMPTY_WORLD",
                        Severity: projRule.Required ? "error" : "info",
                        Group: "navigation",
                        Message: $"Navigation mesh for region '{region.RegionId}' has no walkable polygons.",
                        ElementId: target.EffectiveId,
                        RegionId: region.RegionId,
                        RelativeFile: target.RelativeFile,
                        Position: ToArray(target.WorldPosition),
                        QueryData: BuildRouteQueryData(route, query.MaxSearchNodes)));
                }
                else if (route.Status is NavigationInspectionStatus.StartProjectionFailed or NavigationInspectionStatus.GoalProjectionFailed)
                {
                    diagnostics.Add(new WorldValidationDiagnosticItem(
                        Code: "SPATIAL_PROJECTION_FAILED",
                        Severity: projRule.Required ? "error" : "warning",
                        Group: "navigation",
                        Message: $"Point '{target.EffectiveId}' could not be projected onto the navigable surface within {tolerance:F3}m ({route.IncompletenessReason}).",
                        ElementId: target.EffectiveId,
                        RegionId: region.RegionId,
                        RelativeFile: target.RelativeFile,
                        Position: ToArray(target.WorldPosition),
                        QueryData: BuildRouteQueryData(route, query.MaxSearchNodes)));
                }
            }
        }

        // ---- 2. Explicit declared routes ----
        foreach (var routeRule in cfg.Routes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var routeId = string.IsNullOrWhiteSpace(routeRule.Id)
                ? $"{routeRule.FromSemanticId}->{routeRule.ToSemanticId}"
                : routeRule.Id;

            if (!TryResolveEntity(world, entityById, routeRule.FromSemanticId, routeRule.FromRegionId, out var fromEntity))
            {
                checksExecuted++;
                diagnostics.Add(new WorldValidationDiagnosticItem(
                    Code: "VALIDATION_TARGET_NOT_FOUND",
                    Severity: routeRule.Required ? "error" : "warning",
                    Group: "navigation",
                    Message: $"Navigation route '{routeId}' could not find origin entity '{routeRule.FromSemanticId}'.",
                    ElementId: routeRule.FromSemanticId,
                    RegionId: routeRule.FromRegionId));
                continue;
            }

            if (!TryResolveEntity(world, entityById, routeRule.ToSemanticId, routeRule.ToRegionId, out var toEntity))
            {
                checksExecuted++;
                diagnostics.Add(new WorldValidationDiagnosticItem(
                    Code: "VALIDATION_TARGET_NOT_FOUND",
                    Severity: routeRule.Required ? "error" : "warning",
                    Group: "navigation",
                    Message: $"Navigation route '{routeId}' could not find target entity '{routeRule.ToSemanticId}'.",
                    ElementId: routeRule.ToSemanticId,
                    RegionId: routeRule.ToRegionId));
                continue;
            }

            checksExecuted++;
            var sameRegion = string.Equals(fromEntity.RegionId, toEntity.RegionId, StringComparison.Ordinal);
            var navWorld = sameRegion ? getRegionNav(regionById[fromEntity.RegionId]) : getCombinedNav(world);
            var query = CreateConfiguredQuery(navWorld, options, routeRule.MaxSearchNodes);
            var tolerance = options.NavToleranceOverride ?? routeRule.Tolerance ?? defaultTolerance;
            var maxWaypoints = options.MaxWaypointsOverride ?? routeRule.MaxWaypoints ?? defaultMaxWaypoints;
            var filter = ResolveFilter(routeRule.Filter, navFilters);

            EvaluateAndRecordRoute(
                routeId,
                query,
                fromEntity,
                toEntity,
                tolerance,
                maxWaypoints,
                filter,
                unreachableCode: "SPATIAL_UNREACHABLE",
                required: routeRule.Required,
                diagnostics);
        }

        // ---- 3. Explicit required region-to-region connections ----
        foreach (var connRule in cfg.RegionConnections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var connId = string.IsNullOrWhiteSpace(connRule.Id)
                ? $"region:{connRule.FromRegionId}->{connRule.ToRegionId}"
                : connRule.Id;

            if (!regionById.TryGetValue(connRule.FromRegionId, out var fromRegion) ||
                !regionById.TryGetValue(connRule.ToRegionId, out var toRegion))
            {
                checksExecuted++;
                diagnostics.Add(new WorldValidationDiagnosticItem(
                    Code: "VALIDATION_REGION_NOT_FOUND",
                    Severity: connRule.Required ? "error" : "warning",
                    Group: "navigation",
                    Message: $"Region connection '{connId}' references missing region '{connRule.FromRegionId}' or '{connRule.ToRegionId}'.",
                    ElementId: connId,
                    RegionId: connRule.FromRegionId));
                continue;
            }

            var fromPoint = ResolveRegionAnchor(fromRegion, connRule.FromSemanticId, toRegion.RegionId, portalRole);
            var toPoint = ResolveRegionAnchor(toRegion, connRule.ToSemanticId, fromRegion.RegionId, portalRole);
            if (fromPoint is null || toPoint is null)
            {
                checksExecuted++;
                diagnostics.Add(new WorldValidationDiagnosticItem(
                    Code: "NAV_REGION_ANCHOR_MISSING",
                    Severity: connRule.Required ? "error" : "warning",
                    Group: "navigation",
                    Message: $"Region connection '{connId}' has no resolvable anchor point in '{connRule.FromRegionId}' or '{connRule.ToRegionId}'.",
                    ElementId: connId,
                    RegionId: connRule.FromRegionId));
                continue;
            }

            var navWorld = getCombinedNav(world);
            var query = CreateConfiguredQuery(navWorld, options, connRule.MaxSearchNodes);
            var tolerance = options.NavToleranceOverride ?? connRule.Tolerance ?? defaultTolerance;
            var maxWaypoints = options.MaxWaypointsOverride ?? connRule.MaxWaypoints ?? defaultMaxWaypoints;
            var filter = ResolveFilter(connRule.Filter, navFilters);

            checksExecuted++;
            EvaluateAndRecordRoute(
                connId,
                query,
                fromPoint,
                toPoint,
                tolerance,
                maxWaypoints,
                filter,
                unreachableCode: "NAV_REGION_DISCONNECTED",
                required: connRule.Required,
                diagnostics);

            if (connRule.Bidirectional)
            {
                checksExecuted++;
                EvaluateAndRecordRoute(
                    $"{connId}:reverse",
                    query,
                    toPoint,
                    fromPoint,
                    tolerance,
                    maxWaypoints,
                    filter,
                    unreachableCode: "NAV_REGION_DISCONNECTED",
                    required: connRule.Required,
                    diagnostics);
            }
        }

        // ---- 4. Declared cross-region portal boundary traversal ----
        if (declaredPortalPairs.Count > 0)
        {
            var combinedNav = getCombinedNav(world);
            var query = CreateConfiguredQuery(combinedNav, options, null);
            foreach (var (fromPortal, toPortal) in declaredPortalPairs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                checksExecuted++;
                EvaluateAndRecordRoute(
                    $"portal:{fromPortal.EffectiveId}->{toPortal.EffectiveId}",
                    query,
                    fromPortal,
                    toPortal,
                    defaultTolerance,
                    defaultMaxWaypoints,
                    filter: null,
                    unreachableCode: "NAV_PORTAL_BOUNDARY_DISCONNECTED",
                    required: true,
                    diagnostics);
            }
        }

        return checksExecuted;
    }

    private static void EvaluateAndRecordRoute(
        string routeId,
        NavMeshQuery query,
        ValidationEntity fromEntity,
        ValidationEntity toEntity,
        float tolerance,
        int maxWaypoints,
        NavMeshFilterConfig? filter,
        string unreachableCode,
        bool required,
        List<WorldValidationDiagnosticItem> diagnostics)
    {
        var route = NavigationInspectionProvider.QueryRoute(
            routeId,
            query,
            fromEntity.WorldPosition,
            toEntity.WorldPosition,
            tolerance,
            filter,
            maxWaypoints);

        if (route.IsComplete)
            return;

        var queryData = BuildRouteQueryData(route, query.MaxSearchNodes);
        queryData["fromElementId"] = fromEntity.EffectiveId;
        queryData["toElementId"] = toEntity.EffectiveId;
        queryData["fromRegionId"] = fromEntity.RegionId;
        queryData["toRegionId"] = toEntity.RegionId;

        var (code, severity, message) = route.Status switch
        {
            NavigationInspectionStatus.BudgetExhausted or NavigationInspectionStatus.Truncated => (
                "NAV_QUERY_INCONCLUSIVE",
                required ? "error" : "warning",
                $"Navigation route '{routeId}' is inconclusive due to search/buffer limit ({route.IncompletenessReason}; visitedNodes={route.VisitedNodes}, maxSearchNodes={query.MaxSearchNodes})."),
            NavigationInspectionStatus.StartProjectionFailed or NavigationInspectionStatus.GoalProjectionFailed => (
                "SPATIAL_PROJECTION_FAILED",
                required ? "error" : "warning",
                $"Navigation route '{routeId}' projection failed ({route.IncompletenessReason})."),
            NavigationInspectionStatus.EmptyWorld or NavigationInspectionStatus.Unavailable => (
                "NAV_QUERY_INCONCLUSIVE",
                required ? "error" : "info",
                $"Navigation route '{routeId}' could not run ({route.UnavailableReason ?? route.IncompletenessReason})."),
            _ => (
                unreachableCode,
                required ? "error" : "warning",
                $"Navigation route '{routeId}' failed ({route.IncompletenessReason}).")
        };

        diagnostics.Add(new WorldValidationDiagnosticItem(
            Code: code,
            Severity: severity,
            Group: "navigation",
            Message: message,
            ElementId: routeId,
            RegionId: fromEntity.RegionId,
            RelativeFile: fromEntity.RelativeFile,
            Position: ToArray(fromEntity.WorldPosition),
            QueryData: queryData));
    }

    private static PhysicsWorld BuildRegionPhysics(ValidationRegion region, CancellationToken cancellationToken)
    {
        var physics = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        foreach (var e in region.Entities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!e.HasCollision)
                continue;

            var minW = e.WorldBoundsMin;
            var maxW = e.WorldBoundsMax;
            var sizeW = maxW - minW;
            var centerW = (minW + maxW) * 0.5f;

            if (e.HasMeshCollider)
            {
                if (e.MeshGeometry is { } mesh)
                    AddWorldMesh(physics, mesh, e.SurfaceTag);
            }
            else if (e.IsWalkable && e.MeshName is not null && e.MeshName.Contains("Ramp", StringComparison.OrdinalIgnoreCase))
            {
                var width = MathF.Max(sizeW.X, 0.05f);
                var horizLen = MathF.Max(sizeW.Z, 0.05f);
                var rise = sizeW.Y;
                var slopeLen = MathF.Sqrt(horizLen * horizLen + rise * rise);
                var pitch = MathF.Atan2(rise, horizLen);
                var orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, pitch);
                var slabCenter = centerW - new Vector3(0f, 0.2f * MathF.Cos(pitch), 0f);
                physics.AddStaticBox(new Vector3(width, 0.4f, slopeLen), slabCenter, orientation);
            }
            else if (e.Collider is { } col)
            {
                physics.AddStaticBox(Vector3.Max(col.Size, new Vector3(0.05f)), col.Center, col.Orientation.Value);
            }
            else
            {
                physics.AddStaticBox(Vector3.Max(sizeW, new Vector3(0.05f)), centerW);
            }
        }
        return physics;
    }

    private static void AddWorldMesh(PhysicsWorld physics, ValidationMeshGeometry mesh, uint surfaceTag)
    {
        var indices = Array.ConvertAll(mesh.Indices, static index => (uint)index);
        physics.AddStaticMesh(mesh.WorldVertices, indices, Vector3.Zero, Quaternion.Identity, surfaceTag: surfaceTag);
    }

    private static NavMeshWorld BuildNavMesh(
        IReadOnlyList<ValidationRegion> regions,
        NavigationValidationConfig navConfig,
        CancellationToken cancellationToken)
    {
        var builder = new NavMeshGeometryBuilder();
        foreach (var region in regions)
        {
            foreach (var e in region.Entities)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (e.HasCollision)
                {
                    if (e.MeshGeometry is { } geom)
                    {
                        builder.AddTriangles(geom.WorldVertices, geom.Indices);
                    }
                    else if (e.Collider is { } col)
                    {
                        builder.AddBox(col.Center, Vector3.Max(col.Size, new Vector3(0.05f)), col.Orientation.Value);
                    }
                    else
                    {
                        var sizeW = Vector3.Max(e.WorldBoundsMax - e.WorldBoundsMin, new Vector3(0.05f));
                        var centerW = (e.WorldBoundsMin + e.WorldBoundsMax) * 0.5f;
                        builder.AddBox(centerW, sizeW, Quaternion.Identity);
                    }
                }

                // Apply any consumer-configured area volume mappings
                foreach (var mapping in navConfig.AreaMappings)
                {
                    var matchId = !string.IsNullOrWhiteSpace(mapping.SemanticId) &&
                                  string.Equals(e.SemanticId, mapping.SemanticId, StringComparison.Ordinal);
                    var matchRole = !string.IsNullOrWhiteSpace(mapping.Role) &&
                                    string.Equals(e.Role, mapping.Role, StringComparison.Ordinal);
                    if (!matchId && !matchRole)
                        continue;

                    var area = mapping.ToNavMeshArea();
                    if (area is NavMeshArea.Road or NavMeshArea.Grass or NavMeshArea.Hazard or NavMeshArea.Door)
                    {
                        var pad = MathF.Max(0f, mapping.PaddingMeters);
                        var size = Vector3.Max(e.WorldBoundsMax - e.WorldBoundsMin, new Vector3(0.25f)) + new Vector3(pad * 2f);
                        var center = (e.WorldBoundsMin + e.WorldBoundsMax) * 0.5f;
                        builder.AddAreaVolume(center, size, yawRadians: 0f, area);
                    }
                }
            }
        }

        var settings = navConfig.Build.ToSettings();
        return NavMeshWorld.BuildTiled(builder, in settings, maxObstacles: 16);
    }

    private static NavMeshQuery CreateConfiguredQuery(
        NavMeshWorld navWorld,
        WorldValidationRunOptions options,
        int? ruleMaxSearchNodes)
    {
        var query = navWorld.CreateQuery();
        query.DetourMarginMeters = options.Config.Navigation.DetourMarginMeters;
        query.MaxSearchNodes = options.MaxSearchNodesOverride ?? ruleMaxSearchNodes ?? options.Config.Navigation.MaxSearchNodes;
        return query;
    }

    private static SceneInspectionSnapshot BuildInspectionSnapshot(string worldId, ValidationRegion region)
    {
        var entities = new EntityInspection[region.Entities.Length];
        var visibility = new EntityVisibilityInspection(true, FrustumIntersection.Unknown, "Headless offline world validation.");
        for (var i = 0; i < region.Entities.Length; i++)
        {
            var e = region.Entities[i];
            var bounds = new BoundingBox3(e.WorldBoundsMin, e.WorldBoundsMax);
            EntityPartInspection[] parts = e.HasMesh || e.HasCollision
                ? [new EntityPartInspection(0, e.Role ?? "entity", e.MeshName ?? e.Name, Vector3.Zero, e.WorldPosition, e.WorldScale, bounds, null)]
                : [];
            entities[i] = new EntityInspection(
                id: e.EffectiveId,
                idKind: e.SemanticId is not null ? EntityIdKind.Semantic : EntityIdKind.Local,
                position: e.WorldPosition,
                visible: true,
                boundsWorld: bounds,
                boundsUnavailableReason: null,
                visibility: visibility,
                parts: parts);
        }

        return SceneInspectionSnapshot.CreateFromEntities(worldId, region.RegionId, entities);
    }

    private static void AppendInspectionIssues(
        IReadOnlyList<InspectionIssue> issues,
        string group,
        ValidationRegion region,
        Dictionary<string, ValidationEntity> entityById,
        List<WorldValidationDiagnosticItem> diagnostics,
        bool promoteOverlapToError = false)
    {
        foreach (var issue in issues)
        {
            var severity = issue.Severity switch
            {
                InspectionIssueSeverity.Error => "error",
                InspectionIssueSeverity.Warning => promoteOverlapToError && issue.Code == "SPATIAL_OVERLAP" ? "error" : "warning",
                _ => "info"
            };

            ValidationEntity? entity = null;
            if (issue.EntityId is not null)
                entityById.TryGetValue(issue.EntityId, out entity);

            Dictionary<string, string>? queryData = null;
            if (issue.Details.Count > 0)
            {
                queryData = new Dictionary<string, string>(issue.Details.Count, StringComparer.Ordinal);
                foreach (var detail in issue.Details)
                    queryData[detail.Key] = FormatDetailValue(detail.Value);
            }

            diagnostics.Add(new WorldValidationDiagnosticItem(
                Code: issue.Code,
                Severity: severity,
                Group: group,
                Message: issue.Message,
                ElementId: issue.EntityId,
                RegionId: region.RegionId,
                RelativeFile: entity?.RelativeFile ?? region.RelativeFile,
                Position: entity is not null ? ToArray(entity.WorldPosition) : null,
                BoundsMin: entity is not null ? ToArray(entity.WorldBoundsMin) : null,
                BoundsMax: entity is not null ? ToArray(entity.WorldBoundsMax) : null,
                QueryData: queryData));
        }
    }

    private static WorldValidationPipelineReport BuildFinalReport(
        string inputName,
        string inputFormat,
        string worldId,
        WorldValidationRunOptions options,
        List<WorldValidationGroupOutcome> groups,
        List<WorldValidationDiagnosticItem> diagnostics)
    {
        // Deterministic sort: severity (error > warning > info), group, regionId, code, elementId, message
        diagnostics.Sort(static (a, b) =>
        {
            var cmp = SeverityRank(b.Severity).CompareTo(SeverityRank(a.Severity));
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(a.Group, b.Group);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(a.RegionId, b.RegionId);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(a.Code, b.Code);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(a.ElementId, b.ElementId);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(a.Message, b.Message);
        });

        var errorCount = 0;
        var warningCount = 0;
        var infoCount = 0;
        var inconclusiveCount = 0;
        foreach (var d in diagnostics)
        {
            switch (d.Severity)
            {
                case "error": errorCount++; break;
                case "warning": warningCount++; break;
                default: infoCount++; break;
            }
            if (IsInconclusiveCode(d.Code))
                inconclusiveCount++;
        }

        var maxDiag = Math.Max(1, options.MaxDiagnostics);
        var truncated = diagnostics.Count > maxDiag;
        var outputDiagnostics = truncated ? diagnostics.Take(maxDiag).ToArray() : [.. diagnostics];

        var hasFailedGroup = groups.Any(static g => g.Status == "failed");
        var hasUnavailableGroup = groups.Any(static g => g.Status == "unavailable");
        var hasInconclusiveGroup = groups.Any(static g => g.Status == "inconclusive");

        string overallStatus;
        if (errorCount > 0 || hasFailedGroup || hasUnavailableGroup || (options.WarningsAsErrors && warningCount > 0))
            overallStatus = inconclusiveCount > 0 && errorCount == inconclusiveCount && !hasUnavailableGroup ? "inconclusive" : "failed";
        else if (hasInconclusiveGroup || inconclusiveCount > 0)
            overallStatus = "inconclusive";
        else if (warningCount > 0)
            overallStatus = "passed_with_warnings";
        else
            overallStatus = "passed";

        var summary = new WorldValidationSummary(
            ErrorCount: errorCount,
            WarningCount: warningCount,
            InfoCount: infoCount,
            InconclusiveCount: inconclusiveCount,
            TotalDiagnosticsBeforeTruncation: diagnostics.Count,
            Truncated: truncated,
            AppliedMaxDiagnostics: maxDiag);

        return new WorldValidationPipelineReport(
            SchemaVersion: WorldValidationPipelineReport.CurrentSchemaVersion,
            Kind: WorldValidationPipelineReport.ReportKind,
            InputName: inputName,
            InputFormat: inputFormat,
            WorldId: worldId,
            OverallStatus: overallStatus,
            WarningsAsErrors: options.WarningsAsErrors,
            Summary: summary,
            Groups: [.. groups],
            Diagnostics: outputDiagnostics);
    }

    private static WorldValidationGroupOutcome BuildGroupOutcome(
        string group,
        int checksExecuted,
        IReadOnlyList<WorldValidationDiagnosticItem> diagnostics,
        bool warningsAsErrors,
        string? reason)
    {
        var errors = diagnostics.Count(static d => d.Severity == "error");
        var warnings = diagnostics.Count(static d => d.Severity == "warning");
        var infos = diagnostics.Count(static d => d.Severity == "info");
        var inconclusive = diagnostics.Count(static d => IsInconclusiveCode(d.Code));

        string status;
        if (errors > 0 || (warningsAsErrors && warnings > 0))
            status = inconclusive > 0 && errors == inconclusive ? "inconclusive" : "failed";
        else if (inconclusive > 0)
            status = "inconclusive";
        else if (warnings > 0)
            status = "passed_with_warnings";
        else
            status = "passed";

        return new WorldValidationGroupOutcome(group, status, reason, checksExecuted, errors, warnings, infos, inconclusive);
    }

    private static WorldValidationGroupOutcome SkippedGroup(string group, string reason) =>
        new(group, "skipped", reason, 0, 0, 0, 0, 0);

    private static WorldValidationGroupOutcome UnavailableGroup(string group, string reason) =>
        new(group, "unavailable", reason, 0, 0, 0, 0, 0);

    private static bool IsInconclusiveCode(string code) =>
        code is "SPATIAL_INCONCLUSIVE" or "NAV_QUERY_INCONCLUSIVE" or "NAV_EMPTY_WORLD";

    private static int SeverityRank(string severity) => severity switch
    {
        "error" => 2,
        "warning" => 1,
        _ => 0
    };

    private static Dictionary<string, ValidationEntity> BuildEntityLookup(LoadedValidationWorld world)
    {
        var dict = new Dictionary<string, ValidationEntity>(StringComparer.Ordinal);
        foreach (var r in world.Regions)
        {
            foreach (var e in r.Entities)
                dict.TryAdd(e.EffectiveId, e);
        }
        return dict;
    }

    private static List<ValidationEntity> SelectEntities(
        LoadedValidationWorld world,
        string? semanticId,
        string? role,
        string? regionId)
    {
        var list = new List<ValidationEntity>();
        foreach (var region in world.Regions)
        {
            if (!string.IsNullOrWhiteSpace(regionId) && !string.Equals(region.RegionId, regionId, StringComparison.Ordinal))
                continue;

            foreach (var entity in region.Entities)
            {
                if (!string.IsNullOrWhiteSpace(semanticId))
                {
                    if (string.Equals(entity.SemanticId, semanticId, StringComparison.Ordinal) ||
                        string.Equals(entity.EffectiveId, semanticId, StringComparison.Ordinal))
                    {
                        list.Add(entity);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(role))
                {
                    if (string.Equals(entity.Role, role, StringComparison.Ordinal))
                        list.Add(entity);
                }
            }
        }
        return list;
    }

    private static bool TryResolveEntity(
        LoadedValidationWorld world,
        Dictionary<string, ValidationEntity> entityById,
        string semanticId,
        string? regionId,
        out ValidationEntity entity)
    {
        if (!string.IsNullOrWhiteSpace(regionId))
        {
            foreach (var region in world.Regions)
            {
                if (!string.Equals(region.RegionId, regionId, StringComparison.Ordinal))
                    continue;
                foreach (var e in region.Entities)
                {
                    if (string.Equals(e.SemanticId, semanticId, StringComparison.Ordinal) ||
                        string.Equals(e.EffectiveId, semanticId, StringComparison.Ordinal))
                    {
                        entity = e;
                        return true;
                    }
                }
            }
            entity = null!;
            return false;
        }

        return entityById.TryGetValue(semanticId, out entity!);
    }

    private static ValidationEntity? ResolveRegionAnchor(
        ValidationRegion region,
        string? explicitSemanticId,
        string targetRegionId,
        string portalRole)
    {
        if (!string.IsNullOrWhiteSpace(explicitSemanticId))
            return region.Entities.FirstOrDefault(e => string.Equals(e.SemanticId, explicitSemanticId, StringComparison.Ordinal));

        // Prefer a portal targeting the other region
        var portal = region.Entities.FirstOrDefault(e =>
            string.Equals(e.Role, portalRole, StringComparison.Ordinal) &&
            string.Equals(e.TargetRegion, targetRegionId, StringComparison.Ordinal));
        if (portal is not null)
            return portal;

        // Otherwise fall back to any semantic non-collider marker or walkable surface center in the region
        var marker = region.Entities.FirstOrDefault(e => !e.HasCollision && e.SemanticId is not null);
        if (marker is not null)
            return marker;

        return region.Entities.FirstOrDefault(e => e.IsWalkable);
    }

    private static List<(ValidationEntity First, ValidationEntity Second)> ResolveOverlapPairs(
        ValidationRegion region,
        OverlapRule rule)
    {
        var pairs = new List<(ValidationEntity, ValidationEntity)>();
        if (!string.IsNullOrWhiteSpace(rule.FirstSemanticId) && !string.IsNullOrWhiteSpace(rule.SecondSemanticId))
        {
            var a = region.Entities.FirstOrDefault(e => string.Equals(e.SemanticId, rule.FirstSemanticId, StringComparison.Ordinal));
            var b = region.Entities.FirstOrDefault(e => string.Equals(e.SemanticId, rule.SecondSemanticId, StringComparison.Ordinal));
            if (a is not null && b is not null)
                pairs.Add((a, b));
            return pairs;
        }

        if (!string.IsNullOrWhiteSpace(rule.FirstRole) && !string.IsNullOrWhiteSpace(rule.SecondRole))
        {
            var firsts = region.Entities.Where(e => string.Equals(e.Role, rule.FirstRole, StringComparison.Ordinal)).ToArray();
            var seconds = region.Entities.Where(e => string.Equals(e.Role, rule.SecondRole, StringComparison.Ordinal)).ToArray();
            foreach (var a in firsts)
            {
                foreach (var b in seconds)
                {
                    if (!ReferenceEquals(a, b))
                        pairs.Add((a, b));
                }
            }
        }
        return pairs;
    }

    private static HashSet<(string, string)> ParsePairs(string[][] rawPairs)
    {
        var set = new HashSet<(string, string)>();
        foreach (var pair in rawPairs)
        {
            if (pair is { Length: 2 } && !string.IsNullOrWhiteSpace(pair[0]) && !string.IsNullOrWhiteSpace(pair[1]))
                set.Add((pair[0], pair[1]));
        }
        return set;
    }

    private static Dictionary<string, NavMeshFilterConfig> BuildNavFilters(NavigationValidationConfig cfg)
    {
        var dict = new Dictionary<string, NavMeshFilterConfig>(StringComparer.Ordinal);
        foreach (var (name, rule) in cfg.Filters)
            dict[name] = rule.ToFilterConfig();
        return dict;
    }

    private static NavMeshFilterConfig? ResolveFilter(string? filterName, Dictionary<string, NavMeshFilterConfig> filters)
    {
        if (string.IsNullOrWhiteSpace(filterName))
            return null;
        if (!filters.TryGetValue(filterName, out var filter))
            throw new ArgumentException($"Unknown navigation filter '{filterName}'. Declare it under navigation.filters in the validation config.");
        return filter;
    }

    private static Dictionary<string, string> BuildRouteQueryData(NavigationRouteInspection route, int maxSearchNodes)
    {
        var data = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["navigationStatus"] = route.Status.ToString(),
            ["reason"] = route.IncompletenessReason ?? "complete",
            ["planStatus"] = route.PlanStatus?.ToString() ?? "null",
            ["planFlags"] = route.PlanFlags.ToString(),
            ["reachedGoalPolygon"] = route.ReachedGoalPolygon ? "true" : "false",
            ["containsTerminalPoint"] = route.ContainsTerminalPoint ? "true" : "false",
            ["projectionTolerance"] = route.ProjectionTolerance.ToString("G", CultureInfo.InvariantCulture),
            ["waypointCount"] = route.WaypointCount.ToString(CultureInfo.InvariantCulture),
            ["maxWaypoints"] = route.MaxWaypoints.ToString(CultureInfo.InvariantCulture),
            ["visitedNodes"] = route.VisitedNodes.ToString(CultureInfo.InvariantCulture),
            ["maxSearchNodes"] = maxSearchNodes.ToString(CultureInfo.InvariantCulture)
        };
        if (route.OriginDeviation is float od)
            data["originDeviation"] = od.ToString("F4", CultureInfo.InvariantCulture);
        if (route.TargetDeviation is float td)
            data["targetDeviation"] = td.ToString("F4", CultureInfo.InvariantCulture);
        if (route.PartialPrefixLengthMeters is float pl)
            data["partialPrefixLengthMeters"] = pl.ToString("F4", CultureInfo.InvariantCulture);
        return data;
    }

    private static string FormatDetailValue(InspectionDetailValue value) => value.Kind switch
    {
        InspectionDetailKind.Null => "null",
        InspectionDetailKind.String => value.StringValue ?? string.Empty,
        InspectionDetailKind.Int64 => value.Int64Value.ToString(CultureInfo.InvariantCulture),
        InspectionDetailKind.Double => value.DoubleValue.ToString("G", CultureInfo.InvariantCulture),
        InspectionDetailKind.Boolean => value.BooleanValue ? "true" : "false",
        InspectionDetailKind.Vector3 => string.Create(CultureInfo.InvariantCulture, $"[{value.Vector3Value.X:F4}, {value.Vector3Value.Y:F4}, {value.Vector3Value.Z:F4}]"),
        _ => string.Empty
    };

    private static void ValidateRunOptions(WorldValidationRunOptions options)
    {
        if (options.Groups == WorldValidationGroups.None)
            throw new ArgumentException("At least one validation group must be enabled.", nameof(options));
        if (options.MaxDiagnostics <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxDiagnostics must be positive.");
        if (options.MaxSearchNodesOverride is < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxSearchNodes must be non-negative.");
        if (options.MaxWaypointsOverride is <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxWaypoints must be positive.");
        if (options.NavToleranceOverride is float nt && (!float.IsFinite(nt) || nt <= 0f))
            throw new ArgumentOutOfRangeException(nameof(options), "NavTolerance must be finite and positive.");
    }

    private static float[] ToArray(Vector3 v) => [v.X, v.Y, v.Z];
}
