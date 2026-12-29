using Smoke.Diagnostics;
using Smoke.Hosting;
using Smoke.Inspection;
using Smoke.Mathematics;
using Smoke.Physics;
using Smoke.Testing;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class AgentLoopAutomationTests
{
    private const double FixedDt = 1.0 / 60.0;
    private const int DefaultSeed = 1337;

    /// <summary>
    /// Minimal 3D corridor scenario with real physics (CharacterController + PhysicsWorld) and semantic entities.
    /// Keeps navigation/goal policy in the scenario while exercising GameTestSession, SceneInspector,
    /// SpatialValidation and PerformanceRegionRecorder.
    /// </summary>
    private sealed class CorridorObjectiveGame : Game
    {
        private readonly int _seed;
        private readonly bool _placeBarrier;
        private readonly bool _includeBeacon;
        private readonly PerformanceRegionRecorder? _recorder;

        private PhysicsWorld? _physics;
        private CharacterController? _character;
        private Entity _floor;
        private Entity _agent;
        private Entity _beacon;
        private Entity _barrier;

        public CorridorObjectiveGame(
            int seed = DefaultSeed,
            bool placeBarrier = false,
            bool includeBeacon = true,
            PerformanceRegionRecorder? recorder = null)
        {
            _seed = seed;
            _placeBarrier = placeBarrier;
            _includeBeacon = includeBeacon;
            _recorder = recorder;
        }

        public GameScene World => Scene;
        public Entity FloorEntity => _floor;
        public Entity AgentEntity => _agent;
        public Entity BeaconEntity => _beacon;
        public Entity BarrierEntity => _barrier;
        public bool HasBarrier => _placeBarrier;
        public bool HasBeacon => _includeBeacon;
        public Vector3 AgentFeetPosition => _character?.State.Position ?? Vector3.Zero;
        public Vector3 BeaconPosition { get; private set; }
        public float SpeedMetersPerSecond { get; init; } = 6f;
        public float GoalRadius { get; init; } = 1.25f;
        public int FixedUpdateCount { get; private set; }
        public float ProgressFraction => HasBeacon
            ? MathF.Max(0f, 1f - (float)(DistanceToBeacon / Math.Max(0.001, InitialDistanceToBeacon)))
            : float.NaN;

        public double InitialDistanceToBeacon { get; private set; }
        public double DistanceToBeacon => _includeBeacon
            ? Vector3.Distance(AgentFeetPosition with { Y = 0f }, BeaconPosition with { Y = 0f })
            : double.NaN;

        public bool ReachedBeacon => _includeBeacon && DistanceToBeacon <= GoalRadius;

        protected override void Load()
        {
            var rng = new Random(_seed);
            // Small deterministic lateral offset derived from seed to verify repeatability.
            var lateralOffset = (float)(rng.NextDouble() - 0.5) * 0.4f;
            BeaconPosition = new Vector3(lateralOffset, 0f, -12f);

            _physics = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
            _physics.AddStaticBox(new Vector3(30f, 1f, 40f), new Vector3(0f, -0.5f, -10f));

            _floor = Scene.Add(Primitives.Box(new Vector3(30f, 1f, 40f)), new Vector3(0f, -0.5f, -10f), new Vector3(0.12f, 0.14f, 0.18f));
            _agent = Scene.Add(Primitives.Box(new Vector3(0.8f, 1.8f, 0.8f)), new Vector3(0f, 0.9f, 0f), new Vector3(0.05f, 0.80f, 0.95f));

            if (_includeBeacon)
                _beacon = Scene.Add(Primitives.Box(new Vector3(1.0f, 2.0f, 1.0f)), BeaconPosition + new Vector3(0f, 1.0f, 0f), new Vector3(1.0f, 0.68f, 0.08f));

            if (_placeBarrier)
            {
                var barrierCenter = new Vector3(0f, 1.5f, -5.5f);
                var barrierSize = new Vector3(12f, 3.0f, 1.0f);
                _physics.AddStaticBox(barrierSize, barrierCenter);
                _barrier = Scene.Add(Primitives.Box(barrierSize), barrierCenter, new Vector3(0.88f, 0.16f, 0.14f));
            }

            _character = new CharacterController(_physics, new CharacterControllerSettings
            {
                Radius = 0.4f,
                Height = 1.8f,
                MaxStepHeight = 0.35f,
                MaxSlopeDegrees = 45f
            }, Vector3.Zero);

            InitialDistanceToBeacon = DistanceToBeacon;
            Camera.Follow(_agent);
        }

        protected override void Update(float deltaTime)
        {
            FixedUpdateCount++;
            if (_physics is null || _character is null)
                return;

            var charToken = _recorder is not null ? _recorder.BeginRegion(0) : default;
            var horizontal = new Vector2(Movement.X, Movement.Z);
            if (horizontal.LengthSquared() > 1e-6f)
                horizontal = Vector2.Normalize(horizontal) * SpeedMetersPerSecond;
            _character.Step(new CharacterInput(horizontal, false), deltaTime);
            if (_recorder is not null)
                _recorder.EndRegion(in charToken);

            var stepToken = _recorder is not null ? _recorder.BeginRegion(1) : default;
            _physics.Step(deltaTime);
            if (_recorder is not null)
                _recorder.EndRegion(in stepToken);

            _agent.Position = _character.State.Position + new Vector3(0f, 0.9f, 0f);
        }

        protected override void Unload()
        {
            _character?.Dispose();
            _character = null;
            _physics?.Dispose();
            _physics = null;
        }

        public EntityBinding[] GetBindings()
        {
            var list = new List<EntityBinding>
            {
                new("floor", _floor),
                new("agent", _agent)
            };
            if (_includeBeacon)
                list.Add(new("beacon", _beacon));
            if (_placeBarrier)
                list.Add(new("barrier", _barrier));
            return [.. list];
        }
    }

    [Fact]
    public async Task EndToEndAutonomousCycleCoversCreateExecuteObserveDiagnoseFixVerifyAndMeasure()
    {
        var ct = TestContext.Current.CancellationToken;
        var runDir = CreateTempRunDirectory();
        try
        {
            const string scenario = "corridor-objective";
            Vector3 firstSuccessPosition;
            ulong firstSuccessStep;

            // 1. Create -> Execute -> Observe -> Verify (clean corridor)
            await using (var session = await GameTestSession<CorridorObjectiveGame>.CreateAsync(
                () => new CorridorObjectiveGame(seed: DefaultSeed, placeBarrier: false),
                new GameTestSessionOptions { FixedStepSeconds = FixedDt },
                ct))
            {
                session.SetMovement(-Vector3.UnitZ);
                var progress = new SimulationProgressRule<CorridorObjectiveGame>(
                    Selector: g => g.DistanceToBeacon,
                    Direction: SimulationProgressDirection.Decreasing,
                    MinDelta: 0.05,
                    MaxStallSteps: 20,
                    MetricName: "distance_to_beacon",
                    EntityId: "agent");

                var advance = session.RunUntil(
                    "reach-beacon",
                    g => g.ReachedBeacon,
                    frameDeltaSeconds: FixedDt,
                    maxFrames: 300,
                    progress: progress,
                    maxSimulationSteps: 300,
                    cancellationToken: ct);

                Assert.Equal(SimulationReportStatus.Passed, session.Status);
                Assert.True(advance.FixedStepsExecuted > 0 && advance.FixedStepsExecuted < 300);
                firstSuccessPosition = session.Read(g => g.AgentFeetPosition);
                firstSuccessStep = session.SimulationStep;

                var simPath = await session.ExportReportAsync(runDir, scenario, "clean-run", ct);
                var snapshot = SceneInspector.Capture(session.Game.World, new SceneInspectionRequest
                {
                    Scenario = scenario,
                    Checkpoint = "clean-run",
                    FrameIndex = (long)session.FrameIndex,
                    SimulationStep = (long)session.SimulationStep,
                    Bindings = session.Game.GetBindings()
                });
                Assert.Equal(InspectionStatus.Passed, snapshot.Status);
                var inspPath = SceneInspectionJsonWriter.WriteToRunDirectory(snapshot, runDir);

                var spatial = new SpatialValidation(snapshot);
                spatial.Ground("agent", firstSuccessPosition, height: 0f, gapLimit: 0.05f, burialLimit: 0.05f);
                Assert.True(spatial.Passed);
                var spatialPath = spatial.WriteToRunDirectory(runDir);

                // Verify correlation across simulation, inspection, and spatial artifacts.
                AssertReportEnvelope(simPath, "simulation", scenario, "clean-run", session.FrameIndex, session.SimulationStep, "passed");
                AssertReportEnvelope(inspPath, "inspection", scenario, "clean-run", session.FrameIndex, session.SimulationStep, "passed");
                AssertReportEnvelope(spatialPath, "spatial", scenario, "clean-run", session.FrameIndex, session.SimulationStep, "passed");
            }

            // 2. Determinism check in an independent session with the same seed and parameters.
            await using (var repeatSession = await GameTestSession<CorridorObjectiveGame>.CreateAsync(
                () => new CorridorObjectiveGame(seed: DefaultSeed, placeBarrier: false),
                new GameTestSessionOptions { FixedStepSeconds = FixedDt },
                ct))
            {
                repeatSession.SetMovement(-Vector3.UnitZ);
                var progress = new SimulationProgressRule<CorridorObjectiveGame>(
                    Selector: g => g.DistanceToBeacon,
                    Direction: SimulationProgressDirection.Decreasing,
                    MinDelta: 0.05,
                    MaxStallSteps: 20,
                    MetricName: "distance_to_beacon",
                    EntityId: "agent");

                repeatSession.RunUntil("reach-beacon", g => g.ReachedBeacon, FixedDt, maxFrames: 300, progress: progress, cancellationToken: ct);
                Assert.Equal(firstSuccessStep, repeatSession.SimulationStep);
                Assert.True(Vector3.Distance(firstSuccessPosition, repeatSession.Read(g => g.AgentFeetPosition)) <= 1e-5f);
            }

            // 3. Controlled failure: obstacle blocks path -> agent detects NoProgress early (far before 300 steps).
            await using (var blockedSession = await GameTestSession<CorridorObjectiveGame>.CreateAsync(
                () => new CorridorObjectiveGame(seed: DefaultSeed, placeBarrier: true),
                new GameTestSessionOptions { FixedStepSeconds = FixedDt },
                ct))
            {
                blockedSession.SetMovement(-Vector3.UnitZ);
                var progress = new SimulationProgressRule<CorridorObjectiveGame>(
                    Selector: g => g.DistanceToBeacon,
                    Direction: SimulationProgressDirection.Decreasing,
                    MinDelta: 0.05,
                    MaxStallSteps: 20,
                    MetricName: "distance_to_beacon",
                    EntityId: "agent");

                var ex = Assert.Throws<SimulationExpectationException>(() =>
                    blockedSession.RunUntil(
                        "reach-beacon",
                        g => g.ReachedBeacon,
                        frameDeltaSeconds: FixedDt,
                        maxFrames: 300,
                        progress: progress,
                        maxSimulationSteps: 300,
                        cancellationToken: ct));

                Assert.Equal(SimulationWaitFailureKind.NoProgress, ex.FailureKind);
                Assert.Equal("wait_no_progress", ex.Issue.Code);
                Assert.Equal("agent", ex.Issue.EntityId);
                Assert.True(ex.SimulationStep < 150UL, $"Expected early stall detection well before budget, got tick {ex.SimulationStep}.");
                Assert.Equal(SimulationReportStatus.Failed, blockedSession.Status);
                Assert.NotNull(blockedSession.FirstDivergence);
                Assert.Equal("wait_no_progress", blockedSession.FirstDivergence!.Code);

                var simPath = await blockedSession.ExportReportAsync(runDir, scenario, "blocked-by-barrier", ct);
                using var simDoc = JsonDocument.Parse(await File.ReadAllTextAsync(simPath, ct));
                var divergence = simDoc.RootElement.GetProperty("firstDivergence");
                Assert.Equal("wait_no_progress", divergence.GetProperty("code").GetString());
                Assert.Equal("agent", divergence.GetProperty("entityId").GetString());
                var details = divergence.GetProperty("details");
                Assert.Equal("no_progress", details.GetProperty("failureKind").GetString());
                Assert.Equal("distance_to_beacon", details.GetProperty("metric").GetString());
                Assert.Equal(20L, details.GetProperty("stalledSteps").GetInt64());
                Assert.True(details.GetProperty("bestProgress").GetDouble() < details.GetProperty("initialProgress").GetDouble());
                Assert.NotEmpty(simDoc.RootElement.GetProperty("commands").EnumerateArray());

                // Inspect scene to diagnose the blocking entity.
                var blockedSnapshot = SceneInspector.Capture(blockedSession.Game.World, new SceneInspectionRequest
                {
                    Scenario = scenario,
                    Checkpoint = "blocked-by-barrier",
                    FrameIndex = (long)blockedSession.FrameIndex,
                    SimulationStep = (long)blockedSession.SimulationStep,
                    Bindings = blockedSession.Game.GetBindings()
                });
                Assert.True(blockedSnapshot.TryGetEntity("barrier", out var barrier));
                Assert.NotNull(barrier);
                Assert.True(blockedSnapshot.TryGetEntity("agent", out var agent));
                Assert.NotNull(agent);
                Assert.True(agent!.Position!.Value.Z > barrier!.Position!.Value.Z,
                    "Agent should remain stopped in front of the barrier.");
            }

            // 4. Fix (remove barrier) and prove recovery without weakening any assertion.
            var recorder = new PerformanceRegionRecorder(["corridor.character_step", "corridor.physics_step"], maxSamplesPerRegion: 300, measureThreadAllocations: true);
            await using (var fixedSession = await GameTestSession<CorridorObjectiveGame>.CreateAsync(
                () => new CorridorObjectiveGame(seed: DefaultSeed, placeBarrier: false, recorder: recorder),
                new GameTestSessionOptions { FixedStepSeconds = FixedDt },
                ct))
            {
                fixedSession.SetMovement(-Vector3.UnitZ);
                var progress = new SimulationProgressRule<CorridorObjectiveGame>(
                    Selector: g => g.DistanceToBeacon,
                    Direction: SimulationProgressDirection.Decreasing,
                    MinDelta: 0.05,
                    MaxStallSteps: 20,
                    MetricName: "distance_to_beacon",
                    EntityId: "agent");

                var sw = Stopwatch.StartNew();
                var recovered = fixedSession.RunUntil(
                    "reach-beacon",
                    g => g.ReachedBeacon,
                    frameDeltaSeconds: FixedDt,
                    maxFrames: 300,
                    progress: progress,
                    maxSimulationSteps: 300,
                    cancellationToken: ct);
                sw.Stop();

                Assert.Equal(SimulationReportStatus.Passed, fixedSession.Status);
                Assert.Equal(firstSuccessStep, fixedSession.SimulationStep);
                Assert.True(Vector3.Distance(firstSuccessPosition, fixedSession.Read(g => g.AgentFeetPosition)) <= 1e-5f);

                // 5. Measure: verify region samples were recorded cleanly for the recovered run.
                var regions = recorder.SummarizeAll();
                Assert.Equal(2, regions.Count);
                Assert.Equal("corridor.character_step", regions[0].Name);
                Assert.Equal("corridor.physics_step", regions[1].Name);
                Assert.Equal(recovered.FixedStepsExecuted, regions[0].Distribution.Count);
                Assert.Equal(recovered.FixedStepsExecuted, regions[1].Distribution.Count);
                Assert.True(sw.Elapsed.TotalMilliseconds >= 0.0);
            }
        }
        finally
        {
            CleanupDirectory(runDir);
        }
    }

    [Fact]
    public async Task RunUntilDistinguishesTimeoutNoProgressInvalidProgressMissingTargetAndCancellation()
    {
        var ct = TestContext.Current.CancellationToken;

        // A. Timeout while still making progress (budget too short, NOT stalled).
        await using (var timeoutSession = await GameTestSession<CorridorObjectiveGame>.CreateAsync(
            () => new CorridorObjectiveGame(seed: DefaultSeed, placeBarrier: false),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct))
        {
            timeoutSession.SetMovement(-Vector3.UnitZ);
            var progress = new SimulationProgressRule<CorridorObjectiveGame>(
                Selector: g => g.DistanceToBeacon,
                Direction: SimulationProgressDirection.Decreasing,
                MinDelta: 0.05,
                MaxStallSteps: 20,
                MetricName: "distance_to_beacon",
                EntityId: "agent");

            var ex = Assert.Throws<SimulationExpectationException>(() =>
                timeoutSession.RunUntil(
                    "reach-beacon",
                    g => g.ReachedBeacon,
                    frameDeltaSeconds: FixedDt,
                    maxFrames: 25,
                    progress: progress,
                    maxSimulationSteps: 25,
                    cancellationToken: ct));

            Assert.Equal(SimulationWaitFailureKind.Timeout, ex.FailureKind);
            Assert.Equal("wait_condition_timeout", ex.Issue.Code);
            Assert.Equal("agent", ex.Issue.EntityId);
            Assert.Equal(25UL, ex.SimulationStep);
        }

        // B. Missing target: SceneInspector flags unknown target AND non-finite metric triggers InvalidProgress.
        await using (var missingTargetSession = await GameTestSession<CorridorObjectiveGame>.CreateAsync(
            () => new CorridorObjectiveGame(seed: DefaultSeed, placeBarrier: false, includeBeacon: false),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct))
        {
            var snapshot = SceneInspector.CaptureEntity(
                missingTargetSession.Game.World,
                "beacon",
                new SceneInspectionRequest
                {
                    Scenario = "missing-target",
                    Checkpoint = "pre-check",
                    Bindings = missingTargetSession.Game.GetBindings()
                });
            Assert.Equal(InspectionStatus.Failed, snapshot.Status);
            Assert.Contains(snapshot.Issues, i => i.Code == "query.unknown_id" && i.EntityId == "beacon");

            var progress = new SimulationProgressRule<CorridorObjectiveGame>(
                Selector: g => g.DistanceToBeacon,
                Direction: SimulationProgressDirection.Decreasing,
                MinDelta: 0.05,
                MaxStallSteps: 10,
                MetricName: "distance_to_beacon",
                EntityId: "beacon");

            var ex = Assert.Throws<SimulationExpectationException>(() =>
                missingTargetSession.RunUntil(
                    "reach-missing-beacon",
                    g => g.ReachedBeacon,
                    frameDeltaSeconds: FixedDt,
                    maxFrames: 60,
                    progress: progress,
                    cancellationToken: ct));

            Assert.Equal(SimulationWaitFailureKind.InvalidProgress, ex.FailureKind);
            Assert.Equal("wait_invalid_progress", ex.Issue.Code);
            Assert.Equal("beacon", ex.Issue.EntityId);
            Assert.Equal(0UL, ex.SimulationStep);
        }

        // C. Cancellation propagates cleanly without recording timeout or no-progress issues.
        await using (var cancelSession = await GameTestSession<CorridorObjectiveGame>.CreateAsync(
            () => new CorridorObjectiveGame(seed: DefaultSeed, placeBarrier: false),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct))
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var progress = new SimulationProgressRule<CorridorObjectiveGame>(
                Selector: g => g.DistanceToBeacon,
                Direction: SimulationProgressDirection.Decreasing,
                MinDelta: 0.05,
                MaxStallSteps: 10,
                EntityId: "agent");

            Assert.Throws<OperationCanceledException>(() =>
                cancelSession.RunUntil(
                    "canceled-wait",
                    g => g.ReachedBeacon,
                    frameDeltaSeconds: FixedDt,
                    maxFrames: 60,
                    progress: progress,
                    cancellationToken: cts.Token));

            Assert.Equal(SimulationReportStatus.Passed, cancelSession.Status);
            Assert.Empty(cancelSession.Issues);
        }
    }

    [Fact]
    public async Task ProgressMonitoringHandlesMultiStepFramesIncreasingMetricAndImmediateMatch()
    {
        var ct = TestContext.Current.CancellationToken;

        // Multi-step frames (3 fixed steps per logical frame) with Increasing progress metric and maxSimulationSteps.
        await using (var multiStepSession = await GameTestSession<CorridorObjectiveGame>.CreateAsync(
            () => new CorridorObjectiveGame(seed: DefaultSeed, placeBarrier: true),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct))
        {
            multiStepSession.SetMovement(-Vector3.UnitZ);
            var increasingRule = new SimulationProgressRule<CorridorObjectiveGame>(
                Selector: g => g.ProgressFraction,
                Direction: SimulationProgressDirection.Increasing,
                MinDelta: 0.005,
                MaxStallSteps: 18,
                MetricName: "progress_fraction",
                EntityId: "agent");

            var ex = Assert.Throws<SimulationExpectationException>(() =>
                multiStepSession.RunUntil(
                    "reach-beacon-multistep",
                    g => g.ReachedBeacon,
                    frameDeltaSeconds: 3.0 * FixedDt,
                    maxFrames: 100,
                    progress: increasingRule,
                    maxSimulationSteps: 200,
                    cancellationToken: ct));

            Assert.Equal(SimulationWaitFailureKind.NoProgress, ex.FailureKind);
            Assert.Equal("wait_no_progress", ex.Issue.Code);
            // Each logical frame runs 3 fixed steps, so 18 stalled steps equals 6 logical frames of stall.
            using var reportDoc = JsonDocument.Parse(multiStepSession.BuildReport("multistep", "stalled").ToJsonString());
            var details = reportDoc.RootElement.GetProperty("firstDivergence").GetProperty("details");
            Assert.Equal(18L, details.GetProperty("stalledSteps").GetInt64());
            Assert.Equal(6L, details.GetProperty("stalledFrames").GetInt64());
            Assert.Equal("increasing", details.GetProperty("direction").GetString());
            Assert.Equal(ex.FrameIndex * 3UL, ex.SimulationStep);
        }

        // Immediate match returns zero frames/steps without invoking progress stall.
        await using (var immediateSession = await GameTestSession<CorridorObjectiveGame>.CreateAsync(
            () => new CorridorObjectiveGame(seed: DefaultSeed, placeBarrier: false),
            new GameTestSessionOptions { FixedStepSeconds = FixedDt },
            ct))
        {
            var rule = new SimulationProgressRule<CorridorObjectiveGame>(
                Selector: g => g.DistanceToBeacon,
                MaxStallSteps: 5);

            var result = immediateSession.RunUntil(
                "already-satisfied",
                g => g.AgentFeetPosition.Z <= 0.1f,
                frameDeltaSeconds: FixedDt,
                maxFrames: 10,
                progress: rule,
                cancellationToken: ct);

            Assert.Equal(0, result.FramesExecuted);
            Assert.Equal(0, result.FixedStepsExecuted);
            Assert.Equal(SimulationReportStatus.Passed, immediateSession.Status);
        }

        // Rule validation rejects missing stall limits.
        await using (var validationSession = await GameTestSession<CorridorObjectiveGame>.CreateAsync(
            () => new CorridorObjectiveGame(seed: DefaultSeed, placeBarrier: false),
            cancellationToken: ct))
        {
            var invalidRule = new SimulationProgressRule<CorridorObjectiveGame>(
                Selector: g => g.DistanceToBeacon);

            Assert.Throws<ArgumentException>(() =>
                validationSession.RunUntil("invalid-rule", g => g.ReachedBeacon, FixedDt, maxFrames: 10, progress: invalidRule, cancellationToken: ct));
        }
    }

    private static void AssertReportEnvelope(
        string path,
        string expectedKind,
        string expectedScenario,
        string expectedCheckpoint,
        ulong expectedFrameIndex,
        ulong expectedSimulationStep,
        string expectedStatus)
    {
        Assert.True(File.Exists(path), $"Expected artifact at '{path}'.");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(expectedKind, root.GetProperty("kind").GetString());
        Assert.Equal(expectedScenario, root.GetProperty("scenario").GetString());
        Assert.Equal(expectedCheckpoint, root.GetProperty("checkpoint").GetString());
        Assert.Equal(expectedFrameIndex, root.GetProperty("frameIndex").GetUInt64());
        Assert.Equal(expectedSimulationStep, root.GetProperty("simulationStep").GetUInt64());
        Assert.Equal(expectedStatus, root.GetProperty("status").GetString());
    }

    private static string CreateTempRunDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "smoke-agent-loop-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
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
