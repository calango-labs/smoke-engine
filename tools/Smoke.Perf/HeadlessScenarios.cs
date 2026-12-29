using Smoke.Core;
using Smoke.Diagnostics;
using Smoke.Hosting;
using Smoke.Physics;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;

namespace Smoke.Perf;

internal sealed record MeasureOptions(
    string ScenarioId,
    int Seed,
    int WarmupFrames,
    int MeasuredFrames,
    int Runs,
    string OutputDirectory,
    int Entities,
    int Workers,
    int Width,
    int Height,
    string QualityPreset,
    bool RequireGpu,
    bool EnableRegions,
    bool EnableAllocations,
    bool EnableVulkanValidation,
    int TimeoutSeconds);

internal static class HeadlessScenarios
{
    public const string SimEmptyControl = "sim-empty-control";
    public const string Gameplay = "gameplay-patrol";
    public const string SimWorkload = "sim-workload";
    public const string PhysicsRigid = "physics-rigid";
    public const string PhysicsVehicleOff = "physics-vehicle-off";
    public const string PhysicsVehicleOn = "physics-vehicle-on";

    public static bool IsHeadlessScenario(string id) =>
        string.Equals(id, SimEmptyControl, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, Gameplay, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, SimWorkload, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, PhysicsRigid, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, PhysicsVehicleOff, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, PhysicsVehicleOn, StringComparison.OrdinalIgnoreCase);

    public static PerformanceReport Run(MeasureOptions options, CancellationToken cancellationToken)
    {
        var scenarioId = options.ScenarioId.ToLowerInvariant();
        if (options.RequireGpu)
            throw new InvalidOperationException($"Scenario '{scenarioId}' is headless and cannot satisfy --require-gpu.");

        const double fixedDt = 1.0 / 60.0;
        var runs = new List<PerformanceRunMeasurement>(options.Runs);
        for (var runIndex = 1; runIndex <= options.Runs; runIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var run = scenarioId switch
            {
                SimEmptyControl => RunEmptyHostControl(runIndex, options, fixedDt, cancellationToken),
                SimWorkload or Gameplay => RunSimulationWorkload(runIndex, options, fixedDt, cancellationToken),
                PhysicsRigid => RunPhysicsRigid(runIndex, options, (float)fixedDt, cancellationToken),
                PhysicsVehicleOff => RunPhysicsVehicle(runIndex, options, (float)fixedDt, trackContacts: false, cancellationToken),
                PhysicsVehicleOn => RunPhysicsVehicle(runIndex, options, (float)fixedDt, trackContacts: true, cancellationToken),
                _ => throw new ArgumentException($"Unknown headless scenario '{options.ScenarioId}'.")
            };
            runs.Add(run);
        }

        var budgets = GetDefaultBudgets(scenarioId);
        var aggregate = PerformanceReportSerializer.AggregateRuns(runs, budgets);
        var instrumentation = new List<string> { "monotonic-stopwatch" };
        if (options.EnableRegions) instrumentation.Add("opt-in-region-timer");
        if (options.EnableAllocations) instrumentation.Add("thread-alloc-counter");

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["warmupFrames"] = options.WarmupFrames.ToString(CultureInfo.InvariantCulture),
            ["measuredFrames"] = options.MeasuredFrames.ToString(CultureInfo.InvariantCulture),
            ["fixedHz"] = "60"
        };
        if (scenarioId is SimWorkload or Gameplay or PhysicsRigid)
            parameters["entities"] = options.Entities.ToString(CultureInfo.InvariantCulture);
        if (scenarioId is Gameplay or PhysicsRigid or PhysicsVehicleOff or PhysicsVehicleOn)
            parameters["workers"] = options.Workers.ToString(CultureInfo.InvariantCulture);
        if (scenarioId == PhysicsVehicleOff)
            parameters["vehicleContactTracking"] = "false";
        else if (scenarioId == PhysicsVehicleOn)
            parameters["vehicleContactTracking"] = "true";

        var methodology = scenarioId.StartsWith("physics-", StringComparison.Ordinal)
            ? "headless-physics"
            : "headless-simulation";

        var env = EnvironmentProbe.Capture(
            graphicsBackend: "not-applicable",
            graphicsDevice: "not-applicable",
            graphicsDriverVersion: "not-applicable",
            resolution: "not-applicable",
            qualityPreset: "not-applicable",
            vSyncEnabled: null,
            renderScale: null,
            fixedFrequencyHz: 60.0,
            workerCount: scenarioId == Gameplay || scenarioId.StartsWith("physics-", StringComparison.Ordinal) ? options.Workers : 1,
            vulkanValidationEnabled: null,
            activeInstrumentation: instrumentation.ToArray());

        return new PerformanceReport(
            SchemaVersion: PerformanceReport.CurrentSchemaVersion,
            ScenarioId: scenarioId,
            Seed: options.Seed,
            Methodology: methodology,
            TimestampUtc: DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ScenarioParameters: parameters,
            Environment: env,
            Config: new PerformanceMeasurementConfig(
                WarmupFrames: options.WarmupFrames,
                MeasuredFrames: options.MeasuredFrames,
                Runs: options.Runs,
                FixedDeltaSeconds: fixedDt,
                GpuRequired: false,
                GpuTimingEnabled: false,
                FrameAllocationsMeasured: options.EnableAllocations,
                RegionTimingEnabled: options.EnableRegions),
            Runs: runs,
            Aggregate: aggregate,
            Budgets: budgets);
    }

    private static PerformanceBudgetPolicy GetDefaultBudgets(string scenarioId) =>
        scenarioId switch
        {
            SimEmptyControl => new PerformanceBudgetPolicy(MaxAllocatedBytes: 0, ZeroBaselineAbsoluteToleranceMs: 0.02),
            SimWorkload => new PerformanceBudgetPolicy(MaxAllocatedBytes: 0, ZeroBaselineAbsoluteToleranceMs: 0.05),
            PhysicsRigid => new PerformanceBudgetPolicy(MaxAllocatedBytes: 0, ZeroBaselineAbsoluteToleranceMs: 0.05),
            PhysicsVehicleOff => new PerformanceBudgetPolicy(MaxAllocatedBytes: 0, ZeroBaselineAbsoluteToleranceMs: 0.05),
            PhysicsVehicleOn => new PerformanceBudgetPolicy(MaxAllocatedBytes: 0, ZeroBaselineAbsoluteToleranceMs: 0.05),
            _ => new PerformanceBudgetPolicy()
        };

    private static PerformanceRunMeasurement RunEmptyHostControl(
        int runIndex,
        MeasureOptions options,
        double fixedDt,
        CancellationToken cancellationToken)
    {
        var initStart = Stopwatch.GetTimestamp();
        using var host = new GameHostBuilder().Build();
        host.Initialize();
        var initMs = Stopwatch.GetElapsedTime(initStart).TotalMilliseconds;

        var warmupStart = Stopwatch.GetTimestamp();
        for (var i = 0; i < options.WarmupFrames; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            host.StepFrame(fixedDt);
        }
        var warmupMs = Stopwatch.GetElapsedTime(warmupStart).TotalMilliseconds;

        var frameSamples = new double[options.MeasuredFrames];
        var startFrameIndex = host.FrameIndex;
        var startTick = host.Clock.SimulationTick;
        var totalSteps = 0;
        var gc0Before = GC.CollectionCount(0);
        var gc1Before = GC.CollectionCount(1);
        var gc2Before = GC.CollectionCount(2);
        var allocBefore = options.EnableAllocations ? GC.GetAllocatedBytesForCurrentThread() : 0L;

        for (var i = 0; i < options.MeasuredFrames; i++)
        {
            if ((i & 63) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            var t0 = Stopwatch.GetTimestamp();
            var step = host.StepFrame(fixedDt);
            var t1 = Stopwatch.GetTimestamp();
            frameSamples[i] = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
            totalSteps += step.FixedStepCount;
        }

        var allocAfter = options.EnableAllocations ? GC.GetAllocatedBytesForCurrentThread() : 0L;
        var memory = CaptureMemory(options.EnableAllocations, allocAfter - allocBefore, options.MeasuredFrames, gc0Before, gc1Before, gc2Before);
        FrameSampleStatistics.TrySummarize(frameSamples, out var frameDist);

        var actualFrames = (int)(host.FrameIndex - startFrameIndex);
        var actualTicks = (int)(host.Clock.SimulationTick - startTick);
        var verified = host.Subsystems.IsEmpty && host.SaveParticipants.IsEmpty &&
                       actualFrames == options.MeasuredFrames && actualTicks == options.MeasuredFrames;

        return new PerformanceRunMeasurement(
            RunIndex: runIndex,
            Startup: new StartupPhaseMetrics(
                StartClassification: runIndex == 1 ? "first-host-in-process" : "warm-host-reused-process",
                ProcessReused: runIndex > 1,
                InitMs: initMs,
                LoadMs: 0.0,
                WarmupMs: warmupMs,
                PipelineCacheMode: "not-applicable",
                PipelineCreationMs: null),
            WallFrameTimeMs: frameDist,
            Regions: [],
            SimulationSteps: totalSteps,
            DiscardedTimeMs: 0.0,
            Memory: memory,
            GpuTiming: null,
            RenderCounters: null,
            GpuMemory: null,
            Invariants: new WorkloadInvariantSummary(
                Verified: verified,
                ExpectedSteps: options.MeasuredFrames,
                ActualSteps: actualTicks,
                ObjectCount: 0,
                StateChecksum: string.Create(CultureInfo.InvariantCulture, $"frames={actualFrames};ticks={actualTicks}"),
                FailureReason: verified ? null : "Empty host registered unexpected state or mismatched step counts."));
    }

    private static PerformanceRunMeasurement RunSimulationWorkload(
        int runIndex,
        MeasureOptions options,
        double fixedDt,
        CancellationToken cancellationToken)
    {
        var initStart = Stopwatch.GetTimestamp();
        var patrol = options.ScenarioId == Gameplay;
        using var world = patrol ? new PhysicsWorld(new Vector3(0, -9.81f, 0), workerThreadCount: options.Workers) : null;
        if (world is not null)
            world.AddStaticBox(new Vector3(80, 1, 80), new Vector3(0, -.5f, 0));
        using var character = world is null ? null : new CharacterController(world, new CharacterControllerSettings(), Vector3.Zero);
        var recorder = options.EnableRegions
            ? new PerformanceRegionRecorder(patrol
                ? ["simulation.kinematics", "simulation.spatial_query", "gameplay.character", "physics.world_step"]
                : ["simulation.kinematics", "simulation.spatial_query"], options.MeasuredFrames, options.EnableAllocations)
            : null;
        var state = new DeterministicParticleState(options.Entities, options.Seed);
        var kinematics = new KinematicsSubsystem(state, recorder, regionIndex: 0);
        var spatial = new SpatialQuerySubsystem(state, recorder, regionIndex: 1);

        using var builder = new GameHostBuilder();
        builder.AddSubsystem(kinematics);
        builder.AddSubsystem(spatial);
        var player = world is null ? null : new PatrolSubsystem(world, character!, recorder);
        if (player is not null) builder.AddSubsystem(player);
        using var host = builder.Build();
        host.Initialize();
        var initMs = Stopwatch.GetElapsedTime(initStart).TotalMilliseconds;

        var warmupStart = Stopwatch.GetTimestamp();
        for (var i = 0; i < options.WarmupFrames; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            host.StepFrame(fixedDt);
        }
        var warmupMs = Stopwatch.GetElapsedTime(warmupStart).TotalMilliseconds;

        if (player is not null) player.Measuring = true;
        kinematics.RecordingEnabled = options.EnableRegions;
        spatial.RecordingEnabled = options.EnableRegions;

        var frameSamples = new double[options.MeasuredFrames];
        var startTick = host.Clock.SimulationTick;
        var totalSteps = 0;
        var gc0Before = GC.CollectionCount(0);
        var gc1Before = GC.CollectionCount(1);
        var gc2Before = GC.CollectionCount(2);
        var allocBefore = options.EnableAllocations ? GC.GetAllocatedBytesForCurrentThread() : 0L;

        for (var i = 0; i < options.MeasuredFrames; i++)
        {
            if ((i & 31) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            var t0 = Stopwatch.GetTimestamp();
            var step = host.StepFrame(fixedDt);
            var t1 = Stopwatch.GetTimestamp();
            frameSamples[i] = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
            totalSteps += step.FixedStepCount;
        }

        var allocAfter = options.EnableAllocations ? GC.GetAllocatedBytesForCurrentThread() : 0L;
        kinematics.RecordingEnabled = false;
        spatial.RecordingEnabled = false;

        var memory = CaptureMemory(options.EnableAllocations, allocAfter - allocBefore, options.MeasuredFrames, gc0Before, gc1Before, gc2Before);
        FrameSampleStatistics.TrySummarize(frameSamples, out var frameDist);

        var actualTicks = (int)(host.Clock.SimulationTick - startTick);
        var checksum = state.ComputeChecksum();
        var verified = actualTicks == options.MeasuredFrames &&
                       state.Count == options.Entities &&
                       kinematics.Updates == options.WarmupFrames + actualTicks &&
                       spatial.Queries == (long)(options.WarmupFrames + actualTicks) * state.Count * (Math.Min(state.Count, 32) - 1) &&
                       (player is null || (player.Steps == actualTicks && player.Distance > 0 &&
                           float.IsFinite(player.Distance) && character!.State.IsGrounded)) &&
                       double.IsFinite(checksum);

        return new PerformanceRunMeasurement(
            RunIndex: runIndex,
            Startup: new StartupPhaseMetrics(
                StartClassification: runIndex == 1 ? "first-host-in-process" : "warm-host-reused-process",
                ProcessReused: runIndex > 1,
                InitMs: initMs,
                LoadMs: 0.0,
                WarmupMs: warmupMs,
                PipelineCacheMode: "not-applicable",
                PipelineCreationMs: null),
            WallFrameTimeMs: frameDist,
            Regions: recorder?.SummarizeAll() ?? [],
            SimulationSteps: totalSteps,
            DiscardedTimeMs: 0.0,
            Memory: memory,
            GpuTiming: null,
            RenderCounters: null,
            GpuMemory: null,
            Invariants: new WorkloadInvariantSummary(
                Verified: verified,
                ExpectedSteps: options.MeasuredFrames,
                ActualSteps: actualTicks,
                ObjectCount: state.Count + (patrol ? 1 : 0),
                StateChecksum: string.Create(CultureInfo.InvariantCulture, $"posSum={checksum:F4};pairs={spatial.LastNeighborPairs};queries={spatial.Queries};patrolSteps={player?.Steps ?? 0}"),
                FailureReason: verified ? null : "Simulation workload failed step, entity, or neighbor invariants."));
    }

    private static PerformanceRunMeasurement RunPhysicsRigid(
        int runIndex,
        MeasureOptions options,
        float fixedDt,
        CancellationToken cancellationToken)
    {
        var initStart = Stopwatch.GetTimestamp();
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: options.Workers);


        var rng = new Random(options.Seed);
        var handles = new PhysicsBodyId[options.Entities];
        double initialHeight = 0;
        var grid = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(options.Entities)));
        var floorSize = Math.Max(200f, grid * 1.15f + 4);
        world.AddStaticBox(new Vector3(floorSize, 1, floorSize), new Vector3(0, -.5f, 0));
        for (var i = 0; i < options.Entities; i++)
        {
            var x = (i % grid - grid * 0.5f) * 1.15f + (float)(rng.NextDouble() - 0.5) * 0.05f;
            var z = (i / grid - grid * 0.5f) * 1.15f + (float)(rng.NextDouble() - 0.5) * 0.05f;
            var y = 0.6f + (i % 4) * 1.05f;
            initialHeight += y;
            handles[i] = world.AddDynamicBox(new Vector3(1f, 1f, 1f), new Vector3(x, y, z), Quaternion.Identity, 10f);
        }
        var initMs = Stopwatch.GetElapsedTime(initStart).TotalMilliseconds;

        var warmupStart = Stopwatch.GetTimestamp();
        for (var i = 0; i < options.WarmupFrames; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            world.Step(fixedDt);
        }
        var warmupMs = Stopwatch.GetElapsedTime(warmupStart).TotalMilliseconds;

        var recorder = options.EnableRegions
            ? new PerformanceRegionRecorder(["physics.world_step"], options.MeasuredFrames, options.EnableAllocations)
            : null;
        var frameSamples = new double[options.MeasuredFrames];
        var gc0Before = GC.CollectionCount(0);
        var gc1Before = GC.CollectionCount(1);
        var gc2Before = GC.CollectionCount(2);
        var allocBefore = options.EnableAllocations ? GC.GetAllocatedBytesForCurrentThread() : 0L;

        var measuredSteps = 0;
        for (var i = 0; i < options.MeasuredFrames; i++)
        {
            if ((i & 15) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            var t0 = Stopwatch.GetTimestamp();
            var token = recorder is not null ? recorder.BeginRegion(0) : default;
            world.Step(fixedDt);
            measuredSteps++;
            if (recorder is not null)
                recorder.EndRegion(in token);
            var t1 = Stopwatch.GetTimestamp();
            frameSamples[i] = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
        }

        var allocAfter = options.EnableAllocations ? GC.GetAllocatedBytesForCurrentThread() : 0L;
        var memory = CaptureMemory(options.EnableAllocations, allocAfter - allocBefore, options.MeasuredFrames, gc0Before, gc1Before, gc2Before);
        FrameSampleStatistics.TrySummarize(frameSamples, out var frameDist);

        double heightSum = 0;
        var finiteCount = 0;
        for (var i = 0; i < handles.Length; i++)
        {
            var pose = world.GetBodyState(handles[i]);
            if (float.IsFinite(pose.Position.X) && float.IsFinite(pose.Position.Y) && pose.Position.Y > 0 && float.IsFinite(pose.Position.Z))
            {
                finiteCount++;
                heightSum += pose.Position.Y;
            }
        }
        var verified = finiteCount == handles.Length && heightSum < initialHeight &&
                       heightSum > handles.Length * .35 && measuredSteps == options.MeasuredFrames;

        return new PerformanceRunMeasurement(
            RunIndex: runIndex,
            Startup: new StartupPhaseMetrics(
                StartClassification: runIndex == 1 ? "first-world-in-process" : "warm-world-reused-process",
                ProcessReused: runIndex > 1,
                InitMs: initMs,
                LoadMs: 0.0,
                WarmupMs: warmupMs,
                PipelineCacheMode: "not-applicable",
                PipelineCreationMs: null),
            WallFrameTimeMs: frameDist,
            Regions: recorder?.SummarizeAll() ?? [],
            SimulationSteps: measuredSteps,
            DiscardedTimeMs: 0.0,
            Memory: memory,
            GpuTiming: null,
            RenderCounters: null,
            GpuMemory: null,
            Invariants: new WorkloadInvariantSummary(
                Verified: verified,
                ExpectedSteps: options.MeasuredFrames,
                ActualSteps: measuredSteps,
                ObjectCount: handles.Length,
                StateChecksum: string.Create(CultureInfo.InvariantCulture, $"bodies={finiteCount};ySum={heightSum:F3}"),
                FailureReason: verified ? null : "Physics rigid-body invariants failed (non-finite or collapsed bodies)."));
    }

    private static PerformanceRunMeasurement RunPhysicsVehicle(
        int runIndex,
        MeasureOptions options,
        float fixedDt,
        bool trackContacts,
        CancellationToken cancellationToken)
    {
        var initStart = Stopwatch.GetTimestamp();
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: options.Workers);
        world.AddStaticBox(new Vector3(400f, 1f, 400f), new Vector3(0f, -0.5f, 0f));
        for (var i = 0; i < 20; i++)
            world.AddDynamicBox(new Vector3(0.8f, 0.8f, 0.8f), new Vector3((i % 5 - 2) * 2f, 0.4f, -10f - i * 1.5f), Quaternion.Identity, 15f);

        using var vehicle = new VehicleController(world, new Vector3(0f, 1.2f, 0f), Quaternion.Identity);
        if (trackContacts)
            vehicle.EnableContactTracking();
        var contactBuf = new VehicleContact[16];
        var initMs = Stopwatch.GetElapsedTime(initStart).TotalMilliseconds;

        var warmupStart = Stopwatch.GetTimestamp();
        for (var i = 0; i < options.WarmupFrames; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            vehicle.ApplyForces(new VehicleInput(0.6f, 0.05f, 0f), fixedDt);
            world.Step(fixedDt);
            vehicle.RefreshState();
            if (trackContacts)
                vehicle.DrainContacts(contactBuf);
        }
        var warmupMs = Stopwatch.GetElapsedTime(warmupStart).TotalMilliseconds;

        var recorder = options.EnableRegions
            ? new PerformanceRegionRecorder(["physics.vehicle_forces", "physics.world_step", "physics.vehicle_refresh"], options.MeasuredFrames, options.EnableAllocations)
            : null;
        var frameSamples = new double[options.MeasuredFrames];
        var startPos = vehicle.State.Position;
        var contactReads = 0;
        var drainedTotal = 0;
        var gc0Before = GC.CollectionCount(0);
        var gc1Before = GC.CollectionCount(1);
        var gc2Before = GC.CollectionCount(2);
        var allocBefore = options.EnableAllocations ? GC.GetAllocatedBytesForCurrentThread() : 0L;

        var measuredSteps = 0;
        for (var i = 0; i < options.MeasuredFrames; i++)
        {
            if ((i & 15) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            var t0 = Stopwatch.GetTimestamp();

            var fTok = recorder is not null ? recorder.BeginRegion(0) : default;
            vehicle.ApplyForces(new VehicleInput(0.6f, 0.05f, 0f), fixedDt);
            if (recorder is not null) recorder.EndRegion(in fTok);

            var wTok = recorder is not null ? recorder.BeginRegion(1) : default;
            world.Step(fixedDt);
            measuredSteps++;
            if (recorder is not null) recorder.EndRegion(in wTok);

            var rTok = recorder is not null ? recorder.BeginRegion(2) : default;
            vehicle.RefreshState();
            if (trackContacts)
            {
                drainedTotal += vehicle.DrainContacts(contactBuf);
                contactReads++;
            }
            if (recorder is not null) recorder.EndRegion(in rTok);

            var t1 = Stopwatch.GetTimestamp();
            frameSamples[i] = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
        }

        var allocAfter = options.EnableAllocations ? GC.GetAllocatedBytesForCurrentThread() : 0L;
        var memory = CaptureMemory(options.EnableAllocations, allocAfter - allocBefore, options.MeasuredFrames, gc0Before, gc1Before, gc2Before);
        FrameSampleStatistics.TrySummarize(frameSamples, out var frameDist);

        var endPos = vehicle.State.Position;
        var movedDistance = Vector3.Distance(startPos, endPos);
        var verified = float.IsFinite(movedDistance) && movedDistance > 0 &&
            measuredSteps == options.MeasuredFrames && contactReads == (trackContacts ? measuredSteps : 0);

        return new PerformanceRunMeasurement(
            RunIndex: runIndex,
            Startup: new StartupPhaseMetrics(
                StartClassification: runIndex == 1 ? "first-world-in-process" : "warm-world-reused-process",
                ProcessReused: runIndex > 1,
                InitMs: initMs,
                LoadMs: 0.0,
                WarmupMs: warmupMs,
                PipelineCacheMode: "not-applicable",
                PipelineCreationMs: null),
            WallFrameTimeMs: frameDist,
            Regions: recorder?.SummarizeAll() ?? [],
            SimulationSteps: measuredSteps,
            DiscardedTimeMs: 0.0,
            Memory: memory,
            GpuTiming: null,
            RenderCounters: null,
            GpuMemory: null,
            Invariants: new WorkloadInvariantSummary(
                Verified: verified,
                ExpectedSteps: options.MeasuredFrames,
                ActualSteps: measuredSteps,
                ObjectCount: 21,
                StateChecksum: string.Create(CultureInfo.InvariantCulture, $"moved={movedDistance:F3};reads={contactReads};contacts={drainedTotal}"),
                FailureReason: verified ? null : "Vehicle failed to advance deterministically."));
    }

    internal static MemoryMeasurementSummary CaptureMemory(
        bool allocationsMeasured,
        long threadAllocatedBytes,
        int measuredFrames,
        int gc0Before,
        int gc1Before,
        int gc2Before)
    {
        using var proc = Process.GetCurrentProcess();
        var clampedThreadAlloc = allocationsMeasured ? Math.Max(0L, threadAllocatedBytes) : (long?)null;
        return new MemoryMeasurementSummary(
            ThreadAllocatedBytes: clampedThreadAlloc,
            ThreadAllocatedBytesPerFrame: clampedThreadAlloc.HasValue && measuredFrames > 0
                ? (double)clampedThreadAlloc.Value / measuredFrames
                : null,
            AllocationScope: allocationsMeasured ? "current-thread-synchronous" : "not-measured",
            GcGen0Collections: Math.Max(0, GC.CollectionCount(0) - gc0Before),
            GcGen1Collections: Math.Max(0, GC.CollectionCount(1) - gc1Before),
            GcGen2Collections: Math.Max(0, GC.CollectionCount(2) - gc2Before),
            ManagedHeapBytes: GC.GetTotalMemory(forceFullCollection: false),
            ProcessWorkingSetBytes: proc.WorkingSet64,
            PeakWorkingSetBytes: proc.PeakWorkingSet64);
    }

    private sealed class DeterministicParticleState
    {
        public readonly Vector3[] Positions;
        public readonly Vector3[] Velocities;
        public int Count => Positions.Length;

        public DeterministicParticleState(int count, int seed)
        {
            Positions = new Vector3[count];
            Velocities = new Vector3[count];
            var rng = new Random(seed);
            for (var i = 0; i < count; i++)
            {
                Positions[i] = new Vector3(
                    (float)(rng.NextDouble() * 40.0 - 20.0),
                    (float)(rng.NextDouble() * 10.0),
                    (float)(rng.NextDouble() * 40.0 - 20.0));
                Velocities[i] = new Vector3(
                    (float)(rng.NextDouble() * 2.0 - 1.0),
                    (float)(rng.NextDouble() * 0.5 - 0.25),
                    (float)(rng.NextDouble() * 2.0 - 1.0));
            }
        }

        public double ComputeChecksum()
        {
            double sum = 0;
            for (var i = 0; i < Positions.Length; i++)
            {
                var p = Positions[i];
                sum += p.X + p.Y + p.Z;
            }
            return sum;
        }
    }

    // A real controller and world share the host with the agent update and proximity queries.
    private sealed class PatrolSubsystem(PhysicsWorld world, CharacterController character,
        PerformanceRegionRecorder? recorder) : GameSubsystem
    {
        public override int ExecutionOrder => 30;
        public bool Measuring { get; set; }
        public int Steps { get; private set; }
        public float Distance { get; private set; }
        private float _direction = 1;

        protected override void OnFixedUpdate(in FixedStepContext context)
        {
            var timer = Measuring ? recorder : null;
            var move = timer?.BeginRegion(2) ?? default;
            var before = character.State.Position;
            if (before.X >= 10) _direction = -1;
            if (before.X <= -10) _direction = 1;
            var after = character.Step(new CharacterInput(new Vector2(3 * _direction, 0), false), context.StepSecondsF);
            timer?.EndRegion(in move);
            var physics = timer?.BeginRegion(3) ?? default;
            world.Step(context.StepSecondsF);
            timer?.EndRegion(in physics);
            if (Measuring)
            {
                Steps++;
                Distance += MathF.Abs(after.Position.X - before.X);
            }
        }
    }

    private sealed class KinematicsSubsystem(
        DeterministicParticleState state,
        PerformanceRegionRecorder? recorder,
        int regionIndex) : GameSubsystem
    {
        public override int ExecutionOrder => 10;
        public int Updates { get; private set; }
        public bool RecordingEnabled { get; set; }

        protected override void OnFixedUpdate(in FixedStepContext context)
        {
            var token = RecordingEnabled && recorder is not null ? recorder.BeginRegion(regionIndex) : default;
            Updates++;
            var dt = (float)context.StepSeconds;
            var positions = state.Positions;
            var velocities = state.Velocities;
            for (var i = 0; i < positions.Length; i++)
            {
                var p = positions[i] + velocities[i] * dt;
                if (p.X > 20f || p.X < -20f) velocities[i].X = -velocities[i].X;
                if (p.Z > 20f || p.Z < -20f) velocities[i].Z = -velocities[i].Z;
                if (p.Y > 10f || p.Y < 0f) velocities[i].Y = -velocities[i].Y;
                positions[i] = p;
            }
            if (RecordingEnabled && recorder is not null)
                recorder.EndRegion(in token);
        }
    }

    private sealed class SpatialQuerySubsystem(
        DeterministicParticleState state,
        PerformanceRegionRecorder? recorder,
        int regionIndex) : GameSubsystem
    {
        public override int ExecutionOrder => 20;
        public bool RecordingEnabled { get; set; }
        public long Queries { get; private set; }
        public int LastNeighborPairs { get; private set; }

        protected override void OnFixedUpdate(in FixedStepContext context)
        {
            var token = RecordingEnabled && recorder is not null ? recorder.BeginRegion(regionIndex) : default;
            var positions = state.Positions;
            var n = positions.Length;
            var window = Math.Min(n, 32);
            var pairs = 0;
            long comparisons = 0;
            for (var i = 0; i < n; i++)
            {
                var a = positions[i];
                for (var offset = 1; offset < window; offset++)
                {
                    comparisons++;
                    var b = positions[(i + offset) % n];
                    if (Vector3.DistanceSquared(a, b) < 16f)
                        pairs++;
                }
            }
            Queries += comparisons;
            LastNeighborPairs = pairs;
            if (RecordingEnabled && recorder is not null)
                recorder.EndRegion(in token);
        }
    }
}
