using Smoke.Assets;
using Smoke.Assets.Authoring.World;
using Smoke.Assets.World;
using Smoke.Diagnostics;
using Smoke.Navigation;
using Smoke.Physics;
using Smoke.World;
using Smoke.WorldTool.Validation;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Smoke.WorldTool;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return WorldValidationExitCodes.Success;
        }

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            var command = args[0].ToLowerInvariant();
            var rest = args[1..];
            return command switch
            {
                "generate" => RunGenerate(rest),
                "edit" => RunEdit(rest),
                "inspect" => RunInspect(rest),
                "validate" => RunValidate(rest, cts.Token),
                "cook" => await RunCookAsync(rest).ConfigureAwait(false),
                "diff" => RunDiff(rest),
                "analyze" => RunAnalyze(rest),
                "optimize" => await RunOptimizeAsync(rest).ConfigureAwait(false),
                "simulate" => await RunSimulateAsync(rest).ConfigureAwait(false),
                _ => UnknownCommand(command)
            };
        }
        catch (Exception ex) when (ex is ArgumentException or FileNotFoundException or DirectoryNotFoundException or InvalidDataException or JsonException)
        {
            Console.Error.WriteLine($"Input/argument error: {ex.Message}");
            return WorldValidationExitCodes.InvalidArgumentsOrInput;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Operation cancelled.");
            return WorldValidationExitCodes.OperationalFailure;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return WorldValidationExitCodes.OperationalFailure;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown command '{command}'.");
        PrintUsage();
        return WorldValidationExitCodes.InvalidArgumentsOrInput;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Smoke.WorldTool — GLB world inspection, validation, cooking, diff, optimization, and headless simulation CLI

            Commands:
              generate --out <glb_dir> [--seed <1337>] [--report <gen.json>]
              edit     --input <in.glb> --output <out.glb> --ops <ops.json> [--report <edit.json>]
              inspect  <glb_or_index> [--require-ids] [--out <report.json>]
              validate <world.glb|world_index.glb|world.smworld.json>
                       [--report <validation.json>] [--out <validation.json>]
                       [--groups <all|structure,spatial,physics,navigation>]
                       [--no-structure] [--no-spatial] [--no-physics] [--no-navigation]
                       [--config <rules.json>] [--require-ids] [--warnings-as-errors]
                       [--max-diagnostics <256>] [--max-search-nodes <2048>]
                       [--max-waypoints <256>] [--nav-tolerance <1.5>]
              cook     <glb_or_index> --out <cooked_dir> [--compress-textures] [--require-ids] [--report <summary.json>]
              diff     <before.smworld.json> <after.smworld.json> [--out <diff.json>]
              analyze  <glb_or_index> [--out <analysis.json>]
              optimize <ref.smworld.json> --out <candidate_dir> [--ratio <0.5>] [--max-error <0.05>]
                       [--max-bounds-drift <0.05>] [--max-loss <0.75>] [--compress-textures] [--report <opt.json>]
              simulate <world.smworld.json> [--seed <1337>] [--max-resident <2>] [--block-gate] [--out <sim.json>]

            Exit codes (validate):
              0  Validation passed
              1  Validation failed (errors, warnings-as-errors, or inconclusive required check)
              2  Invalid CLI arguments, invalid config, or missing/unsupported input
              3  Unexpected operational failure or cancellation
            """);
    }

    private static int RunGenerate(string[] args)
    {
        var outDir = GetOption(args, "--out") ?? throw new ArgumentException("Missing --out <glb_dir>.");
        var seed = ParseInt(GetOption(args, "--seed"), 1337);
        var reportPath = GetOption(args, "--report");
        var report = GlbWorldEditor.GenerateReferenceWorld(outDir, seed);
        WriteOutput(report.ToJson(), reportPath);
        return 0;
    }

    private static int RunEdit(string[] args)
    {
        var input = GetOption(args, "--input") ?? throw new ArgumentException("Missing --input <in.glb>.");
        var output = GetOption(args, "--output") ?? throw new ArgumentException("Missing --output <out.glb>.");
        var opsPath = GetOption(args, "--ops") ?? throw new ArgumentException("Missing --ops <ops.json>.");
        var reportPath = GetOption(args, "--report");

        var spec = GlbEditSpec.Load(opsPath);
        var report = GlbWorldEditor.EditGlb(input, output, spec);
        WriteOutput(report.ToJson(), reportPath);
        return 0;
    }

    private static int RunInspect(string[] args)
    {
        if (args.Length < 1)
            throw new ArgumentException("Missing input GLB path.");

        var input = args[0];
        var requireIds = HasFlag(args, "--require-ids");
        var outPath = GetOption(args, "--out");

        var report = GlbWorldPipeline.InspectAndValidate(input, new WorldCookOptions { RequireSemanticIds = requireIds });
        var json = report.ToJson();
        WriteOutput(json, outPath);
        return 0;
    }

    private static int RunValidate(string[] args, CancellationToken cancellationToken)
    {
        if (args.Length < 1 || args[0].StartsWith("-", StringComparison.Ordinal))
            throw new ArgumentException("Missing input world path (.glb or .smworld.json).");

        var input = args[0];
        string? reportPath = null;
        string? configPath = null;
        var groups = WorldValidationGroups.All;
        var requireIds = false;
        var warningsAsErrors = false;
        var maxDiagnostics = 256;
        int? maxSearchNodes = null;
        int? maxWaypoints = null;
        float? navTolerance = null;

        for (var i = 1; i < args.Length; i++)
        {
            var token = args[i];
            switch (token.ToLowerInvariant())
            {
                case "--report":
                case "--out":
                    reportPath = RequireNextValue(args, ref i, token);
                    break;
                case "--config":
                    configPath = RequireNextValue(args, ref i, token);
                    break;
                case "--groups":
                    groups = ParseValidationGroups(RequireNextValue(args, ref i, token));
                    break;
                case "--no-structure":
                    groups &= ~WorldValidationGroups.Structure;
                    break;
                case "--no-spatial":
                    groups &= ~WorldValidationGroups.Spatial;
                    break;
                case "--no-physics":
                    groups &= ~WorldValidationGroups.Physics;
                    break;
                case "--no-navigation":
                    groups &= ~WorldValidationGroups.Navigation;
                    break;
                case "--require-ids":
                    requireIds = true;
                    break;
                case "--warnings-as-errors":
                    warningsAsErrors = true;
                    break;
                case "--max-diagnostics":
                    maxDiagnostics = ParseRequiredPositiveInt(RequireNextValue(args, ref i, token), token);
                    break;
                case "--max-search-nodes":
                    maxSearchNodes = ParseRequiredNonNegativeInt(RequireNextValue(args, ref i, token), token);
                    break;
                case "--max-waypoints":
                    maxWaypoints = ParseRequiredPositiveInt(RequireNextValue(args, ref i, token), token);
                    break;
                case "--nav-tolerance":
                    navTolerance = ParseRequiredPositiveFloat(RequireNextValue(args, ref i, token), token);
                    break;
                default:
                    throw new ArgumentException($"Unknown validate option '{token}'.");
            }
        }

        if (groups == WorldValidationGroups.None)
            throw new ArgumentException("At least one validation group must remain enabled.");

        var config = configPath is not null ? WorldValidationConfig.Load(configPath) : new WorldValidationConfig();
        var options = new WorldValidationRunOptions
        {
            Groups = groups,
            WarningsAsErrors = warningsAsErrors,
            MaxDiagnostics = maxDiagnostics,
            MaxSearchNodesOverride = maxSearchNodes,
            MaxWaypointsOverride = maxWaypoints,
            NavToleranceOverride = navTolerance,
            RequireSemanticIdsOverride = requireIds,
            Config = config
        };

        var execution = WorldValidationRunner.Run(input, options, cancellationToken);
        var json = execution.Report.ToJson();
        WriteOutput(json, reportPath);
        return execution.Report.Passed ? WorldValidationExitCodes.Success : WorldValidationExitCodes.ValidationFailed;
    }

    private static string RequireNextValue(string[] args, ref int index, string optionName)
    {
        if (index + 1 >= args.Length)
            throw new ArgumentException($"Option '{optionName}' requires a value.");
        return args[++index];
    }

    private static int ParseRequiredPositiveInt(string raw, string optionName)
    {
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value <= 0)
            throw new ArgumentException($"Option '{optionName}' expects a positive integer, got '{raw}'.");
        return value;
    }

    private static int ParseRequiredNonNegativeInt(string raw, string optionName)
    {
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < 0)
            throw new ArgumentException($"Option '{optionName}' expects a non-negative integer, got '{raw}'.");
        return value;
    }

    private static float ParseRequiredPositiveFloat(string raw, string optionName)
    {
        if (!float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !float.IsFinite(value) || value <= 0f)
            throw new ArgumentException($"Option '{optionName}' expects a positive finite number, got '{raw}'.");
        return value;
    }

    private static WorldValidationGroups ParseValidationGroups(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException("Option '--groups' requires one or more group names.");

        var groups = WorldValidationGroups.None;
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            groups |= part.ToLowerInvariant() switch
            {
                "all" => WorldValidationGroups.All,
                "structure" => WorldValidationGroups.Structure,
                "spatial" => WorldValidationGroups.Spatial,
                "physics" => WorldValidationGroups.Physics,
                "navigation" => WorldValidationGroups.Navigation,
                _ => throw new ArgumentException($"Unknown validation group '{part}'. Expected all, structure, spatial, physics, or navigation.")
            };
        }

        if (groups == WorldValidationGroups.None)
            throw new ArgumentException("At least one validation group must be specified.");
        return groups;
    }

    private static async Task<int> RunCookAsync(string[] args)
    {
        if (args.Length < 1)
            throw new ArgumentException("Missing input GLB path.");

        var input = args[0];
        var outDir = GetOption(args, "--out") ?? throw new ArgumentException("Missing --out <cooked_dir>.");
        var compress = HasFlag(args, "--compress-textures");
        var requireIds = HasFlag(args, "--require-ids");
        var reportPath = GetOption(args, "--report");

        var result = await GlbWorldPipeline.CookWorldAsync(
            input,
            outDir,
            new WorldCookOptions { CompressTextures = compress, RequireSemanticIds = requireIds }).ConfigureAwait(false);

        WriteOutput(result.ToSummaryJson(), reportPath);
        return result.Published ? 0 : 1;
    }

    private static int RunDiff(string[] args)
    {
        if (args.Length < 2)
            throw new ArgumentException("Usage: diff <before.smworld.json> <after.smworld.json> [--out <diff.json>]");

        var before = args[0];
        var after = args[1];
        var outPath = GetOption(args, "--out");

        var diff = GlbWorldPipeline.DiffCookedWorlds(before, after);
        WriteOutput(diff.ToJson(), outPath);
        return 0;
    }

    private static int RunAnalyze(string[] args)
    {
        if (args.Length < 1)
            throw new ArgumentException("Missing input GLB path.");

        var input = args[0];
        var outPath = GetOption(args, "--out");
        var analysis = GlbWorldOptimizer.Analyze(input);
        WriteOutput(analysis.ToJson(), outPath);
        return 0;
    }

    private static async Task<int> RunOptimizeAsync(string[] args)
    {
        if (args.Length < 1)
            throw new ArgumentException("Missing reference world.smworld.json path.");

        var refPath = args[0];
        var outDir = GetOption(args, "--out") ?? throw new ArgumentException("Missing --out <candidate_dir>.");
        var reportPath = GetOption(args, "--report");

        var opts = new WorldOptimizationOptions
        {
            SimplificationTargetRatio = ParseFloat(GetOption(args, "--ratio"), 0.5f),
            SimplificationMaxError = ParseFloat(GetOption(args, "--max-error"), 0.05f),
            MaxBoundsDriftMeters = ParseFloat(GetOption(args, "--max-bounds-drift"), 0.05f),
            MaxTriangleLossFraction = ParseFloat(GetOption(args, "--max-loss"), 0.75f),
            CompressTextures = HasFlag(args, "--compress-textures")
        };

        var result = await GlbWorldOptimizer.OptimizeCookedWorldAsync(refPath, outDir, opts).ConfigureAwait(false);
        WriteOutput(result.ToJson(), reportPath);
        return result.Accepted ? 0 : 1;
    }

    private static async Task<int> RunSimulateAsync(string[] args)
    {
        if (args.Length < 1)
            throw new ArgumentException("Missing cooked world.smworld.json path.");

        var indexPath = Path.GetFullPath(args[0]);
        var worldDir = Path.GetDirectoryName(indexPath)!;
        var seed = ParseInt(GetOption(args, "--seed"), 1337);
        var maxResident = ParseInt(GetOption(args, "--max-resident"), 2);
        var blockGate = HasFlag(args, "--block-gate");
        var outPath = GetOption(args, "--out");

        var report = await CookedWorldSimulator.RunAsync(indexPath, worldDir, seed, maxResident, blockGate).ConfigureAwait(false);
        var json = JsonSerializer.Serialize(report, WorldToolJsonContext.Default.WorldSimulationReport);
        WriteOutput(json, outPath);
        return report.Passed ? 0 : 1;
    }

    private static bool HasFlag(string[] args, string flag) =>
        args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

    private static string? GetOption(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static int ParseInt(string? raw, int fallback) =>
        raw is not null && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static float ParseFloat(string? raw, float fallback) =>
        raw is not null && float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static void WriteOutput(string json, string? outPath)
    {
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            var full = Path.GetFullPath(outPath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, json);
        }
        Console.WriteLine(json);
    }
}

public sealed record SimulationLegEvent(
    string LegName,
    string RegionId,
    string GoalSemanticId,
    int StartTick,
    int EndTick,
    float[] StartPosition,
    float[] EndPosition,
    bool Reached,
    int ReplanCount,
    string? BlockingEntityId,
    string? FailureLayer,
    string? FailureReason);

public sealed record WorldSimulationReport(
    int Version,
    bool Passed,
    string WorldHash,
    int Seed,
    int MaxResidentRegions,
    int TotalTicks,
    double WallTimeMs,
    double SimulationCpuMs,
    int PeakResidentRegions,
    long PeakAccountedBytes,
    int RegionActivations,
    int RegionEvictions,
    int SharedAssetsLoaded,
    int SharedAssetsDisposed,
    string? FailureLayer,
    string? BlockingSemanticId,
    string? BlockingRegionId,
    float[]? BlockingCoordinates,
    string? FailureReason,
    SimulationLegEvent[] Legs);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(WorldSimulationReport))]
[JsonSerializable(typeof(SimulationLegEvent))]
internal sealed partial class WorldToolJsonContext : JsonSerializerContext;

internal static class CookedWorldSimulator
{
    private const float FixedDt = 1f / 60f;

    private sealed class RegionRuntime(CookedWorldRegion region, PhysicsWorld physics, NavMeshWorld navMesh, string[] assetHashes, Action onDispose)
    {
        private int _disposed;
        public CookedWorldRegion Region { get; } = region;
        public PhysicsWorld Physics { get; } = physics;
        public NavMeshWorld NavMesh { get; } = navMesh;
        public string[] AssetHashes { get; } = assetHashes;
        public void Dispose()
        {
            if (Interlocked.Increment(ref _disposed) == 1)
            {
                Physics.Dispose();
                onDispose();
            }
        }
    }

    private sealed class TrackedModel(StaticModelAsset asset, Action onDispose) : IDisposable
    {
        private int _disposed;
        public StaticModelAsset Asset { get; } = asset;
        public void Dispose()
        {
            if (Interlocked.Increment(ref _disposed) == 1)
                onDispose();
        }
    }

    public static async Task<WorldSimulationReport> RunAsync(
        string indexPath,
        string worldDir,
        int seed,
        int maxResident,
        bool blockGate)
    {
        var swTotal = Stopwatch.StartNew();
        var index = CookedWorldIndex.Load(indexPath);
        var descriptors = index.Regions.Select(r => new WorldRegionDescriptor(
            r.RegionId, r.BoundsMin, r.BoundsMax, r.EstimatedCpuBytes, r.SharedAssetHashes)).ToArray();

        var loadedAssets = 0;
        var disposedAssets = 0;
        await using var assetPool = new SharedAssetLeasePool<string, TrackedModel>(
            load: async (hash, ct) =>
            {
                var entry = index.FindSharedAsset(hash)!;
                var full = index.ResolveSafePath(worldDir, entry.AssetRelativePath);
                var model = await Task.Run(() => StaticModelAsset.LoadCooked(full), ct).ConfigureAwait(false);
                Interlocked.Increment(ref loadedAssets);
                return new TrackedModel(model, () => Interlocked.Increment(ref disposedAssets));
            },
            comparer: StringComparer.Ordinal);

        var active = new Dictionary<string, RegionRuntime>(StringComparer.Ordinal);
        await using var streamer = new WorldRegionStreamer<RegionRuntime>(
            descriptors,
            loadAsync: async (desc, _, ct) =>
            {
                var rEntry = index.FindRegion(desc.RegionId)!;
                var rPath = index.ResolveSafePath(worldDir, rEntry.PayloadRelativePath);
                var region = await Task.Run(() => CookedWorldRegion.Load(rPath), ct).ConfigureAwait(false);
                var models = await assetPool.AcquireAllAsync(rEntry.SharedAssetHashes, ct).ConfigureAwait(false);
                var modelByHash = new Dictionary<string, StaticModelAsset>(StringComparer.Ordinal);
                for (var i = 0; i < rEntry.SharedAssetHashes.Length; i++)
                    modelByHash[rEntry.SharedAssetHashes[i]] = models[i].Asset;

                var (physics, navMesh) = await Task.Run(() => BuildRegionPhysicsAndNav(region, modelByHash), ct).ConfigureAwait(false);
                return new RegionRuntime(region, physics, navMesh, rEntry.SharedAssetHashes, () =>
                {
                    foreach (var h in rEntry.SharedAssetHashes)
                        assetPool.Release(h);
                });
            },
            publishOnOwnerThread: (desc, rt) => active[desc.RegionId] = rt,
            unpublishOnOwnerThread: (desc, _) => active.Remove(desc.RegionId),
            disposePayload: rt => rt.Dispose(),
            options: new WorldRegionStreamerOptions
            {
                MaxResidentRegions = maxResident,
                MaxConcurrentLoads = 2,
                MaxPublishPerUpdate = 1,
                EnterRadiusMeters = 8f,
                ExitRadiusMeters = 12f,
                EnforceStrictThreadAffinity = false
            });

        // Traversal sequence across A -> B -> C -> B -> A using semantic IDs from cooked regions
        var legs = new (string Name, string RegionId, string StartId, string GoalId, bool TestDynamicGate)[]
        {
            ("A_courtyard_out", "courtyard", "courtyard.spawn", "portal.courtyard_to_rampway", blockGate),
            ("B_rampway_up", "rampway", "portal.rampway_from_courtyard", "portal.rampway_to_gallery", false),
            ("C_gallery_exit", "gallery", "portal.gallery_from_rampway", "gallery.exit", false),
            ("B_rampway_back", "rampway", "portal.rampway_to_gallery", "portal.rampway_from_courtyard", false),
            ("A_courtyard_back", "courtyard", "portal.courtyard_to_rampway", "courtyard.spawn", false),
        };

        var recorder = new PerformanceRegionRecorder(["simulation.traversal"], maxSamplesPerRegion: 4096);
        var legEvents = new List<SimulationLegEvent>(legs.Length);
        var globalTick = 0;
        var simCpuSw = new Stopwatch();
        var passed = true;
        string? failLayer = null;
        string? blockingId = null;
        string? blockingRegion = null;
        float[]? blockingCoords = null;
        string? failReason = null;

        foreach (var leg in legs)
        {
            var rEntry = index.FindRegion(leg.RegionId);
            if (rEntry is null)
            {
                passed = false;
                failLayer = "world_index";
                failReason = $"Region '{leg.RegionId}' missing from cooked index.";
                break;
            }

            // Stream region in using its center/portal interest point
            var interest = ((Vector3)rEntry.BoundsMin + (Vector3)rEntry.BoundsMax) * 0.5f;
            var waitGuard = 0;
            while (!streamer.IsResident(leg.RegionId) && waitGuard++ < 400)
            {
                streamer.Update(interest);
                if (!streamer.IsResident(leg.RegionId))
                    await Task.Delay(5).ConfigureAwait(false);
            }

            if (!active.TryGetValue(leg.RegionId, out var rt))
            {
                passed = false;
                failLayer = "streaming";
                failReason = $"Region '{leg.RegionId}' did not become resident within budget.";
                break;
            }

            var startEntity = rt.Region.FindBySemanticId(leg.StartId);
            var goalEntity = rt.Region.FindBySemanticId(leg.GoalId);
            if (startEntity is null || goalEntity is null)
            {
                passed = false;
                failLayer = "semantic_resolution";
                failReason = $"Missing start '{leg.StartId}' or goal '{leg.GoalId}' in region '{leg.RegionId}'.";
                break;
            }

            simCpuSw.Start();
            var legResult = SimulateLeg(
                leg.Name, rt, startEntity.WorldPosition, goalEntity.WorldPosition,
                leg.GoalId, leg.TestDynamicGate, recorder, ref globalTick);
            simCpuSw.Stop();

            legEvents.Add(legResult);
            if (!legResult.Reached)
            {
                passed = false;
                failLayer = legResult.FailureLayer ?? "gameplay_traversal";
                blockingId = legResult.BlockingEntityId;
                blockingRegion = leg.RegionId;
                blockingCoords = legResult.EndPosition;
                failReason = legResult.FailureReason;
                break;
            }
        }

        var stats = streamer.Stats;
        await streamer.DisposeAsync().ConfigureAwait(false);
        await assetPool.DisposeAsync().ConfigureAwait(false);
        swTotal.Stop();

        return new WorldSimulationReport(
            Version: 1,
            Passed: passed,
            WorldHash: index.WorldHash,
            Seed: seed,
            MaxResidentRegions: maxResident,
            TotalTicks: globalTick,
            WallTimeMs: swTotal.Elapsed.TotalMilliseconds,
            SimulationCpuMs: simCpuSw.Elapsed.TotalMilliseconds,
            PeakResidentRegions: stats.PeakResidentCount,
            PeakAccountedBytes: stats.PeakAccountedBytes,
            RegionActivations: stats.ActivationCount,
            RegionEvictions: stats.EvictionCount,
            SharedAssetsLoaded: loadedAssets,
            SharedAssetsDisposed: disposedAssets,
            FailureLayer: failLayer,
            BlockingSemanticId: blockingId,
            BlockingRegionId: blockingRegion,
            BlockingCoordinates: blockingCoords,
            FailureReason: failReason,
            Legs: [.. legEvents]);
    }

    private static SimulationLegEvent SimulateLeg(
        string legName,
        RegionRuntime rt,
        Vector3 startPos,
        Vector3 goalPos,
        string goalId,
        bool testDynamicGate,
        PerformanceRegionRecorder recorder,
        ref int globalTick)
    {
        var startTick = globalTick;
        var character = new CharacterController(rt.Physics, new CharacterControllerSettings
        {
            Radius = 0.4f,
            Height = 1.8f,
            MaxStepHeight = 0.35f,
            MaxSlopeDegrees = 45f
        }, startPos);

        var query = rt.NavMesh.CreateQuery();
        var waypoints = new Vector3[64];
        var halfExtents = new Vector3(1.5f, 2.0f, 1.5f);
        var plan = query.PlanPath(startPos, goalPos, waypoints, halfExtents);
        var replans = 1;
        var wpIndex = plan.Count > 1 ? 1 : 0;

        // If NavMesh cannot reach the goal at all, find nearest blocking obstacle by semanticId!
        if (!plan.IsComplete)
        {
            var blocker = FindNearestObstacle(rt.Region, plan.Count > 0 ? waypoints[plan.Count - 1] : startPos);
            return new SimulationLegEvent(
                legName, rt.Region.RegionId, goalId, startTick, globalTick,
                [startPos.X, startPos.Y, startPos.Z], [startPos.X, startPos.Y, startPos.Z],
                Reached: false, ReplanCount: replans,
                BlockingEntityId: blocker?.SemanticId,
                FailureLayer: "gameplay_navigation",
                FailureReason: $"NavMesh PlanPath returned {plan.Status} (flags={plan.Flags}); nearest obstacle='{blocker?.SemanticId ?? "unknown"}'.");
        }

        var gateEntity = testDynamicGate ? rt.Region.FindBySemanticId("courtyard.gate") : null;
        var gateClosed = false;
        var gateObstacleAdded = false;
        var gateCommitted = false;
        var stallTicks = 0;

        for (var step = 0; step < 900; step++)
        {
            globalTick++;
            var tok = recorder.BeginRegion(0);
            var pos = character.State.Position;

            if (testDynamicGate && !gateClosed && step == 25 && gateEntity is not null)
            {
                gateClosed = true;
                var gateSize = (Vector3)gateEntity.WorldBoundsMax - (Vector3)gateEntity.WorldBoundsMin;
                var gateCenter = ((Vector3)gateEntity.WorldBoundsMin + (Vector3)gateEntity.WorldBoundsMax) * 0.5f;
                rt.Physics.AddStaticBox(gateSize, gateCenter);
                // Intentionally wait for physical discovery before adding NavMesh obstacle
            }

            if (gateObstacleAdded && !gateCommitted && rt.NavMesh.UpdateDynamicObstacles(8))
            {
                gateCommitted = true;
                plan = query.PlanPath(pos, goalPos, waypoints, halfExtents);
                replans++;
                wpIndex = plan.Count > 1 ? 1 : 0;
            }

            var desiredVel = Vector2.Zero;
            if (wpIndex < plan.Count)
            {
                var target = waypoints[wpIndex];
                var toTarget = new Vector2(target.X - pos.X, target.Z - pos.Z);
                while (toTarget.Length() < 0.45f && wpIndex + 1 < plan.Count)
                {
                    wpIndex++;
                    target = waypoints[wpIndex];
                    toTarget = new Vector2(target.X - pos.X, target.Z - pos.Z);
                }
                if (toTarget.LengthSquared() > 1e-4f)
                    desiredVel = Vector2.Normalize(toTarget) * 5.0f;
            }

            character.Step(new CharacterInput(desiredVel, false), FixedDt);
            rt.Physics.Step(FixedDt);
            recorder.EndRegion(tok);

            var after = character.State.Position;
            var horizDist = Vector2.Distance(new Vector2(after.X, after.Z), new Vector2(goalPos.X, goalPos.Z));
            var vertDist = MathF.Abs(after.Y - goalPos.Y);
            if (horizDist <= 0.9f && vertDist <= 0.65f)
            {
                return new SimulationLegEvent(
                    legName, rt.Region.RegionId, goalId, startTick, globalTick,
                    [startPos.X, startPos.Y, startPos.Z], [after.X, after.Y, after.Z],
                    Reached: true, ReplanCount: replans,
                    BlockingEntityId: null, FailureLayer: null, FailureReason: null);
            }

            if (desiredVel.LengthSquared() > 1f && Vector3.Distance(pos, after) < 0.015f)
            {
                stallTicks++;
                if (stallTicks >= 12 && gateClosed && !gateObstacleAdded && gateEntity is not null)
                {
                    var gateSize = (Vector3)gateEntity.WorldBoundsMax - (Vector3)gateEntity.WorldBoundsMin;
                    var gateCenter = ((Vector3)gateEntity.WorldBoundsMin + (Vector3)gateEntity.WorldBoundsMax) * 0.5f;
                    rt.NavMesh.AddBoxObstacle(gateCenter, gateSize * 0.5f);
                    gateObstacleAdded = true;
                    stallTicks = 0;
                }
                else if (stallTicks >= 60)
                {
                    var blocker = FindNearestObstacle(rt.Region, after);
                    return new SimulationLegEvent(
                        legName, rt.Region.RegionId, goalId, startTick, globalTick,
                        [startPos.X, startPos.Y, startPos.Z], [after.X, after.Y, after.Z],
                        Reached: false, ReplanCount: replans,
                        BlockingEntityId: blocker?.SemanticId,
                        FailureLayer: "gameplay_physics_blockage",
                        FailureReason: $"Agent stalled physically near obstacle '{blocker?.SemanticId ?? "unknown"}' at ({after.X:F2}, {after.Y:F2}, {after.Z:F2}).");
                }
            }
            else
            {
                stallTicks = 0;
            }
        }

        var finalPos = character.State.Position;
        var nearestBlocker = FindNearestObstacle(rt.Region, finalPos);
        return new SimulationLegEvent(
            legName, rt.Region.RegionId, goalId, startTick, globalTick,
            [startPos.X, startPos.Y, startPos.Z], [finalPos.X, finalPos.Y, finalPos.Z],
            Reached: false, ReplanCount: replans,
            BlockingEntityId: nearestBlocker?.SemanticId,
            FailureLayer: "gameplay_timeout",
            FailureReason: $"Traversal budget exhausted in region '{rt.Region.RegionId}' near '{nearestBlocker?.SemanticId ?? "unknown"}'.");
    }

    private static CookedRegionEntity? FindNearestObstacle(CookedWorldRegion region, Vector3 point)
    {
        CookedRegionEntity? best = null;
        var bestDist = float.PositiveInfinity;
        foreach (var e in region.Entities)
        {
            if (!e.HasCollision || e.IsWalkable)
                continue;
            var clamped = Vector3.Clamp(point, e.WorldBoundsMin, e.WorldBoundsMax);
            var d = Vector3.DistanceSquared(point, clamped);
            if (d < bestDist)
            {
                bestDist = d;
                best = e;
            }
        }
        return best;
    }

    private static (PhysicsWorld Physics, NavMeshWorld NavMesh) BuildRegionPhysicsAndNav(
        CookedWorldRegion region,
        Dictionary<string, StaticModelAsset> modelsByHash)
    {
        var physics = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        var nav = new NavMeshGeometryBuilder();

        foreach (var e in region.Entities)
        {
            if (!e.HasCollision)
                continue;

            var minW = (Vector3)e.WorldBoundsMin;
            var maxW = (Vector3)e.WorldBoundsMax;
            var sizeW = maxW - minW;
            var centerW = (minW + maxW) * 0.5f;

            if (e.HasMeshCollider)
            {
                if (e.AssetHash is null || !modelsByHash.TryGetValue(e.AssetHash, out var meshModel))
                    continue;

                // Cooked scales are positive here, as AuthoredWorld requires, so the winding holds.
                var source = meshModel.Mesh.Vertices.Span;
                var world = Matrix4x4.CreateScale(e.WorldScale) *
                            Matrix4x4.CreateFromQuaternion(e.WorldRotation.Value) *
                            Matrix4x4.CreateTranslation(e.WorldPosition);
                var vertices = new Vector3[source.Length];
                for (var i = 0; i < source.Length; i++)
                    vertices[i] = Vector3.Transform(new Vector3(source[i].X, source[i].Y, source[i].Z), world);
                var indices = meshModel.Mesh.Indices.Span;
                physics.AddStaticMesh(vertices, indices, Vector3.Zero, Quaternion.Identity, surfaceTag: e.SurfaceTag);
                var signedIndices = new int[indices.Length];
                for (var i = 0; i < indices.Length; i++)
                    signedIndices[i] = checked((int)indices[i]);
                nav.AddTriangles(vertices, signedIndices);
            }
            else if (e.IsWalkable && e.MeshName is not null &&
                e.MeshName.Contains("Ramp", StringComparison.OrdinalIgnoreCase) &&
                e.AssetHash is not null && modelsByHash.TryGetValue(e.AssetHash, out var rampModel))
            {
                var width = sizeW.X;
                var horizLen = sizeW.Z;
                var rise = sizeW.Y;
                var slopeLen = MathF.Sqrt(horizLen * horizLen + rise * rise);
                var pitch = MathF.Atan2(rise, horizLen);
                var orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, pitch);
                var slabCenter = centerW - new Vector3(0f, 0.2f * MathF.Cos(pitch), 0f);
                physics.AddStaticBox(new Vector3(width, 0.4f, slopeLen), slabCenter, orientation);

                var world = Matrix4x4.CreateScale(e.WorldScale) *
                            Matrix4x4.CreateFromQuaternion(e.WorldRotation.Value) *
                            Matrix4x4.CreateTranslation(e.WorldPosition);
                var verts = rampModel.Mesh.Vertices.Span;
                var idxs = rampModel.Mesh.Indices.Span;
                var worldVerts = new Vector3[verts.Length];
                for (var i = 0; i < verts.Length; i++)
                    worldVerts[i] = Vector3.Transform(new Vector3(verts[i].X, verts[i].Y, verts[i].Z), world);
                var intIdxs = new int[idxs.Length];
                for (var i = 0; i < idxs.Length; i++)
                    intIdxs[i] = checked((int)idxs[i]);
                nav.AddTriangles(worldVerts, intIdxs);
            }
            else
            {
                physics.AddStaticBox(Vector3.Max(sizeW, new Vector3(0.05f)), centerW);
                nav.AddBox(centerW, Vector3.Max(sizeW, new Vector3(0.05f)), Quaternion.Identity);
            }
        }

        var settings = new NavMeshBuildSettings
        {
            CellSize = 0.25f,
            CellHeight = 0.2f,
            AgentRadius = 0.4f,
            AgentHeight = 1.8f,
            AgentMaxClimb = 0.4f,
            AgentMaxSlopeDegrees = 45f,
            TileSize = 32
        };

        var navMesh = NavMeshWorld.BuildTiled(nav, in settings, maxObstacles: 16);
        return (physics, navMesh);
    }
}
