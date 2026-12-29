using Smoke.Graphics.Abstractions;
using Smoke.Inspection.Visual;
using Smoke.Inspection.Vulkan;
using Smoke.Platform.Tests.VisualTesting;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    private const string RequireVulkanEnv = "SMOKE_VISUAL_REQUIRE_VULKAN";
    private const string ModeEnv = "SMOKE_VISUAL_MODE";
    private const string RunDirEnv = "SMOKE_VISUAL_RUN_DIR";

    private static bool IsVulkanRequired =>
        string.Equals(Environment.GetEnvironmentVariable(RequireVulkanEnv), "1", StringComparison.Ordinal);

    private static VisualHardwareAvailability EnsureVulkanOrSkipOrFail()
    {
        var probe = VisualVulkanProbe.Probe();
        var decision = VisualHardwarePolicy.EvaluateAvailability(probe.Available, IsVulkanRequired, probe.Reason);
        if (!probe.Available)
        {
            if (decision.ShouldFail)
                Assert.Fail(decision.Message);
            else
                Assert.Skip(decision.Message);
        }
        return probe;
    }

    private static int CountDistinctQuantizedColors(VisualImageBuffer image)
    {
        var seen = new HashSet<int>();
        var span = image.Pixels.Span;
        for (var i = 0; i < span.Length; i += 16)
        {
            var r = span[i] >> 4;
            var g = span[i + 1] >> 4;
            var b = span[i + 2] >> 4;
            seen.Add((r << 8) | (g << 4) | b);
        }
        return seen.Count;
    }

    private static VisualCaptureMetadata BuildCaptureMetadata(VisualVulkanSessionResult session, int width, int height) =>
        VisualVulkanCaptureSession.BuildCaptureMetadata(
            session,
            width,
            height,
            GraphicsQualityLevel.High,
            VisualBeaconFlightScene.DefaultSeed,
            VisualBeaconFlightScene.DefaultWarmupFrames);

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task VulkanCapturesAsymmetricViewsRepeatabilityAndDetectsMutation()
    {
        EnsureVulkanOrSkipOrFail();

        var tempRoot = Path.Combine(Path.GetTempPath(), $"smoke-visual-vulkan-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var sessionARoot = Path.Combine(tempRoot, "session-a");
            var sessionBRoot = Path.Combine(tempRoot, "session-b");
            var approachAPath = Path.Combine(sessionARoot, "approach.png");
            var lateralAPath = Path.Combine(sessionARoot, "approach-lateral.png");
            var mutatedAPath = Path.Combine(sessionARoot, "approach-mutated.png");
            var approachBPath = Path.Combine(sessionBRoot, "approach.png");

            VisualCaptureStage<VisualBeaconFlightScene>[] stagesA =
            [
                new(VisualBeaconFlightScene.CheckpointApproach, VisualBeaconFlightScene.ViewGameplay,
                    VisualBeaconFlightScene.GameplayCamera, approachAPath),
                new(VisualBeaconFlightScene.CheckpointApproachLateral, VisualBeaconFlightScene.ViewLateral,
                    VisualBeaconFlightScene.LateralCamera, lateralAPath),
                new(VisualBeaconFlightScene.CheckpointApproachMutated, VisualBeaconFlightScene.ViewGameplay,
                    VisualBeaconFlightScene.GameplayCamera, mutatedAPath,
                    static scene => scene.ApplyUnambiguousMutation())
            ];

            var ct = TestContext.Current.CancellationToken;
            var sessionA = await VisualVulkanCaptureSession.CaptureAsync(
                VisualBeaconFlightScene.ApproachAsync,
                static g => g.World,
                stagesA,
                width: VisualBeaconFlightScene.DefaultWidth,
                height: VisualBeaconFlightScene.DefaultHeight,
                warmupFrames: VisualBeaconFlightScene.DefaultWarmupFrames,
                cancellationToken: ct);
            Assert.True(sessionA.ReadbackSupported);
            Assert.True(sessionA.ReadbackRestored);
            Assert.Equal(3, sessionA.Captures.Count);
            foreach (var cap in sessionA.Captures)
                Assert.True(cap.Succeeded, $"{cap.ErrorCode}: {cap.ErrorMessage}");

            var approachA = sessionA.Captures[0].Image!;
            var lateralA = sessionA.Captures[1].Image!;
            var mutatedA = sessionA.Captures[2].Image!;

            Assert.Equal(VisualBeaconFlightScene.DefaultWidth, approachA.Width);
            Assert.Equal(VisualBeaconFlightScene.DefaultHeight, approachA.Height);
            Assert.True(CountDistinctQuantizedColors(approachA) >= 6,
                "Expected asymmetric 3D scene capture to contain distinct colored markers, not a blank frame.");
            Assert.True(CountDistinctQuantizedColors(lateralA) >= 6,
                "Expected lateral 3D view capture to contain distinct colored markers.");

            // Second independent Vulkan session to measure repeatability of the exact same checkpoint.
            VisualCaptureStage<VisualBeaconFlightScene>[] stagesB =
            [
                new(VisualBeaconFlightScene.CheckpointApproach, VisualBeaconFlightScene.ViewGameplay,
                    VisualBeaconFlightScene.GameplayCamera, approachBPath)
            ];
            var sessionB = await VisualVulkanCaptureSession.CaptureAsync(
                VisualBeaconFlightScene.ApproachAsync,
                static g => g.World,
                stagesB,
                width: VisualBeaconFlightScene.DefaultWidth,
                height: VisualBeaconFlightScene.DefaultHeight,
                warmupFrames: VisualBeaconFlightScene.DefaultWarmupFrames,
                cancellationToken: ct);
            Assert.True(sessionB.ReadbackRestored);
            Assert.Single(sessionB.Captures);
            Assert.True(sessionB.Captures[0].Succeeded, $"{sessionB.Captures[0].ErrorCode}: {sessionB.Captures[0].ErrorMessage}");

            var approachB = sessionB.Captures[0].Image!;
            var repeatabilityOptions = new VisualComparisonOptions
            {
                ChannelTolerance = 1,
                MaxDivergentFraction = 0.001,
                AlphaMode = VisualAlphaComparisonMode.Compare
            };
            var repeatability = VisualImageComparer.Compare(approachB, approachA, repeatabilityOptions);
            Assert.True(repeatability.Passed,
                $"Repeatability drift exceeded threshold: {repeatability.FailureMessage}");

            // Write repeatability visual.json using Session A as reference copy in temp storage.
            var profile = VisualReferenceStore.GetProfileKey(
                "vulkan", GraphicsQualityLevel.High.ToString(),
                VisualBeaconFlightScene.DefaultWidth, VisualBeaconFlightScene.DefaultHeight);
            var refsRoot = Path.Combine(tempRoot, "refs");
            var refApproachPath = VisualReferenceStore.GetReferencePath(
                refsRoot, VisualBeaconFlightScene.ScenarioId, VisualBeaconFlightScene.CheckpointApproach, profile);
            VisualReferenceStore.PromoteCandidate(approachAPath, refApproachPath);
            var refHash = VisualReferenceStore.ComputeSha256Hex(File.ReadAllBytes(refApproachPath));

            var repeatReport = VisualEvaluationRunner.Evaluate(
                Path.Combine(tempRoot, "run-repeat"),
                VisualBeaconFlightScene.ScenarioId,
                VisualBeaconFlightScene.CheckpointApproach,
                approachB,
                refApproachPath,
                profile,
                repeatabilityOptions,
                BuildCaptureMetadata(sessionB, approachB.Width, approachB.Height),
                sessionB.Captures[0].FrameIndex,
                sessionB.Captures[0].SimulationStep,
                sessionB.Captures[0].PresentedFrameIndex,
                VisualBeaconFlightScene.ViewGameplay);
            Assert.Equal("passed", repeatReport.Report.Status);

            // Lateral view must differ sharply from gameplay view.
            var viewDiff = VisualImageComparer.Compare(lateralA, approachA, new VisualComparisonOptions());
            Assert.False(viewDiff.Passed);
            Assert.True(viewDiff.Metrics!.Value.DivergentFraction > 0.05,
                $"Expected lateral view to differ clearly from gameplay view (got {viewDiff.Metrics.Value.DivergentFraction:P2}).");

            // Unambiguous scene mutation between captures must register immediately (no stale/delayed readback).
            var mutationEval = VisualEvaluationRunner.Evaluate(
                Path.Combine(tempRoot, "run-mutation"),
                VisualBeaconFlightScene.ScenarioId,
                VisualBeaconFlightScene.CheckpointApproach,
                mutatedA,
                refApproachPath,
                profile,
                repeatabilityOptions,
                BuildCaptureMetadata(sessionA, mutatedA.Width, mutatedA.Height),
                sessionA.Captures[2].FrameIndex,
                sessionA.Captures[2].SimulationStep,
                sessionA.Captures[2].PresentedFrameIndex,
                VisualBeaconFlightScene.ViewGameplay);
            Assert.Equal("failed", mutationEval.Report.Status);
            Assert.NotNull(mutationEval.DiffPath);
            Assert.True(File.Exists(mutationEval.DiffPath!));
            Assert.True(mutationEval.Report.Metrics!.Value.DivergentFraction > 0.02,
                $"Expected unambiguous mutation to change >2% of pixels (got {mutationEval.Report.Metrics.Value.DivergentFraction:P2}).");
            Assert.True(mutationEval.Report.Metrics.Value.MaxChannelError >= 40,
                $"Expected unambiguous mutation maxChannelError >= 40 (got {mutationEval.Report.Metrics.Value.MaxChannelError}).");
            Assert.Equal(refHash, VisualReferenceStore.ComputeSha256Hex(File.ReadAllBytes(refApproachPath)));

            var metrics = repeatability.Metrics!.Value;
            TestContext.Current.SendDiagnosticMessage(
                $"Vulkan device={sessionA.Device?.Name} api={sessionA.Device?.ApiVersion} driver={sessionA.Device?.DriverVersion} format={sessionA.SurfaceFormat} " +
                $"repeatability: divergent={metrics.DivergentPixels}/{metrics.ValidPixels} maxErr={metrics.MaxChannelError} meanErr={metrics.MeanChannelError:F6} " +
                $"mutation: divergent={mutationEval.Report.Metrics.Value.DivergentPixels}/{mutationEval.Report.Metrics.Value.ValidPixels} maxErr={mutationEval.Report.Metrics.Value.MaxChannelError}");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "VisualReference")]
    public async Task CheckOrGenerateBeaconFlightReferences()
    {
        var mode = Environment.GetEnvironmentVariable(ModeEnv);
        if (string.IsNullOrEmpty(mode))
            Assert.Skip($"Set {ModeEnv}=candidate or compare and {RunDirEnv}=<path>.");
        Assert.True(mode is "candidate" or "compare", $"Unknown visual mode: {mode}");
        var candidate = mode == "candidate";
        var runRoot = Environment.GetEnvironmentVariable(RunDirEnv);
        Assert.False(string.IsNullOrWhiteSpace(runRoot), $"Set {RunDirEnv} to a new run directory.");
        var approved = Environment.GetEnvironmentVariable("SMOKE_VISUAL_REFERENCES");
        if (!candidate)
            Assert.False(string.IsNullOrWhiteSpace(approved), "Set SMOKE_VISUAL_REFERENCES to an approved reference directory.");

        EnsureVulkanOrSkipOrFail();

        var fullRunRoot = Path.GetFullPath(runRoot);
        Assert.False(Directory.Exists(fullRunRoot), "Use a new visual run directory.");
        var refsRoot = candidate ? Path.Combine(fullRunRoot, "references-preview") : Path.GetFullPath(approved!);
        var stagingDir = Path.Combine(fullRunRoot, $"_staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        VisualCaptureStage<VisualBeaconFlightScene>[] stages =
        [
            new(VisualBeaconFlightScene.CheckpointApproach, VisualBeaconFlightScene.ViewGameplay,
                VisualBeaconFlightScene.GameplayCamera, Path.Combine(stagingDir, "approach.png")),
            new(VisualBeaconFlightScene.CheckpointApproachLateral, VisualBeaconFlightScene.ViewLateral,
                VisualBeaconFlightScene.LateralCamera, Path.Combine(stagingDir, "approach-lateral.png"))
        ];

        var session = await VisualVulkanCaptureSession.CaptureAsync(
            VisualBeaconFlightScene.ApproachAsync,
            static g => g.World,
            stages,
            width: VisualBeaconFlightScene.DefaultWidth,
            height: VisualBeaconFlightScene.DefaultHeight,
            warmupFrames: VisualBeaconFlightScene.DefaultWarmupFrames,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(session.ReadbackRestored);

        var profile = VisualReferenceStore.GetProfileKey(
            "vulkan", GraphicsQualityLevel.High.ToString(),
            VisualBeaconFlightScene.DefaultWidth, VisualBeaconFlightScene.DefaultHeight);
        var captureMeta = BuildCaptureMetadata(
            session, VisualBeaconFlightScene.DefaultWidth, VisualBeaconFlightScene.DefaultHeight);
        var options = new VisualComparisonOptions
        {
            ChannelTolerance = 1,
            MaxDivergentFraction = 0.001,
            AlphaMode = VisualAlphaComparisonMode.Compare
        };

        Assert.Equal(stages.Length, session.Captures.Count);
        var failures = new List<string>();
        for (var i = 0; i < stages.Length; i++)
        {
            var outcome = session.Captures[i];
            Assert.True(outcome.Succeeded, $"{outcome.ErrorCode}: {outcome.ErrorMessage}");
            var refPath = VisualReferenceStore.GetReferencePath(
                refsRoot, VisualBeaconFlightScene.ScenarioId, stages[i].Checkpoint, profile);
            var eval = VisualEvaluationRunner.Evaluate(
                fullRunRoot,
                VisualBeaconFlightScene.ScenarioId,
                stages[i].Checkpoint,
                outcome.Image!,
                refPath,
                profile,
                options,
                captureMeta,
                outcome.FrameIndex,
                outcome.SimulationStep,
                outcome.PresentedFrameIndex,
                stages[i].View,
                candidateMode: candidate);
            if (eval.Report.Status != "passed")
                failures.Add($"See {eval.ReportPath} (reference: {refPath})");
            TestContext.Current.SendDiagnosticMessage($"Visual output: {eval.ActualPath} (report: {eval.ReportPath}, targetRefProfile: {profile})");
        }

        if (Directory.Exists(stagingDir))
            Directory.Delete(stagingDir, recursive: true);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }
}
