using Smoke.Assets.Authoring.World;
using Smoke.Cli.World;
using Smoke.Cli.World.Validation;
using System.CommandLine;
using static Smoke.Cli.CommandLine;

namespace Smoke.Cli;

/// <summary>GLB world authoring, validation, cooking and headless simulation.</summary>
internal static class WorldCommand
{
    public static Command Create() => new("world", "Inspect, validate, cook, compare, optimize and simulate GLB worlds")
    {
        CreateGenerate(),
        CreateEdit(),
        CreateInspect(),
        CreateValidate(),
        CreateCook(),
        CreateDiff(),
        CreateAnalyze(),
        CreateOptimize(),
        CreateSimulate()
    };

    private static Argument<string> Input(string name = "input", string description = "World .glb or world_index.glb") =>
        new(name) { Description = description };

    private static Option<string?> Report() => new("--report") { Description = "Also write the JSON report to this file" };

    private static Option<string> OutputDirectory() => new("--out") { Description = "Output directory", Required = true };

    private static Option<bool> RequireIds() => new("--require-ids") { Description = "Require a semanticId on every node" };

    private static Option<bool> CompressTextures() => new("--compress-textures") { Description = "Compress cooked textures" };

    private static Command CreateGenerate()
    {
        var output = OutputDirectory();
        var seed = Number("--seed", 1337, "Generation seed");
        var report = Report();
        var command = new Command("generate", "Generate the reference world") { output, seed, report };
        command.SetAction(result =>
        {
            WriteOutput(GlbWorldEditor.GenerateReferenceWorld(result.GetRequiredValue(output), result.GetValue(seed)).ToJson(), result.GetValue(report));
            return ExitCodes.Success;
        });
        return command;
    }

    private static Command CreateEdit()
    {
        var input = Input(description: "Source .glb");
        var output = new Option<string>("--out") { Description = "Edited .glb", Required = true };
        var operations = new Option<string>("--ops") { Description = "JSON file with the edits", Required = true };
        var report = Report();
        var command = new Command("edit", "Edit a world by semanticId") { input, output, operations, report };
        command.SetAction(result =>
        {
            var spec = GlbEditSpec.Load(result.GetRequiredValue(operations));
            WriteOutput(GlbWorldEditor.EditGlb(result.GetRequiredValue(input), result.GetRequiredValue(output), spec).ToJson(), result.GetValue(report));
            return ExitCodes.Success;
        });
        return command;
    }

    private static Command CreateInspect()
    {
        var input = Input();
        var requireIds = RequireIds();
        var report = Report();
        var command = new Command("inspect", "Describe a world and its structural issues") { input, requireIds, report };
        command.SetAction(result =>
        {
            var options = new WorldCookOptions { RequireSemanticIds = result.GetValue(requireIds) };
            WriteOutput(GlbWorldPipeline.InspectAndValidate(result.GetRequiredValue(input), options).ToJson(), result.GetValue(report));
            return ExitCodes.Success;
        });
        return command;
    }

    private static Command CreateValidate()
    {
        var input = Input(description: "World .glb, world_index.glb or cooked world.smworld.json");
        var report = Report();
        var groups = new Option<WorldValidationGroups>("--groups")
        {
            Description = "Comma-separated groups: all, structure, spatial, physics, navigation",
            HelpName = "groups",
            DefaultValueFactory = _ => WorldValidationGroups.All,
            CustomParser = result =>
            {
                var selected = WorldValidationGroups.None;
                foreach (var part in result.Tokens[0].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var group = part.ToLowerInvariant() switch
                    {
                        "all" => WorldValidationGroups.All,
                        "structure" => WorldValidationGroups.Structure,
                        "spatial" => WorldValidationGroups.Spatial,
                        "physics" => WorldValidationGroups.Physics,
                        "navigation" => WorldValidationGroups.Navigation,
                        _ => WorldValidationGroups.None
                    };
                    if (group == WorldValidationGroups.None)
                        result.AddError($"Unknown validation group '{part}'.");
                    selected |= group;
                }
                return selected;
            }
        };
        var noStructure = new Option<bool>("--no-structure") { Description = "Skip structural checks" };
        var noSpatial = new Option<bool>("--no-spatial") { Description = "Skip spatial checks" };
        var noPhysics = new Option<bool>("--no-physics") { Description = "Skip physics checks" };
        var noNavigation = new Option<bool>("--no-navigation") { Description = "Skip navigation checks" };
        var config = new Option<string?>("--config") { Description = "JSON file with the game's validation rules" };
        var requireIds = RequireIds();
        var warningsAsErrors = new Option<bool>("--warnings-as-errors") { Description = "Fail when there are warnings" };
        var maxDiagnostics = Number("--max-diagnostics", 256, "Maximum reported diagnostics", minimum: 1);
        var maxSearchNodes = OptionalNumber<int>("--max-search-nodes", "Navigation search limit. 0 removes it", minimum: 0);
        var maxWaypoints = OptionalNumber<int>("--max-waypoints", "Maximum waypoints per route", minimum: 1);
        var navTolerance = OptionalNumber<float>("--nav-tolerance", "Projection tolerance in metres", minimum: float.Epsilon);
        var command = new Command("validate", "Check structure, placement, physics and navigation")
        {
            input, report, groups, noStructure, noSpatial, noPhysics, noNavigation, config,
            requireIds, warningsAsErrors, maxDiagnostics, maxSearchNodes, maxWaypoints, navTolerance
        };
        command.SetAction((result, cancellationToken) =>
        {
            var selected = result.GetValue(groups);
            if (result.GetValue(noStructure)) selected &= ~WorldValidationGroups.Structure;
            if (result.GetValue(noSpatial)) selected &= ~WorldValidationGroups.Spatial;
            if (result.GetValue(noPhysics)) selected &= ~WorldValidationGroups.Physics;
            if (result.GetValue(noNavigation)) selected &= ~WorldValidationGroups.Navigation;
            if (selected == WorldValidationGroups.None)
                throw new ArgumentException("At least one validation group must remain enabled.");

            var execution = WorldValidationRunner.Run(result.GetRequiredValue(input), new WorldValidationRunOptions
            {
                Groups = selected,
                WarningsAsErrors = result.GetValue(warningsAsErrors),
                MaxDiagnostics = result.GetValue(maxDiagnostics),
                MaxSearchNodesOverride = result.GetValue(maxSearchNodes),
                MaxWaypointsOverride = result.GetValue(maxWaypoints),
                NavToleranceOverride = result.GetValue(navTolerance),
                RequireSemanticIdsOverride = result.GetValue(requireIds),
                Config = result.GetValue(config) is { } path ? WorldValidationConfig.Load(path) : new WorldValidationConfig()
            }, cancellationToken);
            WriteOutput(execution.Report.ToJson(), result.GetValue(report));
            return Task.FromResult(execution.Report.Passed ? ExitCodes.Success : ExitCodes.Failed);
        });
        return command;
    }

    private static Command CreateCook()
    {
        var input = Input();
        var output = OutputDirectory();
        var compress = CompressTextures();
        var requireIds = RequireIds();
        var lods = Lods("One or two levels of detail to add to every mesh");
        var report = Report();
        var keepUnused = new Option<bool>("--keep-unused") { Description = "Keep the files that only older cooks used" };
        var command = new Command("cook", "Cook a world incrementally") { input, output, lods, compress, requireIds, keepUnused, report };
        command.SetAction(async (result, _) =>
        {
            var options = new WorldCookOptions
            {
                CompressTextures = result.GetValue(compress),
                RequireSemanticIds = result.GetValue(requireIds),
                Lods = result.GetValue(lods) ?? [],
                RemoveUnusedFiles = !result.GetValue(keepUnused)
            };
            var cooked = await GlbWorldPipeline.CookWorldAsync(result.GetRequiredValue(input), result.GetRequiredValue(output), options).ConfigureAwait(false);
            WriteOutput(cooked.ToSummaryJson(), result.GetValue(report));
            return cooked.Published ? ExitCodes.Success : ExitCodes.Failed;
        });
        return command;
    }

    private static Command CreateDiff()
    {
        var before = Input("before", "Cooked world.smworld.json before the change");
        var after = Input("after", "Cooked world.smworld.json after the change");
        var report = Report();
        var command = new Command("diff", "Compare two cooked worlds by semanticId") { before, after, report };
        command.SetAction(result =>
        {
            WriteOutput(GlbWorldPipeline.DiffCookedWorlds(result.GetRequiredValue(before), result.GetRequiredValue(after)).ToJson(), result.GetValue(report));
            return ExitCodes.Success;
        });
        return command;
    }

    private static Command CreateAnalyze()
    {
        var input = Input();
        var report = Report();
        var command = new Command("analyze", "Measure geometry and find optimization candidates") { input, report };
        command.SetAction(result =>
        {
            WriteOutput(GlbWorldOptimizer.Analyze(result.GetRequiredValue(input)).ToJson(), result.GetValue(report));
            return ExitCodes.Success;
        });
        return command;
    }

    private static Command CreateOptimize()
    {
        var input = Input("reference", "Cooked world.smworld.json");
        var output = OutputDirectory();
        var ratio = Number("--ratio", 0.5f, "Target fraction of triangles to keep");
        var maxError = Number("--max-error", 0.05f, "Maximum simplification error");
        var maxBoundsDrift = Number("--max-bounds-drift", 0.05f, "Maximum bounds change in metres");
        var maxLoss = Number("--max-loss", 0.75f, "Maximum fraction of triangles to remove");
        var compress = CompressTextures();
        var report = Report();
        var command = new Command("optimize", "Simplify a cooked world within quality limits")
        {
            input, output, ratio, maxError, maxBoundsDrift, maxLoss, compress, report
        };
        command.SetAction(async (result, _) =>
        {
            var optimized = await GlbWorldOptimizer.OptimizeCookedWorldAsync(
                result.GetRequiredValue(input),
                result.GetRequiredValue(output),
                new WorldOptimizationOptions
                {
                    SimplificationTargetRatio = result.GetValue(ratio),
                    SimplificationMaxError = result.GetValue(maxError),
                    MaxBoundsDriftMeters = result.GetValue(maxBoundsDrift),
                    MaxTriangleLossFraction = result.GetValue(maxLoss),
                    CompressTextures = result.GetValue(compress)
                }).ConfigureAwait(false);
            WriteOutput(optimized.ToJson(), result.GetValue(report));
            return optimized.Accepted ? ExitCodes.Success : ExitCodes.Failed;
        });
        return command;
    }

    private static Command CreateSimulate()
    {
        var input = Input("world", "Cooked world.smworld.json");
        var seed = Number("--seed", 1337, "Simulation seed");
        var maxResident = Number("--max-resident", 2, "Maximum resident regions");
        var route = new Option<string?>("--route") { Description = "JSON file with the legs to walk. Defaults to the route of the reference world" };
        var blockGate = new Option<bool>("--block-gate") { Description = "Close the courtyard gate of the reference world during the route" };
        var report = Report();
        var command = new Command("simulate", "Walk a route through a cooked world headlessly and report where the character stops") { input, route, seed, maxResident, blockGate, report };
        command.SetAction(async (result, _) =>
        {
            var path = result.GetValue(route);
            if (path is not null && result.GetValue(blockGate))
                throw new ArgumentException("--block-gate applies to the route of the reference world. Remove it or --route.");
            var legs = path is null ? SimulationRoute.Reference : SimulationRoute.Load(path);
            var index = Path.GetFullPath(result.GetRequiredValue(input));
            var simulation = await CookedWorldSimulator.RunAsync(
                index, Path.GetDirectoryName(index)!, legs, result.GetValue(seed), result.GetValue(maxResident), result.GetValue(blockGate)).ConfigureAwait(false);
            WriteOutput(simulation.ToJson(), result.GetValue(report));
            return simulation.Passed ? ExitCodes.Success : ExitCodes.Failed;
        });
        return command;
    }
}
