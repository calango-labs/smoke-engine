using Smoke.Inspection;
using Smoke.Inspection.Visual;
using System.CommandLine;
using System.Text;
using System.Text.Json;
using static Smoke.Cli.CommandLine;

namespace Smoke.Cli;

/// <summary>Checks the reports and images that game tests write with Smoke.Inspection.</summary>
internal static class CaptureCommand
{
    public static Command Create() => new("capture", "Check reports and images captured by game tests")
    {
        CreateValidate(),
        CreateCompare(),
        CreateApprove()
    };

    private static Argument<string> Run() => new("run") { Description = "Run directory, or a scenario or checkpoint folder inside it" };

    private static Option<string> References() => new("--references") { Description = "Directory with the approved images", Required = true };

    private static Option<string?> Report() => new("--report") { Description = "Also write the JSON report to this file" };

    private static Command CreateValidate()
    {
        var run = Run();
        var requirePassed = new Option<bool>("--require-passed") { Description = "Also fail when a report has the status failed or error" };
        var report = Report();
        var command = new Command("validate", "Check that reports are well formed and agree on each checkpoint") { run, requirePassed, report };
        command.SetAction(result =>
        {
            var reports = CaptureRun.FindReports(result.GetRequiredValue(run));
            var passed = true;
            WriteOutput(ToJson("capture-validation", writer =>
            {
                writer.WriteStartArray("reports");
                foreach (var item in reports)
                {
                    var status = item.Validation.Envelope?.Status;
                    passed &= item.Validation.Passed && !(result.GetValue(requirePassed) && status is ("failed" or "error"));
                    writer.WriteStartObject();
                    writer.WriteString("path", item.RelativePath);
                    writer.WriteString("status", status);
                    WriteIssues(writer, item.Validation.Issues);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();

                writer.WriteStartArray("checkpoints");
                foreach (var checkpoint in reports.GroupBy(static item => item.CheckpointDirectory))
                {
                    var envelopes = checkpoint.Select(static item => item.Validation.Envelope).OfType<ReportContractEnvelope>().ToArray();
                    if (envelopes.Length == 0)
                        continue;
                    var correlation = InspectionReportValidator.CorrelateCheckpoint(envelopes);
                    passed &= correlation.Passed;
                    writer.WriteStartObject();
                    writer.WriteString("scenario", envelopes[0].Scenario);
                    writer.WriteString("checkpoint", envelopes[0].Checkpoint);
                    WriteIssues(writer, correlation.Issues);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteBoolean("passed", passed);
            }), result.GetValue(report));
            return passed ? ExitCodes.Success : ExitCodes.Failed;
        });
        return command;
    }

    private static Command CreateCompare()
    {
        var run = Run();
        var references = References();
        var diff = new Option<string?>("--diff") { Description = "Write an image that highlights the differences of each mismatch to this directory" };
        var report = Report();
        var command = new Command("compare", "Compare captured images with the approved ones, using the tolerances of each test")
        {
            run, references, diff, report
        };
        command.SetAction(result =>
        {
            var images = CaptureRun.FindImages(result.GetRequiredValue(run));
            var passed = true;
            WriteOutput(ToJson("capture-comparison", writer =>
            {
                writer.WriteStartArray("images");
                foreach (var image in images)
                {
                    var comparison = Compare(image, image.GetReferencePath(result.GetRequiredValue(references)));
                    passed &= comparison.Passed;
                    WriteImage(writer, image, comparison.Passed ? "passed" : "failed");
                    if (!comparison.Passed)
                    {
                        writer.WriteString("code", comparison.FailureCode);
                        writer.WriteString("message", comparison.FailureMessage);
                    }
                    if (comparison.Metrics is { } metrics)
                    {
                        writer.WriteNumber("divergentPixels", metrics.DivergentPixels);
                        writer.WriteNumber("divergentFraction", metrics.DivergentFraction);
                        writer.WriteNumber("maxChannelError", metrics.MaxChannelError);
                    }
                    if (!comparison.Passed && comparison.DiffImage is { } difference && result.GetValue(diff) is { } directory)
                    {
                        var path = image.GetReferencePath(directory);
                        VisualPngCodec.SaveToFileAtomic(path, difference);
                        writer.WriteString("diff", path);
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteBoolean("passed", passed);
            }), result.GetValue(report));
            return passed ? ExitCodes.Success : ExitCodes.Failed;
        });
        return command;
    }

    private static VisualComparisonResult Compare(CapturedImage image, string reference)
    {
        if (!File.Exists(reference))
            return Fail(VisualEvaluationRunner.ReferenceMissingCode, $"Approved image '{reference}' does not exist. Review the capture and run 'smoke capture approve'.");
        try
        {
            return VisualImageComparer.Compare(VisualPngCodec.LoadFromFile(image.ActualPath), VisualPngCodec.LoadFromFile(reference), image.Options);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or OverflowException)
        {
            return Fail(VisualEvaluationRunner.InvalidPngCode, ex.Message);
        }

        static VisualComparisonResult Fail(string code, string message) => new(false, code, message, null, null);
    }

    private static Command CreateApprove()
    {
        var run = Run();
        var references = References();
        var overwrite = new Option<bool>("--overwrite") { Description = "Replace approved images that differ" };
        var report = Report();
        var command = new Command("approve", "Save reviewed images as the approved ones") { run, references, overwrite, report };
        command.SetAction(result =>
        {
            // Check every image first, so a rejected run leaves the approved images untouched.
            var images = CaptureRun.FindImages(result.GetRequiredValue(run)).Select(image =>
            {
                _ = VisualPngCodec.LoadFromFile(image.ActualPath);
                var reference = image.GetReferencePath(result.GetRequiredValue(references));
                var state = !File.Exists(reference) ? "new"
                    : File.ReadAllBytes(reference).AsSpan().SequenceEqual(File.ReadAllBytes(image.ActualPath)) ? "unchanged"
                    : "changed";
                return (Image: image, Reference: reference, State: state);
            }).ToArray();
            var approved = result.GetValue(overwrite) || images.All(static item => item.State != "changed");
            if (approved)
            {
                foreach (var item in images.Where(static item => item.State != "unchanged"))
                    VisualReferenceStore.PromoteCandidate(item.Image.ActualPath, item.Reference, overwriteApproved: item.State == "changed");
            }

            WriteOutput(ToJson("capture-approval", writer =>
            {
                writer.WriteStartArray("images");
                foreach (var item in images)
                {
                    WriteImage(writer, item.Image, item.State);
                    writer.WriteString("reference", item.Reference);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteBoolean("approved", approved);
            }), result.GetValue(report));
            if (!approved)
                Console.Error.WriteLine("Nothing was approved because some approved images differ. Review them and pass --overwrite to replace them.");
            return approved ? ExitCodes.Success : ExitCodes.Failed;
        });
        return command;
    }

    private static void WriteImage(Utf8JsonWriter writer, CapturedImage image, string status)
    {
        writer.WriteStartObject();
        writer.WriteString("scenario", image.Scenario);
        writer.WriteString("checkpoint", image.Checkpoint);
        writer.WriteString("profile", image.ProfileKey);
        writer.WriteString("status", status);
    }

    private static void WriteIssues(Utf8JsonWriter writer, IReadOnlyList<InspectionIssue> issues)
    {
        writer.WriteStartArray("issues");
        foreach (var issue in issues)
        {
            writer.WriteStartObject();
            writer.WriteString("code", issue.Code);
            writer.WriteString("message", issue.Message);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static string ToJson(string kind, Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", 1);
            writer.WriteString("kind", kind);
            write(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
