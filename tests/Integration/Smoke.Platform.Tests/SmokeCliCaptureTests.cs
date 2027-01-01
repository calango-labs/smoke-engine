using Smoke.Cli;
using Smoke.Graphics.Abstractions;
using Smoke.Inspection.Visual;
using System.Text.Json;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class SmokeCliCaptureTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("smoke-cli-capture-").FullName;
    private string References => Path.Combine(_root, "approved");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Capture(string run, string checkpoint, byte shade, int tolerance = 0, int width = 4)
    {
        var root = Path.Combine(_root, run);
        var pixels = new byte[width * 4 * 4];
        Array.Fill(pixels, shade);
        const string profile = "test-high-4x4";
        VisualEvaluationRunner.Evaluate(
            root, "flight", checkpoint,
            new VisualImageBuffer(width, 4, pixels),
            VisualReferenceStore.GetReferencePath(References, "flight", checkpoint, profile), profile,
            new VisualComparisonOptions { ChannelTolerance = tolerance },
            new VisualCaptureMetadata("test", "cpu", null, null, null, null, null, null, TextureColorSpace.Srgb,
                VisualImageOrientation.TopDown, TexturePixelFormat.Rgba8, width, 4, "high", 1, 0),
            frameIndex: 60, simulationStep: 60, presentedFrameIndex: null, view: "gameplay", candidateMode: true);
        return root;
    }

    private static JsonElement Expect(int exitCode, params string[] args)
    {
        var (actual, output, error) = SmokeCliTests.Run(["capture", .. args]);
        Assert.True(exitCode == actual, $"Expected {exitCode} but got {actual}. {error}{output}");
        return output.Length == 0 ? default : JsonDocument.Parse(output).RootElement;
    }

    [Fact]
    public void ApprovedImagesPassAndChangesFailWithoutTouchingTheRun()
    {
        var first = Capture("first", "start", shade: 100);
        var missing = Expect(ExitCodes.Failed, "compare", first, "--references", References);
        Assert.Equal("VISUAL_REFERENCE_MISSING", missing.GetProperty("images")[0].GetProperty("code").GetString());

        Expect(ExitCodes.Success, "approve", first, "--references", References);
        Expect(ExitCodes.Success, "compare", first, "--references", References);
        Expect(ExitCodes.Success, "compare", Capture("tolerated", "start", shade: 102, tolerance: 2), "--references", References);

        var changed = Capture("changed", "start", shade: 102, tolerance: 1);
        var before = Directory.GetFiles(changed, "*", SearchOption.AllDirectories);
        var diff = Path.Combine(_root, "diff");
        var regression = Expect(ExitCodes.Failed, "compare", changed, "--references", References, "--diff", diff);
        Assert.Equal("VISUAL_REGRESSION", regression.GetProperty("images")[0].GetProperty("code").GetString());
        Assert.Equal(16, regression.GetProperty("images")[0].GetProperty("divergentPixels").GetInt64());
        Assert.Single(Directory.GetFiles(diff, "*.png", SearchOption.AllDirectories));
        Assert.Equal(before, Directory.GetFiles(changed, "*", SearchOption.AllDirectories));

        Expect(ExitCodes.Failed, "compare", Capture("resized", "start", shade: 100, width: 5), "--references", References);
    }

    [Fact]
    public void ApproveReplacesDifferentImagesOnlyWhenAsked()
    {
        Expect(ExitCodes.Success, "approve", Capture("first", "start", shade: 10), "--references", References);
        var approved = VisualReferenceStore.GetReferencePath(References, "flight", "start", "test-high-4x4");
        var original = File.ReadAllBytes(approved);

        var second = Capture("second", "start", shade: 20);
        Capture("second", "end", shade: 30);
        Expect(ExitCodes.Failed, "approve", second, "--references", References);
        Assert.Equal(original, File.ReadAllBytes(approved));
        Assert.Single(Directory.GetFiles(References, "*.png", SearchOption.AllDirectories));

        // A checkpoint folder approves only that checkpoint.
        Expect(ExitCodes.Success, "approve", Path.Combine(second, "flight", "end"), "--references", References);
        Assert.Equal(original, File.ReadAllBytes(approved));

        Expect(ExitCodes.Success, "approve", second, "--references", References, "--overwrite");
        Assert.NotEqual(original, File.ReadAllBytes(approved));
        Expect(ExitCodes.Success, "compare", second, "--references", References);
    }

    [Fact]
    public void ValidateChecksEachReportAndTheirCheckpoint()
    {
        var run = Capture("run", "start", shade: 10);
        Expect(ExitCodes.Success, "validate", run);

        var visual = Path.Combine(run, "flight", "start", "visual", "visual.json");
        var simulation = Path.Combine(run, "flight", "start", "simulation", "simulation.json");
        Directory.CreateDirectory(Path.GetDirectoryName(simulation)!);
        const string json = """{"schemaVersion":1,"kind":"simulation","scenario":"flight","checkpoint":"start","frameIndex":60,"simulationStep":60,"status":"failed","issues":[]}""";
        File.WriteAllText(simulation, json);
        Expect(ExitCodes.Success, "validate", run);
        Expect(ExitCodes.Failed, "validate", run, "--require-passed");

        File.WriteAllText(simulation, json.Replace("\"simulationStep\":60", "\"simulationStep\":61", StringComparison.Ordinal));
        var mismatch = Expect(ExitCodes.Failed, "validate", run);
        Assert.Equal("CORRELATION_STEP_MISMATCH", mismatch.GetProperty("checkpoints")[0].GetProperty("issues")[0].GetProperty("code").GetString());

        File.Delete(simulation);
        File.WriteAllText(visual, "{");
        Expect(ExitCodes.Failed, "validate", run);
        Expect(ExitCodes.InvalidArgumentsOrInput, "compare", run, "--references", References);
    }

    [Fact]
    public void MissingInputsAreInvalid()
    {
        var empty = Directory.CreateDirectory(Path.Combine(_root, "empty")).FullName;
        Expect(ExitCodes.InvalidArgumentsOrInput, "validate", empty);
        Expect(ExitCodes.InvalidArgumentsOrInput, "validate", Path.Combine(_root, "nowhere"));

        var run = Capture("run", "start", shade: 10);
        Expect(ExitCodes.InvalidArgumentsOrInput, "compare", run);
        File.Delete(Path.Combine(run, "flight", "start", "visual", "actual.png"));
        Expect(ExitCodes.InvalidArgumentsOrInput, "approve", run, "--references", References);
        Assert.False(Directory.Exists(References));
    }
}
