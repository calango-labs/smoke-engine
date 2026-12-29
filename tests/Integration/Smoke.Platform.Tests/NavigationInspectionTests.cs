using Smoke.Hosting;
using Smoke.Inspection;
using Smoke.Navigation;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class NavigationInspectionTests
{
    private static NavMeshWorld BuildDoorwayRoom()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(20f, 1f, 20f), Quaternion.Identity);
        geometry.AddBox(new Vector3(-3.6f, 1.4f, 0f), new Vector3(12.8f, 2.8f, 0.6f), Quaternion.Identity);
        geometry.AddBox(new Vector3(7.6f, 1.4f, 0f), new Vector3(4.8f, 2.8f, 0.6f), Quaternion.Identity);
        return NavMeshWorld.BuildSolo(geometry, NavMeshBuildSettings.HumanoidDefault);
    }

    private static NavMeshWorld BuildObstacleFieldWithIsland()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(80f, 1f, 80f), Quaternion.Identity);
        for (var x = -32f; x <= 32f; x += 8f)
        {
            for (var z = -32f; z <= 32f; z += 8f)
                geometry.AddBox(new Vector3(x, 1.5f, z), new Vector3(2f, 3f, 2f), Quaternion.Identity);
        }

        // Disconnected elevated island.
        geometry.AddBox(new Vector3(12f, 9.5f, 12f), new Vector3(6f, 1f, 6f), Quaternion.Identity);
        return NavMeshWorld.BuildSolo(geometry, NavMeshBuildSettings.HumanoidDefault);
    }

    private static NavMeshWorld BuildLongSerpentineCorridor(out Vector3 start, out Vector3 goal)
    {
        var geometry = new NavMeshGeometryBuilder();
        const int lanes = 28;
        const float laneWidth = 3.2f;
        const float laneLength = 66f;
        var totalWidth = lanes * laneWidth;

        geometry.AddBox(new Vector3(totalWidth * 0.5f, -0.5f, laneLength * 0.5f), new Vector3(totalWidth, 1f, laneLength), Quaternion.Identity);
        for (var i = 1; i < lanes; i++)
        {
            var wallX = i * laneWidth;
            var wallLen = laneLength - 3.5f;
            var wallCenterZ = (i % 2 == 1) ? wallLen * 0.5f : 3.5f + wallLen * 0.5f;
            geometry.AddBox(new Vector3(wallX, 1.4f, wallCenterZ), new Vector3(0.6f, 2.8f, wallLen), Quaternion.Identity);
        }

        var settings = NavMeshBuildSettings.HumanoidDefault with { TileSize = 24 };
        start = new Vector3(1.6f, 0f, 1.6f);
        goal = new Vector3((lanes - 1) * laneWidth + 1.6f, 0f, (lanes % 2 == 0) ? 1.6f : laneLength - 1.6f);
        return NavMeshWorld.BuildTiled(geometry, settings);
    }

    private static SceneInspectionSnapshot CaptureEmptySnapshot(
        string scenario = "nav-inspection",
        string checkpoint = "check",
        NavigationSubsystemInspection? navigation = null)
    {
        return SceneInspector.Capture(new GameScene(), new SceneInspectionRequest
        {
            Scenario = scenario,
            Checkpoint = checkpoint,
            Subsystems = navigation is not null ? new SubsystemInspectionBundle { Navigation = navigation } : null
        });
    }

    [Fact]
    public void QueryRouteCompleteAndCoincidentEndpointsReportCompleteLengthAndFlags()
    {
        var world = BuildDoorwayRoom();
        var query = world.CreateQuery();
        var start = new Vector3(-3f, 0f, -5f);
        var goal = new Vector3(-3f, 0f, 5f);

        var complete = NavigationInspectionProvider.QueryRoute("doorway", query, start, goal, projectionTolerance: 1.5f);
        Assert.Equal(NavigationInspectionStatus.Complete, complete.Status);
        Assert.True(complete.IsComplete);
        Assert.False(complete.IsResourceLimited);
        Assert.Equal(NavMeshPathStatus.Complete, complete.PlanStatus);
        Assert.True(complete.ReachedGoalPolygon);
        Assert.True(complete.ContainsTerminalPoint);
        Assert.Equal(NavMeshPathFlags.ReachedGoalPolygon | NavMeshPathFlags.ContainsTerminalPoint, complete.PlanFlags);
        Assert.Null(complete.IncompletenessReason);
        Assert.Null(complete.UnavailableReason);
        Assert.NotNull(complete.ProjectedOrigin);
        Assert.NotNull(complete.ProjectedTarget);
        Assert.True(complete.OriginDeviation <= 1.5f);
        Assert.True(complete.TargetDeviation <= 1.5f);
        Assert.True(complete.WaypointCount >= 3);
        Assert.NotNull(complete.CompletePathLengthMeters);
        Assert.True(complete.CompletePathLengthMeters > 10f);
        Assert.Null(complete.PartialPrefixLengthMeters);
        Assert.True(complete.VisitedNodes > 0);

        // Coincident start and goal, even with a 1-slot buffer, must be Complete with 0m length.
        var coincident = NavigationInspectionProvider.QueryRoute("same-point", query, start, start, projectionTolerance: 1.0f, maxWaypoints: 1);
        Assert.Equal(NavigationInspectionStatus.Complete, coincident.Status);
        Assert.True(coincident.IsComplete);
        Assert.Equal(NavMeshPathStatus.Complete, coincident.PlanStatus);
        Assert.True(coincident.ReachedGoalPolygon);
        Assert.True(coincident.ContainsTerminalPoint);
        Assert.Equal(1, coincident.WaypointCount);
        Assert.Equal(1, coincident.MaxWaypoints);
        Assert.Equal(0f, coincident.CompletePathLengthMeters);
        Assert.Null(coincident.PartialPrefixLengthMeters);
        Assert.Null(coincident.IncompletenessReason);
    }

    [Fact]
    public void QueryRouteDistinguishesExactFitFromOneSlotShortAndCloseLastWaypointRegression()
    {
        var world = BuildDoorwayRoom();
        var query = world.CreateQuery();
        var start = new Vector3(-3f, 0f, -5f);
        var goal = new Vector3(-3f, 0f, 5f);

        // Establish exact waypoint count N.
        var baseline = NavigationInspectionProvider.QueryRoute("baseline", query, start, goal, projectionTolerance: 1.0f, maxWaypoints: 64);
        Assert.Equal(NavigationInspectionStatus.Complete, baseline.Status);
        var exactCount = baseline.WaypointCount;
        Assert.True(exactCount >= 3, $"Expected >= 3 waypoints around doorway, got {exactCount}.");

        // Exact-fit capacity (N) -> Complete, not Truncated.
        var exactFit = NavigationInspectionProvider.QueryRoute("exact-fit", query, start, goal, projectionTolerance: 1.0f, maxWaypoints: exactCount);
        Assert.Equal(NavigationInspectionStatus.Complete, exactFit.Status);
        Assert.Equal(NavMeshPathStatus.Complete, exactFit.PlanStatus);
        Assert.True(exactFit.ReachedGoalPolygon);
        Assert.True(exactFit.ContainsTerminalPoint);
        Assert.False((exactFit.PlanFlags & NavMeshPathFlags.DestinationBufferTooSmall) != 0);
        Assert.Equal(exactCount, exactFit.WaypointCount);
        Assert.Equal(baseline.CompletePathLengthMeters, exactFit.CompletePathLengthMeters);
        Assert.Null(exactFit.PartialPrefixLengthMeters);

        // One slot short (N - 1) -> Truncated (resource limit, NOT unreachable).
        var oneShort = NavigationInspectionProvider.QueryRoute("one-short", query, start, goal, projectionTolerance: 1.0f, maxWaypoints: exactCount - 1);
        Assert.Equal(NavigationInspectionStatus.Truncated, oneShort.Status);
        Assert.True(oneShort.IsResourceLimited);
        Assert.Equal(NavMeshPathStatus.Partial, oneShort.PlanStatus);
        Assert.True(oneShort.ReachedGoalPolygon);
        Assert.False(oneShort.ContainsTerminalPoint);
        Assert.True((oneShort.PlanFlags & NavMeshPathFlags.DestinationBufferTooSmall) != 0);
        Assert.Equal("destination_buffer_too_small", oneShort.IncompletenessReason);
        Assert.Equal(exactCount - 1, oneShort.WaypointCount);
        Assert.Null(oneShort.CompletePathLengthMeters);
        Assert.NotNull(oneShort.PartialPrefixLengthMeters);
        Assert.True(oneShort.PartialPrefixLengthMeters < baseline.CompletePathLengthMeters);

        // Regression case: goal placed right after the doorway corner so the (N-1)-th waypoint is within
        // projectionTolerance of the projected goal. The old distance heuristic misclassified this as Partial
        // (or Complete) instead of Truncated.
        var nearCornerGoal = new Vector3(3.2f, 0f, 0.9f);
        var nearCornerFull = NavigationInspectionProvider.QueryRoute("near-full", query, start, nearCornerGoal, projectionTolerance: 2.0f, maxWaypoints: 64);
        Assert.Equal(NavigationInspectionStatus.Complete, nearCornerFull.Status);
        Assert.True(nearCornerFull.WaypointCount >= 3);

        var rawWaypoints = new Vector3[64];
        var rawPlan = query.PlanPath(start, nearCornerGoal, rawWaypoints, new Vector3(2.0f));
        Assert.Equal(NavMeshPathStatus.Complete, rawPlan.Status);
        var lastBeforeGoal = rawWaypoints[rawPlan.Count - 2];
        var distFromLastPrefixWaypointToGoal = Vector3.Distance(lastBeforeGoal, rawPlan.ProjectedGoal!.Value);
        Assert.True(distFromLastPrefixWaypointToGoal < 2.0f,
            $"Setup invariant failed: expected penultimate waypoint within tolerance 2.0m of goal, got {distFromLastPrefixWaypointToGoal:F3}m.");

        var nearCornerShort = NavigationInspectionProvider.QueryRoute(
            "near-short", query, start, nearCornerGoal, projectionTolerance: 2.0f, maxWaypoints: rawPlan.Count - 1);
        Assert.Equal(NavigationInspectionStatus.Truncated, nearCornerShort.Status);
        Assert.True(nearCornerShort.IsResourceLimited);
        Assert.True(nearCornerShort.ReachedGoalPolygon);
        Assert.False(nearCornerShort.ContainsTerminalPoint);
        Assert.True((nearCornerShort.PlanFlags & NavMeshPathFlags.DestinationBufferTooSmall) != 0);
        Assert.Equal("destination_buffer_too_small", nearCornerShort.IncompletenessReason);
        Assert.Null(nearCornerShort.CompletePathLengthMeters);
        Assert.NotNull(nearCornerShort.PartialPrefixLengthMeters);

        // SpatialValidation must classify this as SPATIAL_INCONCLUSIVE (resource limit), never SPATIAL_UNREACHABLE.
        var checks = new SpatialValidation(CaptureEmptySnapshot());
        checks.Route("near-short", query, start, nearCornerGoal, tolerance: 2.0f, maxWaypoints: rawPlan.Count - 1);
        var issue = Assert.Single(checks.Issues);
        Assert.Equal("SPATIAL_INCONCLUSIVE", issue.Code);
        Assert.True(issue.TryGetDetail("reason", out var reasonDetail));
        Assert.Equal("destination_buffer_too_small", reasonDetail.StringValue);
    }

    [Fact]
    public void QueryRouteAndSpatialValidationHandleEmptyWorldUnavailableProviderAndProjectionFailures()
    {
        var snapshot = CaptureEmptySnapshot();

        // 1. Missing provider (null query)
        var unavailable = NavigationInspectionProvider.QueryRoute("missing", null, Vector3.Zero, Vector3.UnitZ);
        Assert.Equal(NavigationInspectionStatus.Unavailable, unavailable.Status);
        Assert.Null(unavailable.PlanStatus);
        Assert.Equal(NavMeshPathFlags.None, unavailable.PlanFlags);
        Assert.Equal("provider_unavailable", unavailable.IncompletenessReason);
        Assert.NotNull(unavailable.UnavailableReason);
        Assert.Null(unavailable.CompletePathLengthMeters);
        Assert.Null(unavailable.PartialPrefixLengthMeters);

        var optionalChecks = new SpatialValidation(snapshot);
        optionalChecks.Route("missing-optional", null, Vector3.Zero, Vector3.UnitZ, tolerance: 1f, required: false);
        Assert.Equal(InspectionStatus.Skipped, optionalChecks.Status);
        Assert.Equal(InspectionIssueSeverity.Info, Assert.Single(optionalChecks.Issues).Severity);

        // 2. Empty navigation world (distinguished from StartProjectionFailed!)
        var emptyWorld = NavMeshWorld.BuildSolo(new NavMeshGeometryBuilder(), NavMeshBuildSettings.HumanoidDefault);
        var emptyQuery = emptyWorld.CreateQuery();
        var emptyRoute = NavigationInspectionProvider.QueryRoute("empty", emptyQuery, Vector3.Zero, Vector3.UnitZ);
        Assert.Equal(NavigationInspectionStatus.EmptyWorld, emptyRoute.Status);
        Assert.Equal(NavMeshPathStatus.EmptyWorld, emptyRoute.PlanStatus);
        Assert.Equal(NavMeshPathFlags.None, emptyRoute.PlanFlags);
        Assert.Equal("empty_world", emptyRoute.IncompletenessReason);
        Assert.NotNull(emptyRoute.UnavailableReason);
        Assert.Null(emptyRoute.ProjectedOrigin);
        Assert.Null(emptyRoute.ProjectedTarget);

        var emptyChecks = new SpatialValidation(snapshot);
        emptyChecks.Route("empty", emptyQuery, Vector3.Zero, Vector3.UnitZ, tolerance: 1f);
        Assert.False(emptyChecks.Passed);
        var emptyIssue = Assert.Single(emptyChecks.Issues);
        Assert.Equal("SPATIAL_INCONCLUSIVE", emptyIssue.Code);
        Assert.True(emptyIssue.TryGetDetail("reason", out var emptyReason));
        Assert.Equal("empty_world", emptyReason.StringValue);

        // 3. Start and Goal outside projectable area
        var roomWorld = BuildDoorwayRoom();
        var roomQuery = roomWorld.CreateQuery();
        var offMesh = new Vector3(100f, 0f, 100f);

        var startFailed = NavigationInspectionProvider.QueryRoute("bad-start", roomQuery, offMesh, Vector3.Zero, projectionTolerance: 1f);
        Assert.Equal(NavigationInspectionStatus.StartProjectionFailed, startFailed.Status);
        Assert.Equal(NavMeshPathStatus.StartProjectionFailed, startFailed.PlanStatus);
        Assert.Equal("start_projection_failed", startFailed.IncompletenessReason);
        Assert.Null(startFailed.ProjectedOrigin);
        Assert.Null(startFailed.ProjectedTarget);

        var goalFailed = NavigationInspectionProvider.QueryRoute("bad-goal", roomQuery, new Vector3(-3f, 0f, -5f), offMesh, projectionTolerance: 1f);
        Assert.Equal(NavigationInspectionStatus.GoalProjectionFailed, goalFailed.Status);
        Assert.Equal(NavMeshPathStatus.GoalProjectionFailed, goalFailed.PlanStatus);
        Assert.Equal("goal_projection_failed", goalFailed.IncompletenessReason);
        Assert.NotNull(goalFailed.ProjectedOrigin);
        Assert.NotNull(goalFailed.OriginDeviation);
        Assert.Null(goalFailed.ProjectedTarget);
        Assert.Null(goalFailed.TargetDeviation);

        // 4. Endpoint inside AABB half-extents box (dx=0.8, dy=0.8, dz=0.8 -> dist ~1.386m > tol=1.0m):
        // PlanPath projects it, but QueryRoute enforces caller's Euclidean projectionTolerance and preserves ProjectedTarget & TargetDeviation!
        var edgeStart = new Vector3(-3f, 0f, -5f);
        // Room floor spans X in [-10, 10], Z in [-10, 10], top at Y=0.
        // Point (10.75, 0.75, 10.75) is within halfExtents=(1,1,1) of corner (~9.6, 0, 9.6) or test a vertical+horizontal offset:
        // Pick (0, 0.85, 10.75): nearest walkable point is near (0, 0, 9.6), dx=0, dy=0.85, dz=1.15 -> wait: dz must be <= 1.0!
        // Let's probe exact corner of the walkable mesh by projecting (10, 0, 10) first.
        Assert.True(roomQuery.TryFindNearestPoint(new Vector3(10f, 0f, 10f), new Vector3(2f), out var corner));
        var diagonalOutsideTolerance = corner + new Vector3(0.75f, 0.75f, 0.75f); // each axis <= 1.0, Euclidean = 1.299m > 1.0m
        var goalOutOfTol = NavigationInspectionProvider.QueryRoute("goal-tol", roomQuery, edgeStart, diagonalOutsideTolerance, projectionTolerance: 1.0f);
        Assert.Equal(NavigationInspectionStatus.GoalProjectionFailed, goalOutOfTol.Status);
        Assert.Equal("goal_projection_out_of_tolerance", goalOutOfTol.IncompletenessReason);
        Assert.NotNull(goalOutOfTol.ProjectedTarget);
        Assert.True(goalOutOfTol.TargetDeviation > 1.0f);
        Assert.Null(goalOutOfTol.CompletePathLengthMeters);

        var projChecks = new SpatialValidation(snapshot);
        projChecks.Route("bad-start", roomQuery, offMesh, Vector3.Zero, tolerance: 1f);
        projChecks.Route("goal-tol", roomQuery, edgeStart, diagonalOutsideTolerance, tolerance: 1f);
        Assert.All(projChecks.Issues, i => Assert.Equal("SPATIAL_PROJECTION_FAILED", i.Code));
    }

    [Fact]
    public void QueryRouteDistinguishesDisconnectedRegionsIterationBudgetExhaustionAndCombinedFlags()
    {
        var world = BuildObstacleFieldWithIsland();
        var query = world.CreateQuery();
        var start = new Vector3(-36f, 0f, -36f);
        var reachableGoal = new Vector3(36f, 0f, 36f);
        var disconnectedGoal = new Vector3(12f, 10f, 12f);

        // 1. Disconnected island with ample budget -> Partial (proven unreachable, NOT resource limited)
        query.MaxSearchNodes = 2048;
        var disconnected = NavigationInspectionProvider.QueryRoute("island", query, start, disconnectedGoal, projectionTolerance: 2.0f);
        Assert.Equal(NavigationInspectionStatus.Partial, disconnected.Status);
        Assert.False(disconnected.IsResourceLimited);
        Assert.Equal(NavMeshPathStatus.Partial, disconnected.PlanStatus);
        Assert.True((disconnected.PlanFlags & NavMeshPathFlags.CorridorPartial) != 0);
        Assert.False((disconnected.PlanFlags & NavMeshPathFlags.IterationBudgetExhausted) != 0);
        Assert.False(disconnected.ReachedGoalPolygon);
        Assert.True(disconnected.ContainsTerminalPoint);
        Assert.Equal("corridor_partial", disconnected.IncompletenessReason);
        Assert.Null(disconnected.CompletePathLengthMeters);
        Assert.NotNull(disconnected.PartialPrefixLengthMeters);

        var disconnectedChecks = new SpatialValidation(CaptureEmptySnapshot());
        disconnectedChecks.Route("island", query, start, disconnectedGoal, tolerance: 2.0f);
        Assert.Equal("SPATIAL_UNREACHABLE", Assert.Single(disconnectedChecks.Issues).Code);

        // 2. Low iteration budget on a CONNECTED route -> BudgetExhausted (resource limited, NEVER unreachable!)
        query.MaxSearchNodes = 4;
        var lowBudget = NavigationInspectionProvider.QueryRoute("low-budget", query, start, reachableGoal, projectionTolerance: 2.0f);
        Assert.Equal(NavigationInspectionStatus.BudgetExhausted, lowBudget.Status);
        Assert.True(lowBudget.IsResourceLimited);
        Assert.Equal(NavMeshPathStatus.Partial, lowBudget.PlanStatus);
        Assert.True((lowBudget.PlanFlags & NavMeshPathFlags.IterationBudgetExhausted) != 0);
        Assert.True((lowBudget.PlanFlags & NavMeshPathFlags.CorridorPartial) != 0);
        Assert.False(lowBudget.ReachedGoalPolygon);
        Assert.Equal("iteration_budget_exhausted", lowBudget.IncompletenessReason);
        Assert.True(lowBudget.VisitedNodes > 0);
        Assert.Null(lowBudget.CompletePathLengthMeters);
        Assert.NotNull(lowBudget.PartialPrefixLengthMeters);

        var budgetChecks = new SpatialValidation(CaptureEmptySnapshot());
        budgetChecks.Route("low-budget", query, start, reachableGoal, tolerance: 2.0f);
        var budgetIssue = Assert.Single(budgetChecks.Issues);
        Assert.Equal("SPATIAL_INCONCLUSIVE", budgetIssue.Code);
        Assert.True(budgetIssue.TryGetDetail("reason", out var budgetReason));
        Assert.Equal("iteration_budget_exhausted", budgetReason.StringValue);

        // 3. Multiple combined incompleteness flags: IterationBudgetExhausted + CorridorPartial + DestinationBufferTooSmall
        var combined = NavigationInspectionProvider.QueryRoute("combined", query, start, reachableGoal, projectionTolerance: 2.0f, maxWaypoints: 1);
        Assert.Equal(NavigationInspectionStatus.BudgetExhausted, combined.Status);
        Assert.True(combined.IsResourceLimited);
        Assert.Equal(NavMeshPathStatus.Partial, combined.PlanStatus);
        Assert.True((combined.PlanFlags & NavMeshPathFlags.IterationBudgetExhausted) != 0);
        Assert.True((combined.PlanFlags & NavMeshPathFlags.CorridorPartial) != 0);
        Assert.True((combined.PlanFlags & NavMeshPathFlags.DestinationBufferTooSmall) != 0);
        Assert.False(combined.ContainsTerminalPoint);
        Assert.False(combined.ReachedGoalPolygon);
        Assert.Equal(1, combined.WaypointCount);
    }

    [Fact]
    public void QueryRouteReportsCorridorTruncationAsResourceLimitedInconclusive()
    {
        var world = BuildLongSerpentineCorridor(out var start, out var goal);
        var query = world.CreateQuery();
        query.DetourMarginMeters = float.PositiveInfinity;
        query.MaxSearchNodes = 0;

        var route = NavigationInspectionProvider.QueryRoute("serpentine", query, start, goal, projectionTolerance: 2.0f, maxWaypoints: 300);
        Assert.Equal(NavigationInspectionStatus.Truncated, route.Status);
        Assert.True(route.IsResourceLimited);
        Assert.Equal(NavMeshPathStatus.Partial, route.PlanStatus);
        Assert.True((route.PlanFlags & NavMeshPathFlags.CorridorTruncated) != 0);
        Assert.True((route.PlanFlags & NavMeshPathFlags.CorridorPartial) != 0);
        Assert.False(route.ReachedGoalPolygon);
        Assert.True(route.ContainsTerminalPoint);
        Assert.Equal("corridor_truncated", route.IncompletenessReason);
        Assert.Null(route.CompletePathLengthMeters);
        Assert.NotNull(route.PartialPrefixLengthMeters);

        var checks = new SpatialValidation(CaptureEmptySnapshot());
        checks.Route("serpentine", query, start, goal, tolerance: 2.0f, maxWaypoints: 300);
        var issue = Assert.Single(checks.Issues);
        Assert.Equal("SPATIAL_INCONCLUSIVE", issue.Code);
        Assert.True(issue.TryGetDetail("reason", out var reason));
        Assert.Equal("corridor_truncated", reason.StringValue);
    }

    [Fact]
    public void QueryRouteRespectsNavigationFilters()
    {
        var world = BuildDoorwayRoom();
        var query = world.CreateQuery();
        var start = new Vector3(-3f, 0f, -5f);
        var goal = new Vector3(-3f, 0f, 5f);

        var defaultRoute = NavigationInspectionProvider.QueryRoute("default-filter", query, start, goal, projectionTolerance: 1.5f);
        Assert.Equal(NavigationInspectionStatus.Complete, defaultRoute.Status);

        var excludeWalk = new NavMeshFilterConfig(NavMeshFlags.All, NavMeshFlags.Walk);
        var blockedRoute = NavigationInspectionProvider.QueryRoute("no-walk", query, start, goal, projectionTolerance: 1.5f, filter: excludeWalk);
        Assert.Equal(NavigationInspectionStatus.StartProjectionFailed, blockedRoute.Status);
        Assert.Equal(NavMeshPathStatus.StartProjectionFailed, blockedRoute.PlanStatus);

        var checks = new SpatialValidation(CaptureEmptySnapshot());
        checks.Route("no-walk", query, start, goal, tolerance: 1.5f, filter: excludeWalk);
        Assert.Equal("SPATIAL_PROJECTION_FAILED", Assert.Single(checks.Issues).Code);
    }

    [Fact]
    public void InteractionReachDistinguishesReachableUnreachableProjectionAndResourceLimits()
    {
        var world = BuildObstacleFieldWithIsland();
        var query = world.CreateQuery();
        var start = new Vector3(-36f, 0f, -36f);
        var nearbyReachable = new Vector3(-34f, 0f, -34f);
        var farReachable = new Vector3(36f, 0f, 36f);
        var disconnectedGoal = new Vector3(12f, 10f, 12f);
        var offMeshGoal = new Vector3(200f, 0f, 200f);

        var snapshot = CaptureEmptySnapshot();

        // 1. Reachable within maxReach and complete route -> passes
        var ok = new SpatialValidation(snapshot);
        ok.InteractionReach("panel-ok", start, nearbyReachable, maxReach: 10f, navQuery: query, navTolerance: 2f);
        Assert.True(ok.Passed);
        Assert.Empty(ok.Issues);

        // 2. Proven unreachable (disconnected island) -> SPATIAL_INTERACTION_UNREACHABLE
        var unreachable = new SpatialValidation(snapshot);
        unreachable.InteractionReach("panel-island", start, disconnectedGoal, maxReach: 200f, navQuery: query, navTolerance: 2f);
        Assert.False(unreachable.Passed);
        var unreachableIssue = Assert.Single(unreachable.Issues);
        Assert.Equal("SPATIAL_INTERACTION_UNREACHABLE", unreachableIssue.Code);
        Assert.True(unreachableIssue.TryGetDetail("reason", out var unreachableReason));
        Assert.Equal("corridor_partial", unreachableReason.StringValue);

        // 3. Invalid projection -> SPATIAL_PROJECTION_FAILED
        var badProj = new SpatialValidation(snapshot);
        badProj.InteractionReach("panel-offmesh", start, offMeshGoal, maxReach: 500f, navQuery: query, navTolerance: 2f);
        Assert.Equal("SPATIAL_PROJECTION_FAILED", Assert.Single(badProj.Issues).Code);

        // 4. Resource limit (low iteration budget) -> SPATIAL_INCONCLUSIVE (not SPATIAL_INTERACTION_UNREACHABLE)
        query.MaxSearchNodes = 4;
        var lowBudget = new SpatialValidation(snapshot);
        lowBudget.InteractionReach("panel-budget", start, farReachable, maxReach: 200f, navQuery: query, navTolerance: 2f);
        var budgetIssue = Assert.Single(lowBudget.Issues);
        Assert.Equal("SPATIAL_INCONCLUSIVE", budgetIssue.Code);
        Assert.True(budgetIssue.TryGetDetail("reason", out var budgetReason));
        Assert.Equal("iteration_budget_exhausted", budgetReason.StringValue);

        // 5. Resource limit (destination buffer too small) -> SPATIAL_INCONCLUSIVE
        query.MaxSearchNodes = 2048;
        var tinyBuffer = new SpatialValidation(snapshot);
        tinyBuffer.InteractionReach("panel-buf", start, farReachable, maxReach: 200f, navQuery: query, navTolerance: 2f, navMaxWaypoints: 1);
        var bufIssue = Assert.Single(tinyBuffer.Issues);
        Assert.Equal("SPATIAL_INCONCLUSIVE", bufIssue.Code);
        Assert.True(bufIssue.TryGetDetail("reason", out var bufReason));
        Assert.Equal("destination_buffer_too_small", bufReason.StringValue);

        // 6. Empty world -> SPATIAL_INCONCLUSIVE
        var emptyQuery = NavMeshWorld.BuildSolo(new NavMeshGeometryBuilder(), NavMeshBuildSettings.HumanoidDefault).CreateQuery();
        var emptyCheck = new SpatialValidation(snapshot);
        emptyCheck.InteractionReach("panel-empty", start, nearbyReachable, maxReach: 10f, navQuery: emptyQuery, navTolerance: 2f);
        var emptyIssue = Assert.Single(emptyCheck.Issues);
        Assert.Equal("SPATIAL_INCONCLUSIVE", emptyIssue.Code);
        Assert.True(emptyIssue.TryGetDetail("reason", out var emptyReason));
        Assert.Equal("empty_world", emptyReason.StringValue);
    }

    [Fact]
    public void QueryRouteIsConsistentWithPlanPathAcrossOutcomes()
    {
        var roomWorld = BuildDoorwayRoom();
        var roomQuery = roomWorld.CreateQuery();
        var fieldWorld = BuildObstacleFieldWithIsland();
        var fieldQuery = fieldWorld.CreateQuery();
        var emptyQuery = NavMeshWorld.BuildSolo(new NavMeshGeometryBuilder(), NavMeshBuildSettings.HumanoidDefault).CreateQuery();

        (string Name, NavMeshQuery Query, Vector3 Start, Vector3 Goal, float Tol, int Cap, int Budget, NavMeshFilterConfig? Filter)[] cases =
        [
            ("complete", roomQuery, new(-3f, 0f, -5f), new(-3f, 0f, 5f), 1.5f, 32, 2048, null),
            ("coincident", roomQuery, new(-3f, 0f, -5f), new(-3f, 0f, -5f), 1.0f, 1, 2048, null),
            ("truncated", roomQuery, new(-3f, 0f, -5f), new(-3f, 0f, 5f), 1.5f, 2, 2048, null),
            ("start-off", roomQuery, new(99f, 0f, 99f), Vector3.Zero, 1.0f, 16, 2048, null),
            ("goal-off", roomQuery, new(-3f, 0f, -5f), new(99f, 0f, 99f), 1.0f, 16, 2048, null),
            ("filtered", roomQuery, new(-3f, 0f, -5f), new(-3f, 0f, 5f), 1.5f, 16, 2048, new NavMeshFilterConfig(NavMeshFlags.All, NavMeshFlags.Walk)),
            ("disconnected", fieldQuery, new(-36f, 0f, -36f), new(12f, 10f, 12f), 2.0f, 64, 2048, null),
            ("low-budget", fieldQuery, new(-36f, 0f, -36f), new(36f, 0f, 36f), 2.0f, 64, 4, null),
            ("combined", fieldQuery, new(-36f, 0f, -36f), new(36f, 0f, 36f), 2.0f, 1, 4, null),
            ("empty", emptyQuery, Vector3.Zero, Vector3.UnitZ, 1.0f, 16, 2048, null)
        ];

        foreach (var c in cases)
        {
            c.Query.MaxSearchNodes = c.Budget;
            var directBuf = new Vector3[c.Cap];
            var direct = c.Query.PlanPath(c.Start, c.Goal, directBuf, new Vector3(c.Tol), c.Filter);

            var inspected = NavigationInspectionProvider.QueryRoute(c.Name, c.Query, c.Start, c.Goal, c.Tol, c.Filter, c.Cap);

            Assert.Equal(direct.Status, inspected.PlanStatus);
            Assert.Equal(direct.Flags, inspected.PlanFlags);
            Assert.Equal(direct.Count, inspected.WaypointCount);
            Assert.Equal(direct.VisitedNodes, inspected.VisitedNodes);
            Assert.Equal(direct.ProjectedStart, inspected.ProjectedOrigin);
            Assert.Equal(direct.ProjectedGoal, inspected.ProjectedTarget);
            Assert.Equal(direct.ReachedGoalPolygon, inspected.ReachedGoalPolygon);
            Assert.Equal(direct.ContainsTerminalPoint, inspected.ContainsTerminalPoint);
        }
    }

    [Fact]
    public void NavigationInspectionReportSerializationIsDeterministicAndValidated()
    {
        var world = BuildObstacleFieldWithIsland();
        var query = world.CreateQuery();
        var start = new Vector3(-36f, 0f, -36f);
        var reachableGoal = new Vector3(36f, 0f, 36f);
        var disconnectedGoal = new Vector3(12f, 10f, 12f);

        query.MaxSearchNodes = 2048;
        var rComplete = NavigationInspectionProvider.QueryRoute("a-complete", query, start, reachableGoal, projectionTolerance: 2f);
        var rTruncated = NavigationInspectionProvider.QueryRoute("b-truncated", query, start, reachableGoal, projectionTolerance: 2f, maxWaypoints: 2);
        var rDisconnected = NavigationInspectionProvider.QueryRoute("c-disconnected", query, start, disconnectedGoal, projectionTolerance: 2f);

        query.MaxSearchNodes = 4;
        var rCombined = NavigationInspectionProvider.QueryRoute("d-combined", query, start, reachableGoal, projectionTolerance: 2f, maxWaypoints: 1);
        var rUnavailable = NavigationInspectionProvider.QueryRoute("e-unavailable", null, start, reachableGoal, projectionTolerance: 2f);

        // Pass routes in unsorted order to prove canonical deterministic sorting by Id.
        var navInspection = new NavigationSubsystemInspection(
            Available: true,
            UnavailableReason: null,
            Routes: [rUnavailable, rCombined, rDisconnected, rTruncated, rComplete]);

        var snap1 = CaptureEmptySnapshot("nav-report", "steady", navInspection);
        var snap2 = CaptureEmptySnapshot("nav-report", "steady", navInspection);

        var json1 = SceneInspectionJsonWriter.ToUtf8Bytes(snap1, indented: true);
        var json2 = SceneInspectionJsonWriter.ToUtf8Bytes(snap2, indented: true);
        Assert.Equal(json1, json2);

        var validation = InspectionReportValidator.ValidateUtf8(json1, "inspection");
        Assert.True(validation.Passed, string.Join("; ", validation.Issues.Select(i => $"{i.Code}: {i.Message}")));

        using var doc = JsonDocument.Parse(json1);
        var routes = doc.RootElement.GetProperty("subsystems").GetProperty("navigation").GetProperty("routes");
        Assert.Equal(5, routes.GetArrayLength());
        Assert.Equal("a-complete", routes[0].GetProperty("id").GetString());
        Assert.Equal("complete", routes[0].GetProperty("status").GetString());
        Assert.Equal("complete", routes[0].GetProperty("planStatus").GetString());
        Assert.True(routes[0].GetProperty("completePathLengthMeters").GetDouble() > 0d);
        Assert.Equal(JsonValueKind.Null, routes[0].GetProperty("partialPrefixLengthMeters").ValueKind);
        Assert.Equal(JsonValueKind.Null, routes[0].GetProperty("incompletenessReason").ValueKind);

        Assert.Equal("b-truncated", routes[1].GetProperty("id").GetString());
        Assert.Equal("truncated", routes[1].GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, routes[1].GetProperty("completePathLengthMeters").ValueKind);
        Assert.True(routes[1].GetProperty("partialPrefixLengthMeters").GetDouble() >= 0d);
        Assert.Equal("destination_buffer_too_small", routes[1].GetProperty("incompletenessReason").GetString());

        Assert.Equal("d-combined", routes[3].GetProperty("id").GetString());
        Assert.Equal("budget_exhausted", routes[3].GetProperty("status").GetString());
        var combinedFlags = routes[3].GetProperty("planFlags").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Contains("corridor_partial", combinedFlags);
        Assert.Contains("iteration_budget_exhausted", combinedFlags);
        Assert.Contains("destination_buffer_too_small", combinedFlags);

        Assert.Equal("e-unavailable", routes[4].GetProperty("id").GetString());
        Assert.Equal("unavailable", routes[4].GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, routes[4].GetProperty("planStatus").ValueKind);

        // Negative validation tests: contradictory complete/partial lengths and mismatched flags must fail validation.
        var jsonText = Encoding.UTF8.GetString(json1);
        var idx = jsonText.IndexOf("\"partialPrefixLengthMeters\": null", StringComparison.Ordinal);
        Assert.True(idx >= 0);
        var tamperedBothLengths = string.Concat(
            jsonText.AsSpan(0, idx),
            "\"partialPrefixLengthMeters\": 1.5",
            jsonText.AsSpan(idx + "\"partialPrefixLengthMeters\": null".Length));
        var badLengthResult = InspectionReportValidator.ValidateUtf8(Encoding.UTF8.GetBytes(tamperedBothLengths), "inspection");
        Assert.False(badLengthResult.Passed);
        Assert.Contains(badLengthResult.Issues, i => i.Code == "REPORT_INVALID_NAVIGATION_ROUTE");

        var flagIdx = jsonText.IndexOf("\"reachedGoalPolygon\": true", StringComparison.Ordinal);
        Assert.True(flagIdx >= 0);
        var tamperedFlag = string.Concat(
            jsonText.AsSpan(0, flagIdx),
            "\"reachedGoalPolygon\": false",
            jsonText.AsSpan(flagIdx + "\"reachedGoalPolygon\": true".Length));
        var badFlagResult = InspectionReportValidator.ValidateUtf8(Encoding.UTF8.GetBytes(tamperedFlag), "inspection");
        Assert.False(badFlagResult.Passed);
        Assert.Contains(badFlagResult.Issues, i => i.Code == "REPORT_INVALID_NAVIGATION_ROUTE");
    }
}
