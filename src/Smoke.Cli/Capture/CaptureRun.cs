using Smoke.Inspection;
using Smoke.Inspection.Visual;
using System.Text.Json;

namespace Smoke.Cli;

/// <summary>A report found at <c>&lt;scenario&gt;/&lt;checkpoint&gt;/&lt;kind&gt;/&lt;kind&gt;.json</c>.</summary>
internal sealed record CaptureReport(string Path, string RelativePath, string CheckpointDirectory, string Kind, ReportValidationResult Validation);

/// <summary>An image captured by a game test, with the settings that its test used to compare it.</summary>
internal sealed record CapturedImage(string Scenario, string Checkpoint, string ProfileKey, string ActualPath, VisualComparisonOptions Options)
{
    public string GetReferencePath(string references) => VisualReferenceStore.GetReferencePath(references, Scenario, Checkpoint, ProfileKey);
}

/// <summary>Finds the reports that game tests wrote into a run directory or any folder inside it.</summary>
internal static class CaptureRun
{
    private static readonly string[] Kinds = ["inspection", "simulation", "spatial", "visual"];

    public static List<CaptureReport> FindReports(string run)
    {
        var root = System.IO.Path.GetFullPath(run);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Run directory '{root}' does not exist.");

        var reports = new List<CaptureReport>();
        foreach (var path in Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var kind = System.IO.Path.GetFileNameWithoutExtension(path);
            var folder = System.IO.Path.GetDirectoryName(path)!;
            if (!Kinds.Contains(kind) || System.IO.Path.GetFileName(folder) != kind)
                continue;

            var relative = System.IO.Path.GetRelativePath(root, path).Replace('\\', '/');
            reports.Add(new CaptureReport(path, relative, System.IO.Path.GetDirectoryName(folder)!, kind, InspectionReportValidator.ValidateFile(path, kind)));
        }
        return reports.Count > 0 ? reports : throw new InvalidDataException($"No capture reports found in '{root}'.");
    }

    public static List<CapturedImage> FindImages(string run)
    {
        var images = new List<CapturedImage>();
        foreach (var report in FindReports(run).Where(static report => report.Kind == "visual"))
        {
            if (!report.Validation.Passed)
                throw new InvalidDataException($"{report.RelativePath}: {report.Validation.Issues[0].Message}");
            images.Add(ReadImage(report));
        }

        if (images.Count == 0)
            throw new InvalidDataException($"No visual reports found in '{System.IO.Path.GetFullPath(run)}'.");
        var repeated = images.GroupBy(static image => (image.Scenario, image.Checkpoint, image.ProfileKey)).FirstOrDefault(static group => group.Count() > 1);
        if (repeated is not null)
            throw new InvalidDataException($"The run has more than one image for {repeated.Key.Scenario}/{repeated.Key.Checkpoint}/{repeated.Key.ProfileKey}. Pass the folder of a single run.");
        return images;
    }

    private static CapturedImage ReadImage(CaptureReport report)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(report.Path));
            var root = document.RootElement;
            var tolerances = root.GetProperty("tolerances");
            return new CapturedImage(
                report.Validation.Envelope!.Scenario,
                report.Validation.Envelope.Checkpoint,
                root.GetProperty("reference").GetProperty("profileKey").GetString()!,
                System.IO.Path.Combine(System.IO.Path.GetDirectoryName(report.Path)!, "actual.png"),
                new VisualComparisonOptions
                {
                    ChannelTolerance = tolerances.GetProperty("channelTolerance").GetInt32(),
                    MaxDivergentFraction = tolerances.GetProperty("maxDivergentFraction").GetDouble(),
                    AlphaMode = Enum.Parse<VisualAlphaComparisonMode>(tolerances.GetProperty("alphaMode").GetString()!),
                    Masks = [.. tolerances.GetProperty("masks").EnumerateArray().Select(static mask => new VisualMaskRectangle(
                        mask.GetProperty("x").GetInt32(),
                        mask.GetProperty("y").GetInt32(),
                        mask.GetProperty("width").GetInt32(),
                        mask.GetProperty("height").GetInt32(),
                        mask.GetProperty("reason").GetString()!))]
                });
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException)
        {
            throw new InvalidDataException($"{report.RelativePath} has no usable image, reference or tolerances: {ex.Message}", ex);
        }
    }
}
