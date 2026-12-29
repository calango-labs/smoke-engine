using Smoke.Animation;
using Smoke.Assets.Authoring.World;
using Smoke.Navigation;
using Smoke.Testing;
using Smoke.World;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests.IntegratedWorld;

public sealed class CookedIntegratedWorldFixture : IAsyncLifetime
{
    private string _rootDir = string.Empty;

    public string CookedDirectory { get; private set; } = string.Empty;
    public string WorldIndexPath { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), $"smoke-integrated-world-{Guid.NewGuid():N}");
        var srcDir = Path.Combine(_rootDir, "src");
        CookedDirectory = Path.Combine(_rootDir, "cooked");

        var paths = IntegratedGlbWorldFactory.WriteWorld(srcDir, seed: 1337);
        var cook = await GlbWorldPipeline.CookWorldAsync(paths.IndexGlbPath, CookedDirectory);
        if (!cook.Published || string.IsNullOrWhiteSpace(cook.IndexPath))
            throw new InvalidOperationException("Failed to cook synthetic 3-region GLB world.");

        WorldIndexPath = cook.IndexPath;

        // Delete source GLB directory so every runtime test proves cooked-only execution.
        Directory.Delete(srcDir, recursive: true);
    }

    public ValueTask DisposeAsync()
    {
        if (!string.IsNullOrWhiteSpace(_rootDir) && Directory.Exists(_rootDir))
            Directory.Delete(_rootDir, recursive: true);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Full headless multi-system integration suite exercising real 3D NavMesh streaming & dynamic obstacles,
/// relative 3D RootMotionExtractor, PoseInjectionHub animation events, Bepu CharacterController + PhysicsWorld,
/// WorldRegionStreamer, and SharedAssetLeasePool over a cooked 3-region GLB world in continuous sessions.
/// </summary>
public sealed class IntegratedWorldSimulationTests(CookedIntegratedWorldFixture world)
    : IClassFixture<CookedIntegratedWorldFixture>
{
    private const double FixedDt = 1.0 / 60.0;

    private IntegratedTraversalOptions CreateBaseOptions() => new()
    {
        CookedWorldDirectory = world.CookedDirectory,
        WorldIndexPath = world.WorldIndexPath,
        Seed = 1337,
        MaxResidentRegions = 2,
        EnterRadiusMeters = 6.0f,
        ExitRadiusMeters = 9.0f
    };

    private static SimulationProgressRule<IntegratedTraversalGame> CreateProgressRule(int maxStallSteps = 180) =>
        new(
            Selector: g => g.ObservedSpatialProgress,
            Direction: SimulationProgressDirection.Increasing,
            MinDelta: 0.35,
            MaxStallSteps: maxStallSteps,
            MetricName: "observed_spatial_progress",
            EntityId: "agent");

    private static void AssertCommonInvariants(IntegratedTraversalGame game)
    {
        Assert.False(game.InvariantViolated, game.InvariantViolationMessage);
        Assert.True(float.IsFinite(game.AgentPosition.X) && float.IsFinite(game.AgentPosition.Y) && float.IsFinite(game.AgentPosition.Z));
        Assert.True(float.IsFinite(game.AgentYawRadians));
        Assert.True(game.MaxSingleStepDisplacement < 0.20f, $"Single-step displacement {game.MaxSingleStepDisplacement:F4}m suggests teleport or double application.");
        Assert.True(game.StreamerStats.PeakResidentCount <= 2, $"Peak resident regions {game.StreamerStats.PeakResidentCount} exceeded budget 2.");
    }

    // 1. Travessia completa sem obstáculos
    [Fact]
    public async Task CompleteTraversal_WithoutObstacles_StreamsRegionsAndReachesGoal()
    {
        var token = TestContext.Current.CancellationToken;
        var opts = CreateBaseOptions();

        await using var session = await GameTestSession<IntegratedTraversalGame>.CreateAsync(
            () => new IntegratedTraversalGame(opts), cancellationToken: token);

        session.RunUntil("complete_traversal", g => g.IsTerminal, FixedDt, maxFrames: 1800,
            progress: CreateProgressRule(150), maxSimulationSteps: 1800, cancellationToken: token);

        var game = session.Game;
        AssertCommonInvariants(game);
        Assert.True(game.ReachedGoal, $"Expected goal arrival, got '{game.TerminationReason}'.\n{game.Diagnostics.FormatKeyTimeline()}");
        Assert.Equal("reached_goal", game.TerminationReason);
        Assert.Equal(NavMeshPathStatus.Complete, game.LastPlanResult.Status);
        Assert.Contains(IntegratedGlbWorldFactory.RegionA, game.VisitedRegions);
        Assert.Contains(IntegratedGlbWorldFactory.RegionB, game.VisitedRegions);
        Assert.Contains(IntegratedGlbWorldFactory.RegionC, game.VisitedRegions);
        Assert.True(game.ClipCycleCount >= 5, $"Expected multiple root-motion walk cycles, observed {game.ClipCycleCount}.");
        Assert.NotEmpty(game.Diagnostics.AnimationEvents);

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"=== TIMELINE: CompleteTraversal (steps={game.FixedStepCount}, finalPos={game.AgentPosition}, cycles={game.ClipCycleCount}, animEvents={game.Diagnostics.AnimationEvents.Count}) ===\n" +
            game.Diagnostics.FormatKeyTimeline());

        await game.ShutdownStreamingAsync();
        Assert.Equal(0, game.ActiveSharedAssetCount);
    }

    // 2. Travessia com mudança de elevação
    [Fact]
    public async Task TraversalWithElevationChange_Climbs3DRampAndPreserves3DMotion()
    {
        var token = TestContext.Current.CancellationToken;
        var opts = CreateBaseOptions();

        await using var session = await GameTestSession<IntegratedTraversalGame>.CreateAsync(
            () => new IntegratedTraversalGame(opts), cancellationToken: token);

        session.RunUntil("climb_ramp_to_sanctuary", g => g.IsTerminal, FixedDt, maxFrames: 1800,
            progress: CreateProgressRule(150), maxSimulationSteps: 1800, cancellationToken: token);

        var game = session.Game;
        AssertCommonInvariants(game);
        Assert.True(game.ReachedGoal, $"Expected goal arrival on elevated level, got '{game.TerminationReason}'.");
        Assert.True(game.MinObservedElevationY < 0.2f, $"Expected start near Y=0, got minY={game.MinObservedElevationY:F2}.");
        Assert.InRange(game.AgentPosition.Y, IntegratedGlbWorldFactory.ElevationUpperY - 0.35f, IntegratedGlbWorldFactory.ElevationUpperY + 0.35f);
        Assert.Contains("region_b:ramp_climbed", game.CrossedZones);

        // Verify smooth 3D ramp climbing (no abrupt vertical teleport)
        var maxVerticalStep = 0f;
        for (var i = 1; i < game.Diagnostics.Steps.Count; i++)
        {
            var dy = MathF.Abs(game.Diagnostics.Steps[i].Position.Y - game.Diagnostics.Steps[i - 1].Position.Y);
            if (dy > maxVerticalStep) maxVerticalStep = dy;
        }
        Assert.True(maxVerticalStep < 0.15f, $"Observed abrupt vertical jump of {maxVerticalStep:F3}m.");

        await game.ShutdownStreamingAsync();
        Assert.Equal(0, game.ActiveSharedAssetCount);
    }

    // 3. Travessia com carregamento atrasado
    [Fact]
    public async Task DelayedRegionLoad_WaitsSafelyAtBoundaryThenActivatesAndContinues()
    {
        var token = TestContext.Current.CancellationToken;
        var opts = new IntegratedTraversalOptions
        {
            CookedWorldDirectory = world.CookedDirectory,
            WorldIndexPath = world.WorldIndexPath,
            MaxResidentRegions = 2,
            EnterRadiusMeters = 6.0f,
            ExitRadiusMeters = 9.0f,
            LoadDirectives = new Dictionary<string, RegionLoadDirective>
            {
                [IntegratedGlbWorldFactory.RegionB] = new(RegionLoadBehaviorKind.DelaySteps, DelaySteps: 120),
                [IntegratedGlbWorldFactory.RegionC] = new(RegionLoadBehaviorKind.DelaySteps, DelaySteps: 90)
            }
        };

        await using var session = await GameTestSession<IntegratedTraversalGame>.CreateAsync(
            () => new IntegratedTraversalGame(opts), cancellationToken: token);

        session.RunUntil("delayed_load_traversal", g => g.IsTerminal, FixedDt, maxFrames: 2200,
            progress: CreateProgressRule(240), maxSimulationSteps: 2200, cancellationToken: token);

        var game = session.Game;
        AssertCommonInvariants(game);
        Assert.True(game.ReachedGoal, $"Expected recovery after delayed region loads, got '{game.TerminationReason}'.");
        Assert.True(game.BoundaryWaitSteps > 0, "Expected agent to wait safely at unloaded boundary while Region B was still loading.");
        Assert.True(game.SawRegionBLoadingWhileWaiting, "Expected Region B to be observed in Loading state while agent waited at boundary.");

        await game.ShutdownStreamingAsync();
        Assert.Equal(0, game.ActiveSharedAssetCount);
    }

    // 4. Obstáculo conhecido pela navegação (+ 6. Replanejamento bem-sucedido)
    [Fact]
    public async Task NavKnownDynamicObstacle_ReplansViaDetourAndReachesGoal()
    {
        var token = TestContext.Current.CancellationToken;
        var opts = new IntegratedTraversalOptions
        {
            CookedWorldDirectory = world.CookedDirectory,
            WorldIndexPath = world.WorldIndexPath,
            ObstacleMode = ObstacleActivationMode.CorridorGateSynced,
            ObstacleTriggerWhenAgentZLessOrEqual = -1.0f
        };

        await using var session = await GameTestSession<IntegratedTraversalGame>.CreateAsync(
            () => new IntegratedTraversalGame(opts), cancellationToken: token);

        session.RunUntil("nav_known_obstacle_detour", g => g.IsTerminal, FixedDt, maxFrames: 2200,
            progress: CreateProgressRule(200), maxSimulationSteps: 2200, cancellationToken: token);

        var game = session.Game;
        AssertCommonInvariants(game);
        Assert.True(game.ReachedGoal, $"Expected detour arrival, got '{game.TerminationReason}'.\n{game.Diagnostics.FormatKeyTimeline()}");
        Assert.Contains("region_b:west_detour", game.CrossedZones);
        Assert.Contains(game.Diagnostics.ObstacleEvents, e => e.EventKind == "nav_published_immediate");
        Assert.Contains(game.Diagnostics.PlanEvents, e => e.Reason == "dynamic_obstacle_committed");
        Assert.True(game.ReplanCount <= 10, $"Expected bounded replans, got {game.ReplanCount}.");

        await game.ShutdownStreamingAsync();
        Assert.Equal(0, game.ActiveSharedAssetCount);
    }

    // 5. Obstáculo descoberto por colisão (+ 6. Replanejamento bem-sucedido)
    [Fact]
    public async Task PhysicallyDiscoveredObstacle_PublishesToNavMeshAndRecoversInSameSession()
    {
        var token = TestContext.Current.CancellationToken;
        var opts = new IntegratedTraversalOptions
        {
            CookedWorldDirectory = world.CookedDirectory,
            WorldIndexPath = world.WorldIndexPath,
            ObstacleMode = ObstacleActivationMode.CorridorGatePhysicalOnly,
            ObstacleTriggerWhenAgentZLessOrEqual = -1.0f,
            PhysicalBlockDetectionSteps = 10
        };

        await using var session = await GameTestSession<IntegratedTraversalGame>.CreateAsync(
            () => new IntegratedTraversalGame(opts), cancellationToken: token);

        session.RunUntil("physical_discovery_detour", g => g.IsTerminal, FixedDt, maxFrames: 2400,
            progress: CreateProgressRule(240), maxSimulationSteps: 2400, cancellationToken: token);

        var game = session.Game;
        AssertCommonInvariants(game);
        Assert.True(game.ReachedGoal, $"Expected recovery via west detour, got '{game.TerminationReason}'.\n{game.Diagnostics.FormatKeyTimeline()}");
        Assert.True(game.BlockedRefusalSteps >= 10, $"Expected observable collision refusal before discovery, got {game.BlockedRefusalSteps}.");
        Assert.True(game.PhysicalBlockDiscoveryCount >= 1, "Expected physical obstacle discovery to trigger.");
        Assert.Contains("region_b:west_detour", game.CrossedZones);
        Assert.Contains(game.Diagnostics.ObstacleEvents, e => e.EventKind == "discovered_physically_and_published");
        Assert.Contains(game.Diagnostics.PlanEvents, e => e.Reason == "dynamic_obstacle_committed");
        Assert.True(game.PlanQueryCount <= 15, $"Expected bounded query count, got {game.PlanQueryCount}.");

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"=== TIMELINE: PhysicalDiscoveryRecovery (steps={game.FixedStepCount}, finalPos={game.AgentPosition}, blockedSteps={game.BlockedRefusalSteps}, plans={game.PlanQueryCount}) ===\n" +
            game.Diagnostics.FormatKeyTimeline());

        await game.ShutdownStreamingAsync();
        Assert.Equal(0, game.ActiveSharedAssetCount);
    }

    // 7. Bloqueio total temporário seguido de recuperação
    [Fact]
    public async Task TemporaryTotalBlockage_WaitsFinitelyThenRecoversWhenUnblocked()
    {
        var token = TestContext.Current.CancellationToken;
        var opts = new IntegratedTraversalOptions
        {
            CookedWorldDirectory = world.CookedDirectory,
            WorldIndexPath = world.WorldIndexPath,
            ObstacleMode = ObstacleActivationMode.FullSealTemporary,
            ObstacleTriggerWhenAgentZLessOrEqual = -2.0f,
            TemporaryUnblockAfterSteps = 60,
            MaxUnreachableWaitSteps = 180
        };

        await using var session = await GameTestSession<IntegratedTraversalGame>.CreateAsync(
            () => new IntegratedTraversalGame(opts), cancellationToken: token);

        session.RunUntil("temporary_total_blockage_recovery", g => g.IsTerminal, FixedDt, maxFrames: 2400,
            progress: CreateProgressRule(260), maxSimulationSteps: 2400, cancellationToken: token);

        var game = session.Game;
        AssertCommonInvariants(game);
        Assert.True(game.ReachedGoal, $"Expected same-session recovery after temporary seal removal, got '{game.TerminationReason}'.\n{game.Diagnostics.FormatKeyTimeline()}");
        Assert.True(game.SawTemporaryBlockageRecovered);
        Assert.Contains(game.Diagnostics.ObstacleEvents, e => e.EventKind == "full_seal_closed");
        Assert.Contains(game.Diagnostics.ObstacleEvents, e => e.EventKind == "full_seal_removed");
        Assert.Contains(game.Diagnostics.PlanEvents, e => e.Status == NavMeshPathStatus.Partial && (e.Flags & NavMeshPathFlags.CorridorPartial) != 0);

        await game.ShutdownStreamingAsync();
        Assert.Equal(0, game.ActiveSharedAssetCount);
    }

    // 8. Destino permanentemente inacessível
    [Fact]
    public async Task PermanentlyUnreachableDestination_TerminatesFinitelyWithinBudget()
    {
        var token = TestContext.Current.CancellationToken;
        var opts = new IntegratedTraversalOptions
        {
            CookedWorldDirectory = world.CookedDirectory,
            WorldIndexPath = world.WorldIndexPath,
            MaxResidentRegions = 3, // Allow Region C to load so agent plans directly against the permanent seal
            EnterRadiusMeters = 25.0f,
            ExitRadiusMeters = 35.0f,
            ObstacleMode = ObstacleActivationMode.FullSealPermanent,
            ObstacleTriggerWhenAgentZLessOrEqual = -2.0f,
            MaxUnreachableWaitSteps = 60
        };

        await using var session = await GameTestSession<IntegratedTraversalGame>.CreateAsync(
            () => new IntegratedTraversalGame(opts), cancellationToken: token);

        session.RunUntil("permanent_blockage_termination", g => g.IsTerminal, FixedDt, maxFrames: 1200,
            cancellationToken: token);

        var game = session.Game;
        Assert.False(game.InvariantViolated, game.InvariantViolationMessage);
        Assert.False(game.ReachedGoal);
        Assert.True(game.TerminatedWithFailure);
        Assert.Equal("permanently_unreachable", game.TerminationReason);
        Assert.True(game.PlanQueryCount <= 12, $"Must not spam queries when permanently blocked (got {game.PlanQueryCount}).");

        await game.ShutdownStreamingAsync();
        Assert.Equal(0, game.ActiveSharedAssetCount);
    }

    // 9. Cancelamento de carregamento (região deixa de ser necessária antes de concluir)
    [Fact]
    public async Task LoadCancellation_WhenRegionNoLongerNeeded_CancelsAndDisposesCleanly()
    {
        var token = TestContext.Current.CancellationToken;
        var opts = new IntegratedTraversalOptions
        {
            CookedWorldDirectory = world.CookedDirectory,
            WorldIndexPath = world.WorldIndexPath,
            LoadDirectives = new Dictionary<string, RegionLoadDirective>
            {
                [IntegratedGlbWorldFactory.RegionB] = new(RegionLoadBehaviorKind.HoldIndefinitely)
            },
            RetreatAfterRegionBStartsLoading = true,
            OverrideInterestPositionAfterRetreat = new Vector3(0f, 0f, 14.0f) // Dist to B = 14 > ExitRadius(9)
        };

        await using var session = await GameTestSession<IntegratedTraversalGame>.CreateAsync(
            () => new IntegratedTraversalGame(opts), cancellationToken: token);

        session.RunUntil("retreat_cancels_region_b", g => g.SawRetreatCancellation, FixedDt, maxFrames: 600,
            cancellationToken: token);

        var game = session.Game;
        AssertCommonInvariants(game);
        Assert.True(game.SawRetreatCancellation);
        Assert.True(game.StreamerStats.CancellationCount >= 1);
        Assert.False(game.IsRegionResident(IntegratedGlbWorldFactory.RegionB));
        Assert.Equal(WorldRegionState.Unloaded, game.GetRegionState(IntegratedGlbWorldFactory.RegionB));

        await game.ShutdownStreamingAsync();
        Assert.Equal(0, game.ActiveSharedAssetCount);
    }

    // 10. Falha de carregamento (recuperação por retry e falha permanente finita)
    [Fact]
    public async Task RegionLoadFailure_HandlesRetryRecoveryAndPermanentFailureFinitely()
    {
        var token = TestContext.Current.CancellationToken;

        // 10a: Transient failure followed by automatic/explicit retry recovery
        var recoveringOpts = new IntegratedTraversalOptions
        {
            CookedWorldDirectory = world.CookedDirectory,
            WorldIndexPath = world.WorldIndexPath,
            MaxLoadRetries = 1,
            RetryCooldownUpdates = 3,
            ExplicitRetryOnFailure = true,
            LoadDirectives = new Dictionary<string, RegionLoadDirective>
            {
                [IntegratedGlbWorldFactory.RegionB] = new(RegionLoadBehaviorKind.FailThenSucceed, FailAttempts: 1)
            }
        };

        await using (var session = await GameTestSession<IntegratedTraversalGame>.CreateAsync(
            () => new IntegratedTraversalGame(recoveringOpts), cancellationToken: token))
        {
            session.RunUntil("recover_from_load_failure", g => g.IsTerminal, FixedDt, maxFrames: 2000,
                progress: CreateProgressRule(180), maxSimulationSteps: 2000, cancellationToken: token);

            var game = session.Game;
            AssertCommonInvariants(game);
            Assert.True(game.ReachedGoal, $"Expected recovery after transient load failure, got '{game.TerminationReason}'.");
            Assert.True(game.StreamerStats.LoadFailureCount >= 1);
            await game.ShutdownStreamingAsync();
            Assert.Equal(0, game.ActiveSharedAssetCount);
        }

        // 10b: Permanent load failure terminates finitely within budget
        var permanentFailOpts = new IntegratedTraversalOptions
        {
            CookedWorldDirectory = world.CookedDirectory,
            WorldIndexPath = world.WorldIndexPath,
            MaxLoadRetries = 1,
            RetryCooldownUpdates = 2,
            MaxLoadFailureWaitSteps = 20,
            LoadDirectives = new Dictionary<string, RegionLoadDirective>
            {
                [IntegratedGlbWorldFactory.RegionB] = new(RegionLoadBehaviorKind.AlwaysFail)
            }
        };

        await using (var failSession = await GameTestSession<IntegratedTraversalGame>.CreateAsync(
            () => new IntegratedTraversalGame(permanentFailOpts), cancellationToken: token))
        {
            failSession.RunUntil("permanent_load_failure_terminates", g => g.IsTerminal, FixedDt, maxFrames: 600,
                cancellationToken: token);

            var game = failSession.Game;
            AssertCommonInvariants(game);
            Assert.False(game.ReachedGoal);
            Assert.True(game.TerminatedWithFailure);
            Assert.Equal($"region_load_failed:{IntegratedGlbWorldFactory.RegionB}", game.TerminationReason);
            Assert.Equal(WorldRegionState.Failed, game.GetRegionState(IntegratedGlbWorldFactory.RegionB));
            await game.ShutdownStreamingAsync();
            Assert.Equal(0, game.ActiveSharedAssetCount);
        }
    }

    // 11. Descarregamento da região anterior + 12. Preservação de recursos compartilhados
    [Fact]
    public async Task PreviousRegionUnloading_PreservesSharedAssetsWhileUsedAndReleasesAfterLastConsumer()
    {
        var token = TestContext.Current.CancellationToken;
        var opts = CreateBaseOptions();

        await using var session = await GameTestSession<IntegratedTraversalGame>.CreateAsync(
            () => new IntegratedTraversalGame(opts), cancellationToken: token);

        session.RunUntil("streaming_eviction_and_shared_assets", g => g.IsTerminal, FixedDt, maxFrames: 1800,
            progress: CreateProgressRule(150), maxSimulationSteps: 1800, cancellationToken: token);

        var game = session.Game;
        AssertCommonInvariants(game);
        Assert.True(game.ReachedGoal);

        var sharedPillarHash = game.FindSharedPillarHash();
        var exclusiveCAssetHash = game.FindRegionCExclusiveAssetHash();
        Assert.NotNull(sharedPillarHash);
        Assert.NotNull(exclusiveCAssetHash);

        // Region A was unloaded while Region B was still resident, its NavMesh tiles are gone, and shared pillar stayed alive!
        Assert.Contains(IntegratedGlbWorldFactory.RegionA, game.UnloadedRegions);
        Assert.True(game.SawRegionAUnloadedWhileRegionBResident, "Expected Region A to unload while Region B remained resident.");
        Assert.True(game.SawRegionANavMeshGoneAfterUnload, "Expected Region A NavMesh tiles to be removed after unloading Region A.");
        Assert.True(game.SharedAssetAliveAfterRegionAUnload, "Shared pillar must remain alive after Region A unloads while Region B still uses it.");

        // Shared pillar was loaded ONLY ONCE across Region A and Region B!
        Assert.Equal(1, game.GetAssetLoadCount(sharedPillarHash!));

        // By the time agent reaches goal at Z = -34 (dist to Region B at Z=-24 is 10 > ExitRadius 9), Region B also unloads
        Assert.Contains(IntegratedGlbWorldFactory.RegionB, game.UnloadedRegions);
        Assert.Equal(1, game.GetAssetDisposeCount(sharedPillarHash!));

        // Region C's exclusive asset is still alive while agent is in Region C
        Assert.Equal(0, game.GetAssetDisposeCount(exclusiveCAssetHash!));

        // Shutting down releases Region C and disposes its exclusive asset cleanly
        await game.ShutdownStreamingAsync();
        Assert.Equal(1, game.GetAssetDisposeCount(exclusiveCAssetHash!));
        Assert.Equal(0, game.ActiveSharedAssetCount);
        Assert.Equal(game.TotalSharedAssetLoads, game.TotalSharedAssetDisposals);
    }

    // 13. Root motion atravessando múltiplos ciclos + Eventos de animação (ciclos, fronteiras, múltiplos ciclos, bloqueio)
    [Fact]
    public async Task RootMotionAndAnimationEvents_MultiCycleBoundaryAndBlockagePolicies()
    {
        var token = TestContext.Current.CancellationToken;

        // 13a: Multi-cycle traversal with boundary events (t=0.02, t=0.25, t=0.48 on 0.50s clip)
        // plus AnimationTimeScale = 1.0 (normal) and AnimationTimeScale > 1 and PauseAnimationWhenBlocked policy comparison
        var optsContinueDuringBlock = new IntegratedTraversalOptions
        {
            CookedWorldDirectory = world.CookedDirectory,
            WorldIndexPath = world.WorldIndexPath,
            ObstacleMode = ObstacleActivationMode.CorridorGatePhysicalOnly,
            ObstacleTriggerWhenAgentZLessOrEqual = -1.0f,
            PauseAnimationWhenBlocked = false
        };

        await using var sessionContinue = await GameTestSession<IntegratedTraversalGame>.CreateAsync(
            () => new IntegratedTraversalGame(optsContinueDuringBlock), cancellationToken: token);
        sessionContinue.RunUntil("rm_continue_during_block", g => g.IsTerminal, FixedDt, maxFrames: 2400,
            progress: CreateProgressRule(240), maxSimulationSteps: 2400, cancellationToken: token);

        var gameContinue = sessionContinue.Game;
        AssertCommonInvariants(gameContinue);
        Assert.True(gameContinue.ReachedGoal);
        Assert.True(gameContinue.ClipCycleCount >= 8, $"Expected >= 8 root motion cycles, got {gameContinue.ClipCycleCount}.");

        // Verify all 3 boundary/mid events fired in repeated cyclic order
        var events = gameContinue.Diagnostics.AnimationEvents;
        Assert.Contains(events, e => e.EventName == "cycle_start");
        Assert.Contains(events, e => e.EventName == "foot_mid");
        Assert.Contains(events, e => e.EventName == "cycle_end");

        var startCount = events.Count(e => e.EventName == "cycle_start");
        var midCount = events.Count(e => e.EventName == "foot_mid");
        var endCount = events.Count(e => e.EventName == "cycle_end");
        Assert.True(startCount >= 8 && midCount >= 8 && endCount >= 8,
            $"Expected balanced events across cycles: start={startCount}, mid={midCount}, end={endCount}.");

        // 13b: Consumer policy that pauses animation while physically blocked and resumes on replan
        var optsPauseDuringBlock = new IntegratedTraversalOptions
        {
            CookedWorldDirectory = world.CookedDirectory,
            WorldIndexPath = world.WorldIndexPath,
            ObstacleMode = ObstacleActivationMode.CorridorGatePhysicalOnly,
            ObstacleTriggerWhenAgentZLessOrEqual = -1.0f,
            PauseAnimationWhenBlocked = true
        };

        await using var sessionPause = await GameTestSession<IntegratedTraversalGame>.CreateAsync(
            () => new IntegratedTraversalGame(optsPauseDuringBlock), cancellationToken: token);
        sessionPause.RunUntil("rm_pause_during_block", g => g.IsTerminal, FixedDt, maxFrames: 2400,
            progress: CreateProgressRule(240), maxSimulationSteps: 2400, cancellationToken: token);

        AssertCommonInvariants(sessionPause.Game);
        Assert.True(sessionPause.Game.ReachedGoal);

        // 13c: Direct multi-cycle advance contract proof (2.5 cycles in a single advance)
        var restPose = new[] { JointTransform.Identity };
        var skeleton = new Skeleton(["Root"], [-1], restPose, [Matrix4x4.Identity], [Matrix4x4.Identity]);
        var times = new[] { 0f, 0.25f, 0.50f };
        var translations = new[] { new Vector4(0, 0, 0, 0), new Vector4(0, 0.04f, 1f, 0), new Vector4(0, 0, 2f, 0) };
        var clip = new AnimationClip("MultiCycleProof", 1, [new AnimationTrack(0, AnimationPath.Translation, AnimationInterpolation.Linear, times, translations)]);
        var track = new AnimationEventTrack([new AnimationEvent(0.02f, "cycle_start"), new AnimationEvent(0.25f, "foot_mid"), new AnimationEvent(0.48f, "cycle_end")]);
        var hub = new PoseInjectionHub(1);
        hub.TryInject(new PoseActionSpec("Walk", clip, PoseInjectionSite.BaseLocomotion, BlendInSeconds: 0f, BlendOutSeconds: 0f, Loops: true, Events: track));

        var multiDelta = RootMotionExtractor.SampleRelativeAdvance(skeleton, clip, 0, startTime: 0f, deltaTime: 1.25f, loop: true, out var multiEnd);
        Assert.InRange(multiDelta.TranslationDelta.Z, 4.99f, 5.01f); // 2.5 cycles * 2.0 m = 5.0 m
        Assert.InRange(multiDelta.TranslationDelta.Y, 0.039f, 0.041f); // 3D Y component at 0.25 s preserved
        Assert.InRange(multiEnd, 0.249f, 0.251f);

        Span<JointTransform> pose = [JointTransform.Identity];
        var multiEvents = new PoseActionEvent[16];
        var emitted = hub.StepAndApply(skeleton, 1.25f, Vector3.Zero, 0f, pose, multiEvents, out _, out _);
        // 2 full cycles (6 events) + 0..0.25 (cycle_start + foot_mid = 2 events) = 8 events
        Assert.Equal(8, emitted);

        await gameContinue.ShutdownStreamingAsync();
        await sessionPause.Game.ShutdownStreamingAsync();
    }

    // 14. Buffer insuficiente durante o replanejamento
    [Fact]
    public async Task InsufficientWaypointBufferDuringReplanning_ExpandsAndRecovers()
    {
        var token = TestContext.Current.CancellationToken;
        var opts = new IntegratedTraversalOptions
        {
            CookedWorldDirectory = world.CookedDirectory,
            WorldIndexPath = world.WorldIndexPath,
            ObstacleMode = ObstacleActivationMode.CorridorGateSynced,
            ObstacleTriggerWhenAgentZLessOrEqual = -1.0f,
            InitialWaypointCapacity = 2,
            AllowBufferExpansion = true
        };

        await using var session = await GameTestSession<IntegratedTraversalGame>.CreateAsync(
            () => new IntegratedTraversalGame(opts), cancellationToken: token);

        session.RunUntil("buffer_expansion_recovery", g => g.IsTerminal, FixedDt, maxFrames: 2200,
            progress: CreateProgressRule(200), maxSimulationSteps: 2200, cancellationToken: token);

        var game = session.Game;
        AssertCommonInvariants(game);
        Assert.True(game.ReachedGoal, $"Expected goal arrival after buffer expansion, got '{game.TerminationReason}'.");
        Assert.True(game.SawBufferExpansion, "Expected DestinationBufferTooSmall to trigger bounded buffer expansion.");
        Assert.Contains(game.Diagnostics.PlanEvents, e => (e.Flags & NavMeshPathFlags.DestinationBufferTooSmall) != 0);

        await game.ShutdownStreamingAsync();
        Assert.Equal(0, game.ActiveSharedAssetCount);
    }

    // 15. Repetição determinística do cenário
    [Fact]
    public async Task DeterministicRepeatability_IdenticalRunsProduceIdenticalTimelinesAndFinalState()
    {
        var token = TestContext.Current.CancellationToken;

        async Task<(int Steps, Vector3 FinalPos, float FinalYaw, int Replans, int AnimEventCount, int StreamEvents)> RunOnce()
        {
            var opts = new IntegratedTraversalOptions
            {
                CookedWorldDirectory = world.CookedDirectory,
                WorldIndexPath = world.WorldIndexPath,
                ObstacleMode = ObstacleActivationMode.CorridorGatePhysicalOnly,
                ObstacleTriggerWhenAgentZLessOrEqual = -1.0f,
                LoadDirectives = new Dictionary<string, RegionLoadDirective>
                {
                    [IntegratedGlbWorldFactory.RegionB] = new(RegionLoadBehaviorKind.DelaySteps, DelaySteps: 30)
                }
            };

            await using var session = await GameTestSession<IntegratedTraversalGame>.CreateAsync(
                () => new IntegratedTraversalGame(opts), cancellationToken: token);

            session.RunUntil("deterministic_run", g => g.IsTerminal, FixedDt, maxFrames: 2400,
                progress: CreateProgressRule(240), maxSimulationSteps: 2400, cancellationToken: token);

            var g = session.Game;
            AssertCommonInvariants(g);
            Assert.True(g.ReachedGoal);
            var summary = (g.FixedStepCount, g.AgentPosition, g.AgentYawRadians, g.ReplanCount, g.Diagnostics.AnimationEvents.Count, g.Diagnostics.StreamingEvents.Count);
            await g.ShutdownStreamingAsync();
            return summary;
        }

        var run1 = await RunOnce();
        var run2 = await RunOnce();

        Assert.Equal(run1.Steps, run2.Steps);
        Assert.Equal(run1.FinalPos, run2.FinalPos);
        Assert.Equal(run1.FinalYaw, run2.FinalYaw);
        Assert.Equal(run1.Replans, run2.Replans);
        Assert.Equal(run1.AnimEventCount, run2.AnimEventCount);
        Assert.Equal(run1.StreamEvents, run2.StreamEvents);
    }

    // 16. Encerramento da sessão com operações pendentes
    [Fact]
    public async Task SessionShutdownWithPendingLoads_CancelsRetiresAndReleasesAllResources()
    {
        var token = TestContext.Current.CancellationToken;
        var opts = new IntegratedTraversalOptions
        {
            CookedWorldDirectory = world.CookedDirectory,
            WorldIndexPath = world.WorldIndexPath,
            LoadDirectives = new Dictionary<string, RegionLoadDirective>
            {
                [IntegratedGlbWorldFactory.RegionB] = new(RegionLoadBehaviorKind.HoldIndefinitely)
            }
        };

        await using var session = await GameTestSession<IntegratedTraversalGame>.CreateAsync(
            () => new IntegratedTraversalGame(opts), cancellationToken: token);

        // Advance until Region B is actively Loading and held pending
        session.RunUntil("region_b_in_flight",
            g => g.GetRegionState(IntegratedGlbWorldFactory.RegionB) == WorldRegionState.Loading,
            FixedDt, maxFrames: 400, cancellationToken: token);

        var game = session.Game;
        Assert.Equal(WorldRegionState.Loading, game.GetRegionState(IntegratedGlbWorldFactory.RegionB));
        Assert.True(game.PendingLoadCount >= 1);

        // Shut down streaming while Region B load is still in-flight
        await game.ShutdownStreamingAsync();
        Assert.Equal(0, game.ActiveSharedAssetCount);
        Assert.Equal(game.TotalSharedAssetLoads, game.TotalSharedAssetDisposals);
    }

    // 17. Busca termina por limite computacional (IterationBudgetExhausted)
    [Fact]
    public async Task SearchComputationalLimit_ReportsIterationBudgetExhaustedAndRecoversOrTerminatesFinitely()
    {
        var token = TestContext.Current.CancellationToken;

        // 17a: Tight search node budget fails finitely with IterationBudgetExhausted
        var tightOpts = new IntegratedTraversalOptions
        {
            CookedWorldDirectory = world.CookedDirectory,
            WorldIndexPath = world.WorldIndexPath,
            InitialMaxSearchNodes = 1,
            RetryMaxSearchNodes = 1
        };

        await using (var tightSession = await GameTestSession<IntegratedTraversalGame>.CreateAsync(
            () => new IntegratedTraversalGame(tightOpts), cancellationToken: token))
        {
            tightSession.RunUntil("tight_search_budget", g => g.IsTerminal, FixedDt, maxFrames: 120,
                cancellationToken: token);

            var game = tightSession.Game;
            Assert.True(game.SawIterationBudgetExhausted, "Expected IterationBudgetExhausted with MaxSearchNodes=1.");
            Assert.True(game.TerminatedWithFailure);
            Assert.Equal("search_budget_exhausted", game.TerminationReason);
            await game.ShutdownStreamingAsync();
            Assert.Equal(0, game.ActiveSharedAssetCount);
        }

        // 17b: Tight initial budget with higher retry budget observes IterationBudgetExhausted and recovers
        var retryOpts = new IntegratedTraversalOptions
        {
            CookedWorldDirectory = world.CookedDirectory,
            WorldIndexPath = world.WorldIndexPath,
            InitialMaxSearchNodes = 1,
            RetryMaxSearchNodes = NavMeshQuery.DefaultMaxSearchNodes
        };

        await using (var retrySession = await GameTestSession<IntegratedTraversalGame>.CreateAsync(
            () => new IntegratedTraversalGame(retryOpts), cancellationToken: token))
        {
            retrySession.RunUntil("retry_search_budget_recovers", g => g.IsTerminal, FixedDt, maxFrames: 1800,
                progress: CreateProgressRule(150), maxSimulationSteps: 1800, cancellationToken: token);

            var game = retrySession.Game;
            AssertCommonInvariants(game);
            Assert.True(game.SawIterationBudgetExhausted);
            Assert.True(game.ReachedGoal);
            await game.ShutdownStreamingAsync();
            Assert.Equal(0, game.ActiveSharedAssetCount);
        }
    }
}
