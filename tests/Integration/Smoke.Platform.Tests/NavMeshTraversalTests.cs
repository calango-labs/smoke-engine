using Smoke.Diagnostics;
using Smoke.Inspection;
using Smoke.Navigation;
using Smoke.Platform.Tests.NavMeshTraversal;
using Smoke.Testing;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class NavMeshTraversalTests
{
    private const double FixedDt = 1.0 / 60.0;
    private const int DefaultSeed = 2026;

    private static SimulationProgressRule<TraversalScenarioGame> CreateRouteProgressRule(
        int maxStallSteps = 30,
        double minDelta = 0.15) =>
        new(
            Selector: g => g.RouteProgressMeters,
            Direction: SimulationProgressDirection.Increasing,
            MinDelta: minDelta,
            MaxStallSteps: maxStallSteps,
            MetricName: "route_progress_meters",
            EntityId: "agent");

    private static SimulationProgressRule<TraversalScenarioGame> CreateEuclideanProgressRule(
        int maxStallSteps = 30,
        double minDelta = 0.15) =>
        new(
            Selector: g => g.DirectEuclideanDistanceToGoal,
            Direction: SimulationProgressDirection.Decreasing,
            MinDelta: minDelta,
            MaxStallSteps: maxStallSteps,
            MetricName: "direct_euclidean_distance",
            EntityId: "agent");

    // 1. Direct route, no mutations, physical arrival without unnecessary replanning.
    [Fact]
    public async Task DirectRouteCompletesPhysicallyWithoutUnnecessaryReplanning()
    {
        var ct = TestContext.Current.CancellationToken;
        var layout = TraversalWorldLayout.CreateUDetour(DefaultSeed, directDoorStartsClosed: false);

        await using var session = await GameTestSession<TraversalScenarioGame>.CreateAsync(
            () => new TraversalScenarioGame(new TraversalScenarioOptions { Layout = layout }),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct);

        var game = session.Game;
        game.SetPhase("direct-route");
        Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial));
        Assert.Equal(1, game.PlanQueryCount);
        Assert.Equal(0, game.ReplanCount);
        Assert.Equal(NavMeshPathStatus.Complete, game.LastPlanResult.Status);

        var advance = session.RunUntil(
            "reach-beacon-direct",
            g => g.HasReachedGoal,
            frameDeltaSeconds: FixedDt,
            maxFrames: 600,
            progress: CreateRouteProgressRule(),
            maxSimulationSteps: 600,
            cancellationToken: ct);

        Assert.Equal(SimulationReportStatus.Passed, session.Status);
        Assert.True(game.HasReachedGoal);
        Assert.True(game.IsAgentGrounded);
        Assert.Equal(1, game.PlanQueryCount);
        Assert.Equal(0, game.ReplanCount);
        Assert.True(game.HasEnteredZone("zone.start"));
        Assert.True(game.HasEnteredZone("zone.direct_gate"));
        Assert.True(game.HasEnteredZone("zone.goal"));
        Assert.False(game.HasEnteredZone("zone.detour_south_turn"));
        Assert.False(game.HasEnteredZone("zone.detour_gate"));
        Assert.InRange(game.TotalDistanceTraveledMeters, 17.5f, 23.0f);
        Assert.True(advance.FixedStepsExecuted > 150 && advance.FixedStepsExecuted < 400);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"[Direct] steps={session.SimulationStep}, plans={game.PlanQueryCount}, replans={game.ReplanCount}, dist={game.TotalDistanceTraveledMeters:0.00}m, finalPos={game.AgentFeetPosition}, zones={string.Join("->", game.ZoneCrossings.Select(z => z.ZoneId))}");
    }

    // 2. DestinationBufferTooSmall retries once with full pre-allocated buffer; prefix is never treated as arrival.
    [Fact]
    public async Task SmallDestinationBufferRetriesOnceWithFullBufferAndDoesNotTreatPrefixAsArrival()
    {
        var ct = TestContext.Current.CancellationToken;
        // Pre-closed direct gate creates a multi-corner U-detour path (> 2 waypoints) so cap=2 deterministically truncates.
        var layout = TraversalWorldLayout.CreateUDetour(DefaultSeed, directDoorStartsClosed: true);

        await using var session = await GameTestSession<TraversalScenarioGame>.CreateAsync(
            () => new TraversalScenarioGame(new TraversalScenarioOptions
            {
                Layout = layout,
                InitialPlanBufferCapacity = 2
            }),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct);

        var game = session.Game;
        game.SetPhase("buffer-recovery");

        // First probe without retry proves prefix does NOT count as arrival/complete.
        Assert.False(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.DiagnosticProbe, allowBufferRetry: false, activateFollowerOnSuccess: false));
        Assert.Equal(NavMeshPathStatus.Partial, game.LastPlanResult.Status);
        Assert.True(game.LastPlanResult.DestinationBufferTooSmall);
        Assert.True(game.LastPlanResult.ReachedGoalPolygon);
        Assert.False(game.LastPlanResult.ContainsTerminalPoint);
        Assert.False(game.HasReachedGoal);

        // Now plan with single explicit retry enabled -> retries once with 256-slot buffer and succeeds.
        Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial, allowBufferRetry: true));
        Assert.Equal(3, game.PlanQueryCount); // 1 diagnostic + 1 truncated + 1 retry
        Assert.Equal(PlanDecisionKind.RetryLargerBuffer, game.PlanHistory[1].Decision);
        Assert.Equal(PlanDecisionKind.AcceptedComplete, game.PlanHistory[2].Decision);
        Assert.Equal(2, game.PlanHistory[1].BufferCapacityUsed);
        Assert.Equal(WaypointRouteFollower.DefaultCapacity, game.PlanHistory[2].BufferCapacityUsed);

        session.RunUntil(
            "reach-beacon-after-buffer-retry",
            g => g.HasReachedGoal,
            frameDeltaSeconds: FixedDt,
            maxFrames: 1200,
            progress: CreateRouteProgressRule(),
            maxSimulationSteps: 1200,
            cancellationToken: ct);

        Assert.Equal(SimulationReportStatus.Passed, session.Status);
        Assert.True(game.HasReachedGoal);
    }

    // 3. IterationBudgetExhausted distinguished from unavailable path, restores query budget, and handles config/internal limits.
    [Fact]
    public async Task InsufficientSearchBudgetIsDistinguishedFromUnavailablePathAndRecoversWithinLimit()
    {
        var ct = TestContext.Current.CancellationToken;
        var layout = TraversalWorldLayout.CreateUDetour(DefaultSeed, directDoorStartsClosed: true);

        await using var session = await GameTestSession<TraversalScenarioGame>.CreateAsync(
            () => new TraversalScenarioGame(new TraversalScenarioOptions
            {
                Layout = layout,
                InitialMaxSearchNodes = 3,
                RetryMaxSearchNodes = NavMeshQuery.DefaultMaxSearchNodes
            }),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct);

        var game = session.Game;
        game.SetPhase("budget-and-config-checks");

        // Configuration failure: empty destination buffer is distinct from NoPath.
        Assert.False(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.DiagnosticProbe,
            allowBufferRetry: false, allowBudgetRetry: false, bufferCapacityOverride: 0, activateFollowerOnSuccess: false));
        Assert.Equal(NavMeshPathStatus.DestinationEmpty, game.LastPlanResult.Status);
        Assert.Equal(PlanDecisionKind.ConfigurationFailure, game.LastPlanDecision);

        // Configuration failure: empty NavMeshWorld is distinct from NoPath.
        var emptyWorld = NavMeshWorld.BuildSolo(new NavMeshGeometryBuilder(), NavMeshBuildSettings.HumanoidDefault);
        var emptyQuery = emptyWorld.CreateQuery();
        Assert.False(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.DiagnosticProbe,
            allowBufferRetry: false, allowBudgetRetry: false, queryOverride: emptyQuery, activateFollowerOnSuccess: false));
        Assert.Equal(NavMeshPathStatus.EmptyWorld, game.LastPlanResult.Status);
        Assert.Equal(PlanDecisionKind.ConfigurationFailure, game.LastPlanDecision);

        // Internal corridor truncation check on a compact serpentine mesh: consumer recognizes InternalLimitReached
        // without assuming a larger caller span would fix it.
        var serpentineGeom = new NavMeshGeometryBuilder();
        const int lanes = 28;
        const float laneWidth = 3.2f;
        const float laneLength = 66f;
        var totalWidth = lanes * laneWidth;
        serpentineGeom.AddBox(new Vector3(totalWidth * 0.5f, -0.5f, laneLength * 0.5f), new Vector3(totalWidth, 1f, laneLength), Quaternion.Identity);
        for (var i = 1; i < lanes; i++)
        {
            var wallX = i * laneWidth;
            var wallLen = laneLength - 3.5f;
            var wallCenterZ = (i % 2 == 1) ? wallLen * 0.5f : 3.5f + wallLen * 0.5f;
            serpentineGeom.AddBox(new Vector3(wallX, 1.4f, wallCenterZ), new Vector3(0.6f, 2.8f, wallLen), Quaternion.Identity);
        }
        var serpentineSettings = NavMeshBuildSettings.HumanoidDefault with { TileSize = 24 };
        var serpentineWorld = NavMeshWorld.BuildTiled(serpentineGeom, in serpentineSettings);
        var serpentineQuery = serpentineWorld.CreateQuery();
        serpentineQuery.DetourMarginMeters = float.PositiveInfinity;
        var queriesBeforeSerpentine = game.PlanQueryCount;
        Assert.False(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.DiagnosticProbe,
            allowBufferRetry: true, allowBudgetRetry: false, maxSearchNodesOverride: 0,
            queryOverride: serpentineQuery,
            startOverride: new Vector3(1.6f, 0f, 1.6f),
            goalOverride: new Vector3((lanes - 1) * laneWidth + 1.6f, 0f, (lanes % 2 == 0) ? 1.6f : laneLength - 1.6f),
            activateFollowerOnSuccess: false));
        Assert.True(game.LastPlanResult.CorridorTruncated || game.LastPlanResult.InternalBufferTooSmall);
        Assert.Equal(PlanDecisionKind.InternalLimitReached, game.LastPlanDecision);
        Assert.Equal(queriesBeforeSerpentine + 1, game.PlanQueryCount); // Did NOT retry with larger span.

        // Restore real goal and test IterationBudgetExhausted (MaxSearchNodes=3) followed by single configured retry.
        Assert.True(game.TryResolveSemanticTarget("beacon.exit", out _, out _));
        var queriesBeforeBudget = game.PlanQueryCount;
        Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial, allowBudgetRetry: true));
        Assert.Equal(queriesBeforeBudget + 2, game.PlanQueryCount);
        Assert.Equal(NavMeshQuery.DefaultMaxSearchNodes, game.Query.MaxSearchNodes); // Restored after controlled probe.

        var firstBudgetAttempt = game.PlanHistory[^2];
        var retryBudgetAttempt = game.PlanHistory[^1];
        Assert.True(firstBudgetAttempt.Flags.HasFlag(NavMeshPathFlags.IterationBudgetExhausted));
        Assert.Equal(PlanDecisionKind.RetryHigherBudget, firstBudgetAttempt.Decision);
        Assert.Equal(NavMeshPathStatus.Complete, retryBudgetAttempt.Status);
        Assert.Equal(PlanDecisionKind.AcceptedComplete, retryBudgetAttempt.Decision);

        session.RunUntil(
            "reach-beacon-after-budget-retry",
            g => g.HasReachedGoal,
            frameDeltaSeconds: FixedDt,
            maxFrames: 1200,
            progress: CreateRouteProgressRule(),
            maxSimulationSteps: 1200,
            cancellationToken: ct);

        Assert.True(game.HasReachedGoal);
    }

    // 4. Pre-closed direct gate: Euclidean distance falsely stalls on U-detour while route progress succeeds.
    [Fact]
    public async Task PreClosedDirectGateForcesUDetourWhereEuclideanStallsAndRouteProgressSucceeds()
    {
        var ct = TestContext.Current.CancellationToken;
        var layout = TraversalWorldLayout.CreateUDetour(DefaultSeed, directDoorStartsClosed: true);

        // 4a. Negative demonstration: naive direct Euclidean distance fails with NoProgress during the U-detour.
        await using (var naiveSession = await GameTestSession<TraversalScenarioGame>.CreateAsync(
            () => new TraversalScenarioGame(new TraversalScenarioOptions { Layout = layout }),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct))
        {
            Assert.True(naiveSession.Game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial));
            var ex = Assert.Throws<SimulationExpectationException>(() =>
                naiveSession.RunUntil(
                    "naive-euclidean-u-detour",
                    g => g.HasReachedGoal,
                    frameDeltaSeconds: FixedDt,
                    maxFrames: 1200,
                    progress: CreateEuclideanProgressRule(maxStallSteps: 30, minDelta: 0.15),
                    maxSimulationSteps: 1200,
                    cancellationToken: ct));

            Assert.Equal(SimulationWaitFailureKind.NoProgress, ex.FailureKind);
            Assert.True(naiveSession.Game.MaxEuclideanIncreaseAfterMinMeters > 0.5f,
                $"Expected Euclidean distance to increase while following valid U-detour, got {naiveSession.Game.MaxEuclideanIncreaseAfterMinMeters:0.00}m.");
        }

        // 4b. Route-projected progress completes the same U-detour with the exact same stall window.
        await using var session = await GameTestSession<TraversalScenarioGame>.CreateAsync(
            () => new TraversalScenarioGame(new TraversalScenarioOptions { Layout = layout }),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct);

        var game = session.Game;
        game.SetPhase("u-detour-preclosed");
        Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial));

        session.RunUntil(
            "route-progress-u-detour",
            g => g.HasReachedGoal,
            frameDeltaSeconds: FixedDt,
            maxFrames: 1200,
            progress: CreateRouteProgressRule(maxStallSteps: 30, minDelta: 0.15),
            maxSimulationSteps: 1200,
            cancellationToken: ct);

        Assert.Equal(SimulationReportStatus.Passed, session.Status);
        Assert.True(game.HasReachedGoal);
        Assert.True(game.MaxEuclideanIncreaseAfterMinMeters > 2.5f,
            $"Expected genuine movement away from goal during U-detour, observed increase={game.MaxEuclideanIncreaseAfterMinMeters:0.00}m.");
        Assert.True(game.HasEnteredZone("zone.detour_south_turn"));
        Assert.True(game.HasEnteredZone("zone.detour_gate"));
        Assert.False(game.HasEnteredZone("zone.direct_gate"));
        Assert.True(game.TotalDistanceTraveledMeters > 32f);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"[PreClosedUDetour] steps={session.SimulationStep}, plans={game.PlanQueryCount}, replans={game.ReplanCount}, dist={game.TotalDistanceTraveledMeters:0.00}m, maxEucInc={game.MaxEuclideanIncreaseAfterMinMeters:0.00}m, zones={string.Join("->", game.ZoneCrossings.Select(z => z.ZoneId))}");
    }

    // 5. Story 1: door closes mid-approach (synced), NavMesh publishes in bounded slices, replans and recovers in same session.
    [Fact]
    public async Task MidApproachDoorClosureInvalidatesPlanPublishesNavMeshAndRecoversInSameSession()
    {
        var ct = TestContext.Current.CancellationToken;
        var runDir = CreateTempRunDirectory();
        try
        {
            const string scenario = "story1-known-door-closure";
            var layout = TraversalWorldLayout.CreateUDetour(DefaultSeed, directDoorStartsClosed: false);
            var mutations = new[]
            {
                // Closes ahead of the agent (at Z=0) when the agent reaches Z <= 5.0 (no capsule overlap).
                new ScheduledWorldMutation("door.direct", WorldMutationKind.CloseDoorSynced, TriggerWhenAgentZLessOrEqual: 5.0f)
            };

            await using var session = await GameTestSession<TraversalScenarioGame>.CreateAsync(
                () => new TraversalScenarioGame(new TraversalScenarioOptions
                {
                    Layout = layout,
                    ScheduledMutations = mutations,
                    NavMeshUpdatesPerStep = 1
                }),
                new GameTestSessionOptions { FixedStepSeconds = FixedDt },
                ct);

            var game = session.Game;
            game.SetPhase("initial-approach");
            Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial));
            var initialPlanGen = game.PlanGeneration;

            // Inspect initial state.
            var initialSnap = CaptureAndExportCheckpoint(session, runDir, scenario, "initial", checkGroundY: 0f);
            Assert.True(initialSnap.TryGetEntity("door.direct", out var initialDoor));
            Assert.False(initialDoor!.Visible);

            // Phase 1: walk toward direct gate until known world mutation invalidates the active plan.
            session.RunUntil(
                "approach-until-door-closes",
                g => g.HasPendingWorldInvalidation,
                frameDeltaSeconds: FixedDt,
                maxFrames: 300,
                progress: CreateRouteProgressRule(),
                maxSimulationSteps: 300,
                cancellationToken: ct);

            var invalidationStep = session.SimulationStep;
            var positionAtClosure = game.AgentFeetPosition;
            Assert.True(positionAtClosure.Z > 1.5f, "Door must close ahead of the agent without overlapping the capsule.");
            Assert.True(game.IsDoorPhysicallyClosed("door.direct"));
            Assert.False(game.IsFollowingPlan);

            var blockedSnap = CaptureAndExportCheckpoint(session, runDir, scenario, "blocked", checkGroundY: 0f);
            Assert.True(blockedSnap.TryGetEntity("door.direct", out var closedDoor));
            Assert.True(closedDoor!.Visible);

            // Phase 2: wait for bounded UpdateDynamicObstacles(1) to finish publishing.
            game.SetPhase("publish-navmesh");
            session.RunUntil(
                "wait-navmesh-publish",
                g => !g.IsNavMeshUpdatePending && g.PublishedNavMeshRevision > 0,
                frameDeltaSeconds: FixedDt,
                maxFrames: 64,
                cancellationToken: ct);

            Assert.True(game.NavMeshUpdatePumps >= 1);
            Assert.True(game.LastNavMeshPublishedStep >= (int)invalidationStep);
            var posAfterPublish = game.AgentFeetPosition;
            Assert.True(Vector3.Distance(positionAtClosure, posAfterPublish) < 0.25f,
                "Agent must not keep walking into the closed gate while NavMesh update is pending.");

            // Phase 3: replan from current physical position in the SAME session and complete U-detour.
            game.SetPhase("detour-recovery");
            Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.WorldChangePublished));
            Assert.Equal(initialPlanGen + 1, game.PlanGeneration);
            Assert.Equal(1, game.ReplanCount);

            CaptureAndExportCheckpoint(session, runDir, scenario, "navmesh-synced", checkGroundY: 0f);

            var remainingStepBudget = 1200 - (int)session.SimulationStep;
            session.RunUntil(
                "complete-u-detour",
                g => g.HasReachedGoal,
                frameDeltaSeconds: FixedDt,
                maxFrames: remainingStepBudget,
                progress: CreateRouteProgressRule(),
                maxSimulationSteps: remainingStepBudget,
                cancellationToken: ct);

            Assert.Equal(SimulationReportStatus.Passed, session.Status);
            Assert.True(game.HasReachedGoal);
            Assert.True(session.SimulationStep > invalidationStep);
            Assert.True(game.MaxEuclideanIncreaseAfterMinMeters > 5.0f,
                $"Expected significant Euclidean retreat during U-detour after approach, got {game.MaxEuclideanIncreaseAfterMinMeters:0.00}m.");
            Assert.False(game.HasEnteredZone("zone.direct_gate"));
            Assert.True(game.HasEnteredZone("zone.detour_south_turn"));
            Assert.True(game.HasEnteredZone("zone.detour_gate"));
            Assert.True(game.HasEnteredZone("zone.goal"));

            var simPath = await session.ExportReportAsync(runDir, scenario, "completed", ct);
            CaptureAndExportCheckpoint(session, runDir, scenario, "completed", checkGroundY: 0f);
            AssertSimulationReportJson(simPath, scenario, "completed", session.FrameIndex, session.SimulationStep, "passed");
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"[Story1] closeStep={invalidationStep}, closePos={positionAtClosure}, publishStep={game.LastNavMeshPublishedStep}, pumps={game.NavMeshUpdatePumps}, finalStep={session.SimulationStep}, finalPos={game.AgentFeetPosition}, plans={game.PlanQueryCount}, replans={game.ReplanCount}, dist={game.TotalDistanceTraveledMeters:0.00}m, maxEucInc={game.MaxEuclideanIncreaseAfterMinMeters:0.00}m, zones={string.Join("->", game.ZoneCrossings.Select(z => z.ZoneId))}");
        }
        finally
        {
            CleanupDirectory(runDir);
        }
    }

    // 6. Story 2 (negative): physical-only barrier produces measurable NoProgress before global timeout.
    [Fact]
    public async Task PhysicalOnlyBarrierTriggersNoProgressBeforeTimeout()
    {
        var ct = TestContext.Current.CancellationToken;
        var runDir = CreateTempRunDirectory();
        try
        {
            const string scenario = "story2-physical-only-negative";
            var layout = TraversalWorldLayout.CreateUDetour(DefaultSeed, directDoorStartsClosed: false);
            var mutations = new[]
            {
                new ScheduledWorldMutation("door.direct", WorldMutationKind.CloseDoorPhysicalOnly, TriggerWhenAgentZLessOrEqual: 5.0f)
            };

            await using var session = await GameTestSession<TraversalScenarioGame>.CreateAsync(
                () => new TraversalScenarioGame(new TraversalScenarioOptions
                {
                    Layout = layout,
                    ScheduledMutations = mutations
                }),
                new GameTestSessionOptions { FixedStepSeconds = FixedDt },
                ct);

            var game = session.Game;
            game.SetPhase("stale-navmesh-approach");
            Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial));
            Assert.Equal(NavMeshPathStatus.Complete, game.LastPlanResult.Status);

            var ex = Assert.Throws<SimulationExpectationException>(() =>
                session.RunUntil(
                    "reach-beacon-against-physical-barrier",
                    g => g.HasReachedGoal,
                    frameDeltaSeconds: FixedDt,
                    maxFrames: 600,
                    progress: CreateRouteProgressRule(maxStallSteps: 24, minDelta: 0.15),
                    maxSimulationSteps: 600,
                    cancellationToken: ct));

            Assert.Equal(SimulationWaitFailureKind.NoProgress, ex.FailureKind);
            Assert.Equal("wait_no_progress", ex.Issue.Code);
            Assert.Equal("agent", ex.Issue.EntityId);
            Assert.True(ex.SimulationStep < 250UL, $"Expected early stall detection, got step {ex.SimulationStep}.");
            Assert.Equal(SimulationReportStatus.Failed, session.Status);
            Assert.True(game.HasDetectedPhysicalBlock);
            Assert.True(game.IsDoorPhysicallyClosed("door.direct"));
            Assert.False(game.IsDoorNavBlocked("door.direct"));
            Assert.True(game.AgentFeetPosition.Z > 0.5f, "Agent capsule must remain on the south side of the physical barrier.");

            var simPath = await session.ExportReportAsync(runDir, scenario, "blocked", ct);
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(simPath, ct));
            var div = doc.RootElement.GetProperty("firstDivergence");
            Assert.Equal("wait_no_progress", div.GetProperty("code").GetString());
            Assert.Equal("no_progress", div.GetProperty("details").GetProperty("failureKind").GetString());
            Assert.Equal("route_progress_meters", div.GetProperty("details").GetProperty("metric").GetString());
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"[Story2Neg] blockStep={game.PhysicalBlockDetectedStep}, failStep={ex.SimulationStep}, pos={game.AgentFeetPosition}, plans={game.PlanQueryCount}, replans={game.ReplanCount}, failure={ex.FailureKind}");
        }
        finally
        {
            CleanupDirectory(runDir);
        }
    }

    // 7. Story 2 (recovery): physical divergence detected, NavMesh synchronized, and recovered in the SAME session without reset/teleport.
    [Fact]
    public async Task PhysicalDivergenceIsDetectedSynchronizedAndRecoveredInSameSession()
    {
        var ct = TestContext.Current.CancellationToken;
        var runDir = CreateTempRunDirectory();
        try
        {
            const string scenario = "story2-divergence-recovery";
            var layout = TraversalWorldLayout.CreateUDetour(DefaultSeed, directDoorStartsClosed: false);
            var mutations = new[]
            {
                new ScheduledWorldMutation("door.direct", WorldMutationKind.CloseDoorPhysicalOnly, TriggerWhenAgentZLessOrEqual: 5.0f)
            };

            await using var session = await GameTestSession<TraversalScenarioGame>.CreateAsync(
                () => new TraversalScenarioGame(new TraversalScenarioOptions
                {
                    Layout = layout,
                    ScheduledMutations = mutations,
                    PhysicalBlockDetectionSteps = 12,
                    NavMeshUpdatesPerStep = 1
                }),
                new GameTestSessionOptions { FixedStepSeconds = FixedDt },
                ct);

            var game = session.Game;
            var initialGameRef = game;
            game.SetPhase("initial-complete-plan");
            Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial));
            Assert.Equal(NavMeshPathStatus.Complete, game.LastPlanResult.Status);

            // Phase 1: run until physical block is detected (before RunUntil's terminal stall marks session failed).
            session.RunUntil(
                "approach-or-detect-physical-block",
                g => g.HasReachedGoal || g.HasDetectedPhysicalBlock,
                frameDeltaSeconds: FixedDt,
                maxFrames: 400,
                progress: CreateRouteProgressRule(maxStallSteps: 40, minDelta: 0.15),
                maxSimulationSteps: 400,
                cancellationToken: ct);

            Assert.Equal(SimulationReportStatus.Passed, session.Status);
            Assert.False(game.HasReachedGoal);
            Assert.True(game.HasDetectedPhysicalBlock);
            Assert.True(game.IsDoorPhysicallyClosed("door.direct"));
            Assert.False(game.IsDoorNavBlocked("door.direct"));

            var blockedStep = session.SimulationStep;
            var blockedPos = game.AgentFeetPosition;
            Assert.True(blockedPos.Z > 0.5f && blockedPos.Z < 2.0f,
                $"Agent should be stopped right in front of door.direct at Z=0, observed Z={blockedPos.Z:0.00}.");

            // Inspect scene at block to confirm discrepancy between physical/visual door and stale NavMesh.
            var blockedSnap = CaptureAndExportCheckpoint(session, runDir, scenario, "blocked", checkGroundY: 0f);
            Assert.True(blockedSnap.TryGetEntity("door.direct", out var doorInspection));
            Assert.True(doorInspection!.Visible);
            Assert.True(blockedSnap.TryGetEntity("agent", out var agentInspection));
            Assert.True(agentInspection!.Position!.Value.Z > doorInspection.Position!.Value.Z);

            // Phase 2: synchronize NavMesh obstacle and pump bounded updates in the SAME session.
            game.SetPhase("sync-navmesh");
            game.StopFollowingPlan();
            game.SynchronizeDoorObstacleToNavMesh("door.direct");
            session.RunUntil(
                "publish-synced-obstacle",
                g => !g.IsNavMeshUpdatePending && g.PublishedNavMeshRevision > 0,
                frameDeltaSeconds: FixedDt,
                maxFrames: 64,
                cancellationToken: ct);

            Assert.True(game.IsDoorNavBlocked("door.direct"));
            CaptureAndExportCheckpoint(session, runDir, scenario, "navmesh-synced", checkGroundY: 0f);

            // Verify agent was NOT teleported or reset.
            Assert.Same(initialGameRef, session.Game);
            Assert.True(Vector3.Distance(blockedPos, game.AgentFeetPosition) < 0.05f);
            Assert.True(session.SimulationStep > blockedStep);

            // Phase 3: replan from current physical position and complete detour in the SAME session.
            game.SetPhase("detour-recovery");
            Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.PhysicalBlockRecovery));
            Assert.Equal(2, game.PlanGeneration);
            Assert.Equal(1, game.ReplanCount);

            var remainingBudget = 1400 - (int)session.SimulationStep;
            session.RunUntil(
                "recover-via-detour",
                g => g.HasReachedGoal,
                frameDeltaSeconds: FixedDt,
                maxFrames: remainingBudget,
                progress: CreateRouteProgressRule(maxStallSteps: 30, minDelta: 0.15),
                maxSimulationSteps: remainingBudget,
                cancellationToken: ct);

            Assert.Equal(SimulationReportStatus.Passed, session.Status);
            Assert.True(game.HasReachedGoal);
            Assert.False(game.HasEnteredZone("zone.direct_gate"));
            Assert.True(game.HasEnteredZone("zone.detour_south_turn"));
            Assert.True(game.HasEnteredZone("zone.detour_gate"));
            Assert.True(game.HasEnteredZone("zone.goal"));

            var simPath = await session.ExportReportAsync(runDir, scenario, "completed", ct);
            CaptureAndExportCheckpoint(session, runDir, scenario, "completed", checkGroundY: 0f);
            AssertSimulationReportJson(simPath, scenario, "completed", session.FrameIndex, session.SimulationStep, "passed");
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"[Story2Rec] blockStep={blockedStep}, blockPos={blockedPos}, publishStep={game.LastNavMeshPublishedStep}, pumps={game.NavMeshUpdatePumps}, finalStep={session.SimulationStep}, finalPos={game.AgentFeetPosition}, plans={game.PlanQueryCount}, replans={game.ReplanCount}, dist={game.TotalDistanceTraveledMeters:0.00}m, maxEucInc={game.MaxEuclideanIncreaseAfterMinMeters:0.00}m, zones={string.Join("->", game.ZoneCrossings.Select(z => z.ZoneId))}");
        }
        finally
        {
            CleanupDirectory(runDir);
        }
    }

    // 8. Story 3: single-access ramp initially blocked, opens at scheduled step, agent climbs to upper level (Y=3.0).
    [Fact]
    public async Task SingleAccessRampBlockedThenOpenedReachesUpperLevelFloor()
    {
        var ct = TestContext.Current.CancellationToken;
        var runDir = CreateTempRunDirectory();
        try
        {
            const string scenario = "story3-ramp-unlock";
            var layout = TraversalWorldLayout.CreateRampUpperLevel(DefaultSeed, rampDoorStartsClosed: true);
            var mutations = new[]
            {
                new ScheduledWorldMutation("door.ramp", WorldMutationKind.OpenDoorSynced, TriggerAtStep: 30)
            };

            await using var session = await GameTestSession<TraversalScenarioGame>.CreateAsync(
                () => new TraversalScenarioGame(new TraversalScenarioOptions
                {
                    Layout = layout,
                    ScheduledMutations = mutations,
                    NavMeshUpdatesPerStep = 1
                }),
                new GameTestSessionOptions { FixedStepSeconds = FixedDt },
                ct);

            var game = session.Game;
            game.SetPhase("initial-blocked-check");
            Assert.False(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial));
            Assert.Equal(PlanDecisionKind.PathPartialUnavailable, game.LastPlanDecision);
            Assert.Equal(NavMeshPathStatus.Partial, game.LastPlanResult.Status);
            Assert.True(game.LastPlanResult.IsCorridorPartial);
            Assert.False(game.IsFollowingPlan);
            Assert.Equal(1, game.PlanQueryCount);

            var startPos = game.AgentFeetPosition;
            CaptureAndExportCheckpoint(session, runDir, scenario, "blocked", checkGroundY: 0f);

            // Wait for door.ramp to open and NavMesh update to publish — NO wall pushing and NO per-tick replanning.
            game.SetPhase("wait-for-gate");
            session.RunUntil(
                "wait-ramp-door-open-and-published",
                g => !g.IsDoorPhysicallyClosed("door.ramp") && !g.IsNavMeshUpdatePending && g.PublishedNavMeshRevision > 0,
                frameDeltaSeconds: FixedDt,
                maxFrames: 120,
                cancellationToken: ct);

            Assert.Equal(1, game.PlanQueryCount); // Zero queries while waiting.
            Assert.True(Vector3.Distance(startPos, game.AgentFeetPosition) < 0.05f, "Agent should not push walls while waiting for blocked gate.");

            // Replan once gate is open and climb ramp to upper floor.
            game.SetPhase("climb-to-upper-goal");
            Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.GateOpened),
                $"Expected complete path up ramp after gate opened, got: {game.LastFailureReason}");
            Assert.Equal(NavMeshPathStatus.Complete, game.LastPlanResult.Status);
            Assert.Equal(2, game.PlanQueryCount);

            session.RunUntil(
                "reach-upper-level-beacon",
                g => g.HasReachedGoal,
                frameDeltaSeconds: FixedDt,
                maxFrames: 1000,
                progress: CreateRouteProgressRule(maxStallSteps: 35, minDelta: 0.12),
                maxSimulationSteps: 1000,
                cancellationToken: ct);

            Assert.Equal(SimulationReportStatus.Passed, session.Status);
            Assert.True(game.HasReachedGoal);
            Assert.True(game.IsAgentGrounded);
            Assert.InRange(game.AgentFeetPosition.Y, 2.75f, 3.25f);
            Assert.True(game.HasEnteredZone("zone.ramp_gate"));
            Assert.True(game.HasEnteredZone("zone.ramp_mid"));
            Assert.True(game.HasEnteredZone("zone.upper_goal"));

            var simPath = await session.ExportReportAsync(runDir, scenario, "completed", ct);
            CaptureAndExportCheckpoint(session, runDir, scenario, "completed", checkGroundY: 3.0f);
            AssertSimulationReportJson(simPath, scenario, "completed", session.FrameIndex, session.SimulationStep, "passed");
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"[Story3] publishStep={game.LastNavMeshPublishedStep}, pumps={game.NavMeshUpdatePumps}, finalStep={session.SimulationStep}, finalPos={game.AgentFeetPosition}, plans={game.PlanQueryCount}, replans={game.ReplanCount}, dist={game.TotalDistanceTraveledMeters:0.00}m, zones={string.Join("->", game.ZoneCrossings.Select(z => z.ZoneId))}");
        }
        finally
        {
            CleanupDirectory(runDir);
        }
    }

    // 9. Story 3 (negative): permanently closed single-access ramp terminates within finite budget without query storm.
    [Fact]
    public async Task PermanentlyClosedRampTerminatesWithinBudgetWithoutQueryStorm()
    {
        var ct = TestContext.Current.CancellationToken;
        var layout = TraversalWorldLayout.CreateRampUpperLevel(DefaultSeed, rampDoorStartsClosed: true);

        await using var session = await GameTestSession<TraversalScenarioGame>.CreateAsync(
            () => new TraversalScenarioGame(new TraversalScenarioOptions { Layout = layout }),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct);

        var game = session.Game;
        game.SetPhase("permanent-block");
        Assert.False(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial));
        Assert.Equal(PlanDecisionKind.PathPartialUnavailable, game.LastPlanDecision);

        // Wait bounded window for a world revision that never arrives -> Timeout with explicit cause and no query storm.
        var ex = Assert.Throws<SimulationExpectationException>(() =>
            session.RunUntil(
                "wait-for-gate-never-opens",
                g => g.PublishedNavMeshRevision > 0,
                frameDeltaSeconds: FixedDt,
                maxFrames: 90,
                cancellationToken: ct));

        Assert.Equal(SimulationWaitFailureKind.Timeout, ex.FailureKind);
        Assert.Equal(1, game.PlanQueryCount);
        Assert.False(game.HasReachedGoal);
        Assert.Contains("PathPartialUnavailable", game.LastFailureReason);
    }

    // 10. Missing entity, start/goal projection failures, wrong-floor XZ proximity, and off-mesh link refusal.
    [Fact]
    public async Task InvalidInputsRejectMissingEntityProjectionFailuresWrongFloorProximityAndOffMeshLinks()
    {
        var ct = TestContext.Current.CancellationToken;

        // 10a. Missing semantic entity fails explicitly before moving.
        var layoutA = TraversalWorldLayout.CreateUDetour(DefaultSeed, directDoorStartsClosed: false);
        await using (var missingSession = await GameTestSession<TraversalScenarioGame>.CreateAsync(
            () => new TraversalScenarioGame(new TraversalScenarioOptions
            {
                Layout = layoutA,
                IncludeGoalEntity = false
            }),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct))
        {
            var game = missingSession.Game;
            Assert.False(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial));
            Assert.Equal(PlanDecisionKind.MissingSemanticEntity, game.LastPlanDecision);
            Assert.Contains("beacon.exit", game.LastFailureReason);
            Assert.False(game.HasResolvedGoal);
            Assert.Equal(0, game.PlanQueryCount);
            Assert.Equal(0UL, missingSession.SimulationStep);
        }

        // 10b. StartProjectionFailed and GoalProjectionFailed are distinguished and never turned into Vector3.Zero.
        await using (var projSession = await GameTestSession<TraversalScenarioGame>.CreateAsync(
            () => new TraversalScenarioGame(new TraversalScenarioOptions { Layout = layoutA }),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct))
        {
            var game = projSession.Game;
            var offMesh = new Vector3(150f, 0f, 150f);

            Assert.False(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.DiagnosticProbe,
                startOverride: offMesh, activateFollowerOnSuccess: false));
            Assert.Equal(NavMeshPathStatus.StartProjectionFailed, game.LastPlanResult.Status);
            Assert.Equal(PlanDecisionKind.StartProjectionFailed, game.LastPlanDecision);
            Assert.Null(game.LastPlanResult.ProjectedStart);

            Assert.False(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.DiagnosticProbe,
                goalOverride: offMesh, activateFollowerOnSuccess: false));
            Assert.Equal(NavMeshPathStatus.GoalProjectionFailed, game.LastPlanResult.Status);
            Assert.Equal(PlanDecisionKind.GoalProjectionFailed, game.LastPlanDecision);
            Assert.NotNull(game.LastPlanResult.ProjectedStart);
            Assert.Null(game.LastPlanResult.ProjectedGoal);
        }

        // 10c. Wrong floor XZ proximity: walking directly underneath upper-floor beacon.exit (same XZ, Y=0 vs Y=3) must NOT satisfy arrival.
        var layoutB = TraversalWorldLayout.CreateRampUpperLevel(DefaultSeed, rampDoorStartsClosed: true);
        await using (var wrongFloorSession = await GameTestSession<TraversalScenarioGame>.CreateAsync(
            () => new TraversalScenarioGame(new TraversalScenarioOptions { Layout = layoutB }),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct))
        {
            var game = wrongFloorSession.Game;
            Assert.True(game.TryResolveSemanticTarget("beacon.exit", out var upperGoal, out _));
            Assert.InRange(upperGoal.Y, 2.9f, 3.1f);

            // Plan to the point on the lower floor directly beneath upperGoal.
            var underGoalLower = new Vector3(upperGoal.X, 0f, upperGoal.Z);
            Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.DiagnosticProbe,
                goalOverride: underGoalLower, activateFollowerOnSuccess: true));

            wrongFloorSession.RunUntil(
                "reach-under-goal-lower",
                g => g.Follower.ReachedTerminalWaypoint,
                frameDeltaSeconds: FixedDt,
                maxFrames: 600,
                progress: CreateRouteProgressRule(),
                maxSimulationSteps: 600,
                cancellationToken: ct);

            // Restore semantic upper goal as active target and prove XZ proximity on wrong floor is NOT arrival!
            Assert.True(game.TryResolveSemanticTarget("beacon.exit", out _, out _));
            Assert.True(game.HorizontalDistanceToGoal <= game.Options.GoalHorizontalTolerance,
                $"Expected agent directly beneath upper goal in XZ, got horizDist={game.HorizontalDistanceToGoal:0.00}m.");
            Assert.True(game.HasEnteredZone("zone.under_goal_lower"));
            Assert.False(game.HasEnteredZone("zone.upper_goal"));
            Assert.False(game.HasReachedGoal, "Standing beneath an upper-level goal at matching XZ must never satisfy arrival.");
        }

        // 10d. Off-mesh link shortcut is conservatively refused via TryFindNextStep without crossing.
        var offMeshLayout = TraversalWorldLayout.CreateUDetour(DefaultSeed, directDoorStartsClosed: true, includeOffMeshShortcut: true);
        await using (var offMeshSession = await GameTestSession<TraversalScenarioGame>.CreateAsync(
            () => new TraversalScenarioGame(new TraversalScenarioOptions
            {
                Layout = offMeshLayout,
                RejectOffMeshLinks = true
            }),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct))
        {
            var game = offMeshSession.Game;
            var nearLinkStart = new Vector3(-4f, 0f, 2.0f);
            Assert.False(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial,
                startOverride: nearLinkStart, activateFollowerOnSuccess: true));
            Assert.Equal(PlanDecisionKind.UnsupportedOffMeshLink, game.LastPlanDecision);
            Assert.False(game.IsFollowingPlan);
        }
    }

    // 11. Oscillation yields NoProgress (no fake credit) and repeated replans obey global budget.
    [Fact]
    public async Task OscillationTriggersNoProgressAndRepeatedReplansRespectGlobalBudget()
    {
        var ct = TestContext.Current.CancellationToken;
        var layout = TraversalWorldLayout.CreateUDetour(DefaultSeed, directDoorStartsClosed: false);

        await using var session = await GameTestSession<TraversalScenarioGame>.CreateAsync(
            () => new TraversalScenarioGame(new TraversalScenarioOptions
            {
                Layout = layout,
                OscillateInPlaceMode = true,
                MaxReplans = 2,
                MaxTotalPlanQueries = 5
            }),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct);

        var game = session.Game;
        Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial));

        var ex = Assert.Throws<SimulationExpectationException>(() =>
            session.RunUntil(
                "oscillation-must-stall",
                g => g.HasReachedGoal,
                frameDeltaSeconds: FixedDt,
                maxFrames: 300,
                progress: CreateRouteProgressRule(maxStallSteps: 30, minDelta: 0.25),
                maxSimulationSteps: 300,
                cancellationToken: ct));

        Assert.Equal(SimulationWaitFailureKind.NoProgress, ex.FailureKind);
        Assert.True(game.TotalDistanceTraveledMeters > 1.0f, "Character physically oscillated back and forth.");
        Assert.True(game.RouteProgressMeters < 1.0, "Oscillation must not accumulate unbounded route progress.");

        // Global replan budget is never reset across retries.
        Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.WorldChangePublished, activateFollowerOnSuccess: false));
        Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.WorldChangePublished, activateFollowerOnSuccess: false));
        Assert.False(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.WorldChangePublished, activateFollowerOnSuccess: false));
        Assert.Equal(PlanDecisionKind.BudgetExhausted, game.LastPlanDecision);
        Assert.Equal(2, game.ReplanCount);
    }

    // 12. Cancellation during execution preserves GameTestSession contract and disposes resources cleanly.
    [Fact]
    public async Task CancellationDuringExecutionPreservesSessionContractAndDisposesCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var layout = TraversalWorldLayout.CreateUDetour(DefaultSeed, directDoorStartsClosed: false);

        // Pre-canceled token during CreateAsync.
        using (var loadCts = new CancellationTokenSource())
        {
            loadCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await GameTestSession<TraversalScenarioGame>.CreateAsync(
                    () => new TraversalScenarioGame(new TraversalScenarioOptions { Layout = layout }),
                    new GameTestSessionOptions { FixedStepSeconds = FixedDt },
                    loadCts.Token));
        }

        // Cancellation during RunUntil leaves Status == Passed and empty Issues.
        await using var session = await GameTestSession<TraversalScenarioGame>.CreateAsync(
            () => new TraversalScenarioGame(new TraversalScenarioOptions { Layout = layout }),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct);

        Assert.True(session.Game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial));
        session.StepFrames(10, FixedDt, cancellationToken: ct);

        using var runCts = new CancellationTokenSource();
        runCts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            session.RunUntil(
                "canceled-traversal",
                g => g.HasReachedGoal,
                frameDeltaSeconds: FixedDt,
                maxFrames: 300,
                progress: CreateRouteProgressRule(),
                cancellationToken: runCts.Token));

        Assert.Equal(SimulationReportStatus.Passed, session.Status);
        Assert.Empty(session.Issues);
    }

    // 13. Determinism: same seed in independent sessions reproduces decisions, zone order, and arrival.
    [Fact]
    public async Task SameSeedReproducesDecisionsZoneCrossingsAndOutcomeAcrossIndependentRuns()
    {
        var ct = TestContext.Current.CancellationToken;

        async Task<(ulong Steps, Vector3 FinalPos, string[] Zones, PlanDecisionKind[] Decisions)> RunOnceAsync()
        {
            var layout = TraversalWorldLayout.CreateUDetour(DefaultSeed, directDoorStartsClosed: false);
            var mutations = new[]
            {
                new ScheduledWorldMutation("door.direct", WorldMutationKind.CloseDoorSynced, TriggerWhenAgentZLessOrEqual: 5.0f)
            };

            await using var session = await GameTestSession<TraversalScenarioGame>.CreateAsync(
                () => new TraversalScenarioGame(new TraversalScenarioOptions
                {
                    Layout = layout,
                    ScheduledMutations = mutations
                }),
                new GameTestSessionOptions { FixedStepSeconds = FixedDt },
                ct);

            var game = session.Game;
            Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial));
            session.RunUntil("until-invalidation", g => g.HasPendingWorldInvalidation, FixedDt, 300, CreateRouteProgressRule(), 300, cancellationToken: ct);
            session.RunUntil("until-published", g => !g.IsNavMeshUpdatePending && g.PublishedNavMeshRevision > 0, FixedDt, 64, cancellationToken: ct);
            Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.WorldChangePublished));
            session.RunUntil("until-goal", g => g.HasReachedGoal, FixedDt, 1200, CreateRouteProgressRule(), 1200, cancellationToken: ct);

            return (
                session.SimulationStep,
                game.AgentFeetPosition,
                game.ZoneCrossings.Select(z => z.ZoneId).ToArray(),
                game.PlanHistory.Select(p => p.Decision).ToArray());
        }

        var first = await RunOnceAsync();
        var second = await RunOnceAsync();

        Assert.Equal(first.Steps, second.Steps);
        Assert.Equal(first.Zones, second.Zones);
        Assert.Equal(first.Decisions, second.Decisions);
        Assert.True(Vector3.Distance(first.FinalPos, second.FinalPos) <= 1e-4f);
    }

    // 14. Two frame cadences (1 fixed step/frame vs 3 fixed steps/frame) with same fixed step yield equivalent outcome.
    [Fact]
    public async Task MultiStepFrameCadenceMatchesSingleStepOutcomeAtEquivalentCheckpoints()
    {
        var ct = TestContext.Current.CancellationToken;

        async Task<(ulong Steps, ulong Frames, Vector3 FinalPos, string[] Zones)> RunWithFrameDeltaAsync(double frameDelta)
        {
            var layout = TraversalWorldLayout.CreateUDetour(DefaultSeed, directDoorStartsClosed: true);
            await using var session = await GameTestSession<TraversalScenarioGame>.CreateAsync(
                () => new TraversalScenarioGame(new TraversalScenarioOptions { Layout = layout }),
                new GameTestSessionOptions { FixedStepSeconds = FixedDt },
                ct);

            var game = session.Game;
            Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial));
            session.RunUntil(
                "reach-goal-cadence",
                g => g.HasReachedGoal,
                frameDeltaSeconds: frameDelta,
                maxFrames: 1200,
                progress: CreateRouteProgressRule(maxStallSteps: 36, minDelta: 0.15),
                maxSimulationSteps: 1200,
                cancellationToken: ct);

            return (
                session.SimulationStep,
                session.FrameIndex,
                game.AgentFeetPosition,
                game.ZoneCrossings.Select(z => z.ZoneId).ToArray());
        }

        var singleStep = await RunWithFrameDeltaAsync(FixedDt);
        var multiStep = await RunWithFrameDeltaAsync(3.0 * FixedDt);

        Assert.Equal(singleStep.Zones, multiStep.Zones);
        Assert.True(multiStep.Frames < singleStep.Frames, "Multi-step cadence should use fewer logical frames.");
        // Because RunUntil evaluates predicate at frame boundaries (every 3 steps), step count differs by at most 2 steps.
        Assert.InRange(Math.Abs((long)singleStep.Steps - (long)multiStep.Steps), 0L, 2L);
        Assert.True(Vector3.Distance(singleStep.FinalPos, multiStep.FinalPos) <= 0.35f);
    }

    // 15. Distinct seeds produce genuinely distinct geometry positions and all complete traversal.
    [Fact]
    public async Task DistinctSeedsProduceDistinctValidGeometryAndCompleteTraversal()
    {
        var ct = TestContext.Current.CancellationToken;
        int[] seeds = [101, 2026, 98765];
        var observedStarts = new List<Vector3>(seeds.Length);
        var observedGoals = new List<Vector3>(seeds.Length);

        foreach (var seed in seeds)
        {
            var layout = TraversalWorldLayout.CreateUDetour(seed, directDoorStartsClosed: false);
            observedStarts.Add(layout.AgentStartFeet);
            observedGoals.Add(layout.GoalFeet);

            await using var session = await GameTestSession<TraversalScenarioGame>.CreateAsync(
                () => new TraversalScenarioGame(new TraversalScenarioOptions { Layout = layout }),
                new GameTestSessionOptions { FixedStepSeconds = FixedDt },
                ct);

            var game = session.Game;
            Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial));
            session.RunUntil("reach-goal-seed", g => g.HasReachedGoal, FixedDt, 600, CreateRouteProgressRule(), 600, cancellationToken: ct);
            Assert.True(game.HasReachedGoal);
        }

        // Prove seeds actually changed positions rather than accidentally producing identical geometry.
        Assert.True(Vector3.Distance(observedStarts[0], observedStarts[1]) > 0.05f);
        Assert.True(Vector3.Distance(observedStarts[1], observedStarts[2]) > 0.05f);
        Assert.True(Vector3.Distance(observedGoals[0], observedGoals[1]) > 0.05f);
    }

    // 16. Cost separation and zero recurring managed allocations in warmed steering/progress and warmed PlanPath.
    [Fact]
    public async Task WarmedSteeringAndProgressEvaluationAllocatesZeroManagedBytesAndSeparatesCosts()
    {
        var ct = TestContext.Current.CancellationToken;
        var layout = TraversalWorldLayout.CreateUDetour(DefaultSeed, directDoorStartsClosed: true);

        // 16a. Control run without instrumentation.
        await using (var controlSession = await GameTestSession<TraversalScenarioGame>.CreateAsync(
            () => new TraversalScenarioGame(new TraversalScenarioOptions { Layout = layout }),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct))
        {
            Assert.True(controlSession.Game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial));
            controlSession.RunUntil("control-u-detour", g => g.HasReachedGoal, FixedDt, 1200, CreateRouteProgressRule(), 1200, cancellationToken: ct);
            Assert.True(controlSession.Game.HasReachedGoal);
        }

        // 16b. Instrumented run with PerformanceRegionRecorder + synchronous zero-alloc steering & warmed query check.
        var recorder = new PerformanceRegionRecorder(
            ["traversal.steering", "traversal.character_step", "traversal.physics_step"],
            maxSamplesPerRegion: 1500,
            measureThreadAllocations: true);

        await using var session = await GameTestSession<TraversalScenarioGame>.CreateAsync(
            () => new TraversalScenarioGame(new TraversalScenarioOptions
            {
                Layout = layout,
                Recorder = recorder
            }),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct);

        var game = session.Game;
        Assert.True(game.SetupElapsedMs >= 0.0);
        Assert.True(game.BakeElapsedMs >= 0.0);
        Assert.True(game.PrewarmElapsedMs >= 0.0);
        Assert.True(game.PrewarmedNodeCapacity > 0);
        Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial));

        // Warmup steering and warmed PlanPath before measuring synchronous managed allocations.
        var follower = game.Follower;
        var query = game.Query;
        var scratch = new Vector3[WaypointRouteFollower.DefaultCapacity];
        var probeStart = layout.AgentStartFeet;
        var probeGoal = layout.GoalFeet;

        for (var i = 0; i < 16; i++)
        {
            _ = follower.Evaluate(probeStart);
            _ = query.PlanPath(probeStart, probeGoal, scratch, TraversalScenarioGame.DefaultQueryHalfExtents);
        }

        // Measure steering + progress evaluation strictly synchronously (no awaits or assertions inside window).
        var progressSum = 0f;
        var steerAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            var s = follower.Evaluate(probeStart);
            progressSum += s.ProjectedProgressMeters + s.DesiredHorizontalDirection.X;
        }
        var steerAllocBytes = GC.GetAllocatedBytesForCurrentThread() - steerAllocBefore;

        Assert.True(float.IsFinite(progressSum));
        Assert.Equal(0L, steerAllocBytes);

        // Measure warmed PlanPath strictly synchronously.
        var completeHits = 0;
        var queryAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 64; i++)
        {
            var r = query.PlanPath(probeStart, probeGoal, scratch, TraversalScenarioGame.DefaultQueryHalfExtents);
            if (r.IsComplete)
                completeHits++;
        }
        var queryAllocBytes = GC.GetAllocatedBytesForCurrentThread() - queryAllocBefore;

        Assert.Equal(64, completeHits);
        Assert.Equal(0L, queryAllocBytes);

        // Now execute full physical run and inspect PerformanceRegionRecorder summaries.
        var advance = session.RunUntil("instrumented-u-detour", g => g.HasReachedGoal, FixedDt, 1200, CreateRouteProgressRule(), 1200, cancellationToken: ct);
        var regions = recorder.SummarizeAll();
        Assert.Equal(3, regions.Count);
        Assert.Equal(advance.FixedStepsExecuted, regions[0].Distribution.Count);
        Assert.Equal(0L, regions[0].ThreadAllocatedBytesTotal); // Steering region is 0 bytes across the entire run.
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"[Perf] setupMs={game.SetupElapsedMs:0.00}, bakeMs={game.BakeElapsedMs:0.00}, prewarmMs={game.PrewarmElapsedMs:0.00}, prewarmNodes={game.PrewarmedNodeCapacity}, steer1000Alloc={steerAllocBytes}B, query64Alloc={queryAllocBytes}B, steerMeanMs={regions[0].Distribution.Mean:0.0000}, charMeanMs={regions[1].Distribution.Mean:0.0000}, physMeanMs={regions[2].Distribution.Mean:0.0000}, steerRunAlloc={regions[0].ThreadAllocatedBytesTotal}B");
    }

    // 17. Automatic physical obstacle discovery via CharacterController.TryGetPathObstacle (named door + anonymous barrier).
    [Fact]
    public async Task PhysicalDivergenceDiscoversBlockingColliderAutomaticallyAndRecoversWithoutDoorHint()
    {
        var ct = TestContext.Current.CancellationToken;
        var layout = TraversalWorldLayout.CreateUDetour(DefaultSeed, directDoorStartsClosed: false);

        // 17a. Named door closed physically only -> agent discovers collider bounds AND correlates semantic ID "door.direct".
        await using (var namedSession = await GameTestSession<TraversalScenarioGame>.CreateAsync(
            () => new TraversalScenarioGame(new TraversalScenarioOptions
            {
                Layout = layout,
                ScheduledMutations =
                [
                    new ScheduledWorldMutation("door.direct", WorldMutationKind.CloseDoorPhysicalOnly, TriggerWhenAgentZLessOrEqual: 5.0f)
                ],
                PhysicalBlockDetectionSteps = 12,
                NavMeshUpdatesPerStep = 1
            }),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct))
        {
            var game = namedSession.Game;
            game.SetPhase("auto-discover-named-door");
            Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial));

            namedSession.RunUntil(
                "detect-named-physical-block",
                g => g.HasReachedGoal || g.HasDetectedPhysicalBlock,
                frameDeltaSeconds: FixedDt,
                maxFrames: 400,
                progress: CreateRouteProgressRule(maxStallSteps: 40, minDelta: 0.15),
                maxSimulationSteps: 400,
                cancellationToken: ct);

            Assert.True(game.HasDetectedPhysicalBlock);
            var blockedPos = game.AgentFeetPosition;
            var blockedStep = namedSession.SimulationStep;

            game.StopFollowingPlan();
            Assert.True(game.TryDiscoverAndSynchronizeBlockingObstacle(out var discovered));
            Assert.Equal("door.direct", discovered.MatchedSemanticEntityId);
            Assert.True(discovered.RegisteredNavObstacleId.IsValid);
            Assert.True(game.IsDoorNavBlocked("door.direct"));

            namedSession.RunUntil(
                "publish-discovered-named-obstacle",
                g => !g.IsNavMeshUpdatePending && g.PublishedNavMeshRevision > 0,
                frameDeltaSeconds: FixedDt,
                maxFrames: 64,
                cancellationToken: ct);

            Assert.True(Vector3.Distance(blockedPos, game.AgentFeetPosition) < 0.05f);
            Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.PhysicalBlockRecovery));

            var remaining = 1400 - (int)namedSession.SimulationStep;
            namedSession.RunUntil("recover-named-door", g => g.HasReachedGoal, FixedDt, remaining, CreateRouteProgressRule(), remaining, cancellationToken: ct);
            Assert.Equal(SimulationReportStatus.Passed, namedSession.Status);
            Assert.True(game.HasReachedGoal);
            Assert.True(namedSession.SimulationStep > blockedStep);
            Assert.True(game.HasEnteredZone("zone.detour_south_turn"));
            Assert.True(game.HasEnteredZone("zone.detour_gate"));
            Assert.False(game.HasEnteredZone("zone.direct_gate"));

            TestContext.Current.TestOutputHelper?.WriteLine(
                $"[AutoDiscoverNamed] entity={discovered.MatchedSemanticEntityId}, blockStep={blockedStep}, finalStep={namedSession.SimulationStep}, dist={game.TotalDistanceTraveledMeters:0.00}m");
        }

        // 17b. Anonymous physical barrier (no scene entity, no registered door) -> discovered purely from physics collider bounds.
        await using (var anonSession = await GameTestSession<TraversalScenarioGame>.CreateAsync(
            () => new TraversalScenarioGame(new TraversalScenarioOptions
            {
                Layout = layout,
                ScheduledMutations =
                [
                    new ScheduledWorldMutation(
                        DoorId: "unexpected.debris",
                        Kind: WorldMutationKind.SpawnUnexpectedPhysicalBarrier,
                        TriggerWhenAgentZLessOrEqual: 5.0f,
                        BarrierCenter: new Vector3(0f, 1.5f, 0f),
                        BarrierSize: new Vector3(3.4f, 3.0f, 1.0f))
                ],
                PhysicalBlockDetectionSteps = 12,
                NavMeshUpdatesPerStep = 1
            }),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct))
        {
            var game = anonSession.Game;
            game.SetPhase("auto-discover-anonymous-barrier");
            Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.Initial));

            anonSession.RunUntil(
                "detect-anon-physical-block",
                g => g.HasReachedGoal || g.HasDetectedPhysicalBlock,
                frameDeltaSeconds: FixedDt,
                maxFrames: 400,
                progress: CreateRouteProgressRule(maxStallSteps: 40, minDelta: 0.15),
                maxSimulationSteps: 400,
                cancellationToken: ct);

            Assert.True(game.HasDetectedPhysicalBlock);
            var blockedStep = anonSession.SimulationStep;

            game.StopFollowingPlan();
            Assert.True(game.TryDiscoverAndSynchronizeBlockingObstacle(out var discovered));
            Assert.Null(discovered.MatchedSemanticEntityId);
            Assert.True(discovered.RegisteredNavObstacleId.IsValid);
            var discoveredCenter = (discovered.ColliderBounds.Min + discovered.ColliderBounds.Max) * 0.5f;
            Assert.True(Vector3.Distance(discoveredCenter, new Vector3(0f, 1.5f, 0f)) < 0.05f);

            anonSession.RunUntil(
                "publish-discovered-anon-obstacle",
                g => !g.IsNavMeshUpdatePending && g.PublishedNavMeshRevision > 0,
                frameDeltaSeconds: FixedDt,
                maxFrames: 64,
                cancellationToken: ct);

            Assert.True(game.TryPlanToSemanticGoal("beacon.exit", PlanTriggerReason.PhysicalBlockRecovery));
            var remaining = 1400 - (int)anonSession.SimulationStep;
            anonSession.RunUntil("recover-anon-barrier", g => g.HasReachedGoal, FixedDt, remaining, CreateRouteProgressRule(), remaining, cancellationToken: ct);

            Assert.Equal(SimulationReportStatus.Passed, anonSession.Status);
            Assert.True(game.HasReachedGoal);
            Assert.True(anonSession.SimulationStep > blockedStep);
            Assert.True(game.HasEnteredZone("zone.detour_south_turn"));
            Assert.True(game.HasEnteredZone("zone.detour_gate"));
            Assert.False(game.HasEnteredZone("zone.direct_gate"));

            TestContext.Current.TestOutputHelper?.WriteLine(
                $"[AutoDiscoverAnon] entity=<none>, center={discoveredCenter}, blockStep={blockedStep}, finalStep={anonSession.SimulationStep}, dist={game.TotalDistanceTraveledMeters:0.00}m");
        }
    }

    // 18. Multi-level connectivity diagnostics: validates healthy ramp chain and localizes broken upper-slab overlap.
    [Fact]
    public async Task MultiLevelConnectivityDiagnosticsValidatesHealthyRampAndLocalizesBrokenUpperTransition()
    {
        var ct = TestContext.Current.CancellationToken;
        var healthyLayout = TraversalWorldLayout.CreateRampUpperLevel(DefaultSeed, rampDoorStartsClosed: false);

        NavMeshConnectivityWaypoint[] BuildRampChain(TraversalWorldLayout layout) =>
        [
            new("lower_start", layout.AgentStartFeet, FloorLevel: 0),
            new("ramp_base", new Vector3(9f, 0f, 7.5f), FloorLevel: 0),
            new("ramp_mid", new Vector3(9f, 1.5f, 1.0f), FloorLevel: 0),
            new("ramp_top", new Vector3(9f, 3.0f, -5.0f), FloorLevel: 1),
            new("upper_goal", layout.GoalFeet, FloorLevel: 1),
        ];

        // 18a. Healthy Layout B reports all 4 vertical transitions connected.
        await using (var healthySession = await GameTestSession<TraversalScenarioGame>.CreateAsync(
            () => new TraversalScenarioGame(new TraversalScenarioOptions { Layout = healthyLayout }),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct))
        {
            var chain = BuildRampChain(healthyLayout);
            var report = NavMeshConnectivityDiagnostics.ProbeChain(
                healthySession.Game.Query,
                chain,
                TraversalScenarioGame.DefaultQueryHalfExtents);

            Assert.True(report.AllConnected);
            Assert.Equal(-1, report.FirstBrokenLegIndex);
            Assert.Null(report.FirstBrokenLeg);
            Assert.Equal(4, report.Legs.Count);
            Assert.All(report.Legs, leg => Assert.Equal(NavMeshPathStatus.Complete, leg.Status));
        }

        // 18b. Negative control: upper slab intentionally extends south over the ramp top (Z=-3.0),
        // pinching the vertical clearance and breaking ONLY the ramp_mid -> ramp_top transition.
        var brokenSolids = healthyLayout.StaticSolids
            .Select(s => s.SemanticId == "floor.upper"
                ? s with { Center = new Vector3(2.75f, 2.8f, -6.0f), Size = new Vector3(17.5f, 0.4f, 6.0f) }
                : s)
            .ToArray();

        var brokenLayout = new TraversalWorldLayout
        {
            Kind = healthyLayout.Kind,
            Name = "layout-b-broken-upper-overlap",
            Seed = healthyLayout.Seed,
            AgentStartFeet = healthyLayout.AgentStartFeet,
            GoalFeet = healthyLayout.GoalFeet,
            GoalVisualSize = healthyLayout.GoalVisualSize,
            ExpectedGoalFloorLevel = healthyLayout.ExpectedGoalFloorLevel,
            ExpectedGoalFloorY = healthyLayout.ExpectedGoalFloorY,
            StaticSolids = brokenSolids,
            Doors = healthyLayout.Doors,
            Zones = healthyLayout.Zones,
            OffMeshLinks = healthyLayout.OffMeshLinks
        };

        await using (var brokenSession = await GameTestSession<TraversalScenarioGame>.CreateAsync(
            () => new TraversalScenarioGame(new TraversalScenarioOptions { Layout = brokenLayout }),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct))
        {
            var chain = BuildRampChain(brokenLayout);
            var report = NavMeshConnectivityDiagnostics.ProbeChain(
                brokenSession.Game.Query,
                chain,
                TraversalScenarioGame.DefaultQueryHalfExtents);

            Assert.False(report.AllConnected);
            Assert.NotNull(report.FirstBrokenLeg);
            Assert.Equal("ramp_mid", report.FirstBrokenLeg!.Value.FromLabel);
            Assert.Equal("ramp_top", report.FirstBrokenLeg!.Value.ToLabel);
            Assert.Equal(NavMeshPathStatus.Partial, report.FirstBrokenLeg!.Value.Status);
            Assert.True(report.FirstBrokenLeg!.Value.Flags.HasFlag(NavMeshPathFlags.CorridorPartial));
            Assert.True(report.Legs[0].IsConnected); // lower_start -> ramp_base still connected
            Assert.True(report.Legs[1].IsConnected); // ramp_base -> ramp_mid still connected
            Assert.True(report.Legs[3].IsConnected); // ramp_top -> upper_goal still connected

            TestContext.Current.TestOutputHelper?.WriteLine(
                $"[RampDiagBroken] brokenLeg={report.FirstBrokenLeg.Value.FromLabel}->{report.FirstBrokenLeg.Value.ToLabel}, status={report.FirstBrokenLeg.Value.Status}, flags={report.FirstBrokenLeg.Value.Flags}, lastWaypoint={report.FirstBrokenLeg.Value.LastReachedWaypoint}");
        }
    }

    private static SceneInspectionSnapshot CaptureAndExportCheckpoint(
        GameTestSession<TraversalScenarioGame> session,
        string runDir,
        string scenario,
        string checkpoint,
        float checkGroundY)
    {
        var snapshot = SceneInspector.Capture(session.Game.World, new SceneInspectionRequest
        {
            Scenario = scenario,
            Checkpoint = checkpoint,
            FrameIndex = (long)session.FrameIndex,
            SimulationStep = (long)session.SimulationStep,
            Bindings = session.Game.GetBindings()
        });
        Assert.Equal(InspectionStatus.Passed, snapshot.Status);
        var inspPath = SceneInspectionJsonWriter.WriteToRunDirectory(snapshot, runDir);
        Assert.True(File.Exists(inspPath));

        var spatial = new SpatialValidation(snapshot);
        spatial.Ground("agent", session.Game.AgentFeetPosition, height: checkGroundY, gapLimit: 0.25f, burialLimit: 0.15f);
        Assert.True(spatial.Passed, $"Spatial ground check failed at checkpoint '{checkpoint}' (feetY={session.Game.AgentFeetPosition.Y:0.00}, expectedY={checkGroundY:0.00}).");
        var spatialPath = spatial.WriteToRunDirectory(runDir);
        Assert.True(File.Exists(spatialPath));

        return snapshot;
    }

    private static void AssertSimulationReportJson(
        string path,
        string expectedScenario,
        string expectedCheckpoint,
        ulong expectedFrameIndex,
        ulong expectedSimulationStep,
        string expectedStatus)
    {
        Assert.True(File.Exists(path));
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("simulation", root.GetProperty("kind").GetString());
        Assert.Equal(expectedScenario, root.GetProperty("scenario").GetString());
        Assert.Equal(expectedCheckpoint, root.GetProperty("checkpoint").GetString());
        Assert.Equal(expectedFrameIndex, root.GetProperty("frameIndex").GetUInt64());
        Assert.Equal(expectedSimulationStep, root.GetProperty("simulationStep").GetUInt64());
        Assert.Equal(expectedStatus, root.GetProperty("status").GetString());
    }

    private static string CreateTempRunDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "smoke-nav-traversal-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
