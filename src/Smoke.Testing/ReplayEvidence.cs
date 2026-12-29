using System.Text.Json;

namespace Smoke.Testing;

internal sealed class ReplayEvidence
{
    private readonly List<(string Path, string Checkpoint, byte[] Bytes)> _attachments = [];
    private int _bytes;
    private readonly List<(string Checkpoint, string Extension, string Message)> _errors = [];

    internal static void CheckPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        for (string? part = Path.GetFullPath(path); part != null; part = Path.GetDirectoryName(part))
        {
            try
            {
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Replay artifacts cannot use symbolic links or junctions.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    internal void Capture<TGame>(ReplayScenario<TGame> scenario, GameTestSession<TGame> session,
        string checkpoint) where TGame : Game
    {
        void Add(Func<GameTestSession<TGame>, string, byte[]>? capture, string extension)
        {
            if (capture == null)
                return;
            // Bound failed attempts too, even when a provider always throws.
            var attempts = _attachments.Count + _errors.Count;
            if (attempts >= 1024)
            {
                if (attempts == 1024)
                    _errors.Add((checkpoint, extension, "Attachment attempt limit reached. Remaining captures skipped."));
                return;
            }
            try
            {
                var bytes = capture(session, checkpoint);
                if (bytes.Length > SimulationReplay.ByteLimit - _bytes)
                    throw new InvalidDataException("Attachment budget exceeded.");
                _bytes += bytes.Length;
                _attachments.Add(($"checkpoint-{_attachments.Count:D4}.{extension}", checkpoint, bytes));
            }
            catch (Exception ex)
            {
                _errors.Add((checkpoint, extension, ex.Message));
            }
        }
        Add(scenario.Inspect, "inspection.json");
        Add(scenario.CapturePng, "png");
    }

    internal async Task WriteAsync(string directory, SimulationReplay replay, SimulationReport report,
        ReplayDifference? difference, CancellationToken ct)
    {
        var folder = Path.GetDirectoryName(SimulationArtifactPath.Resolve(directory, report.Scenario, report.Checkpoint))!;
        CheckPath(folder);
        Directory.CreateDirectory(folder);
        async Task Write(string name, byte[] bytes)
        {
            var path = Path.Combine(folder, name);
            CheckPath(path);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await output.WriteAsync(bytes, ct);
        }

        await Write("simulation.json", System.Text.Encoding.UTF8.GetBytes(report.ToJsonString()));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(replay.Data, ReplayJson.Default.ReplayData);
        if (bytes.Length > SimulationReplay.ByteLimit)
            throw new InvalidDataException("Replay exceeds 64 MiB.");
        await Write("replay.json", bytes);
        if (difference != null)
            await Write("divergence.json", JsonSerializer.SerializeToUtf8Bytes(difference, ReplayJson.Default.ReplayDifference));
        foreach (var item in _attachments)
            await Write(item.Path, item.Bytes);

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new() { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WriteNumber("replayVersion", replay.Data.Version);
            writer.WriteNumber("divergenceVersion", 1);
            writer.WriteNumber("simulationVersion", report.SchemaVersion);
            writer.WriteString("scenario", report.Scenario);
            writer.WriteString("checkpoint", report.Checkpoint);
            writer.WriteString("contentVersion", replay.Setup.ContentVersion);
            writer.WriteBoolean("complete", replay.Complete);
            writer.WriteString("incompleteReason", replay.Complete ? null : "recording budget exhausted");
            writer.WriteString("terminalEvent", replay.Data.Events.LastOrDefault()?.Kind);
            writer.WriteBoolean("requiresHandler", replay.Data.Events.Any(e => e.Kind == "external"));
            writer.WriteString("uncontrolledDependency", replay.Setup.UncontrolledDependency);
            writer.WriteString("status", report.Status.ToString());
            writer.WriteString("failure", report.FirstDivergence?.Message);
            writer.WriteString("attachmentError", _errors.Count == 0 ? null : _errors[0].Message);
            writer.WriteStartArray("attachmentErrors");
            foreach (var error in _errors)
            {
                writer.WriteStartObject();
                writer.WriteString("checkpoint", error.Checkpoint);
                writer.WriteString("extension", error.Extension);
                writer.WriteString("message", error.Message);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartArray("files");
            writer.WriteStringValue("simulation.json");
            writer.WriteStringValue("replay.json");
            if (difference != null)
                writer.WriteStringValue("divergence.json");
            foreach (var item in _attachments)
                writer.WriteStringValue(item.Path);
            writer.WriteEndArray();
            writer.WriteStartArray("missing");
            if (difference == null)
                writer.WriteStringValue("divergence");
            if (!_attachments.Any(a => a.Path.EndsWith(".json", StringComparison.Ordinal)))
                writer.WriteStringValue("inspection");
            if (!_attachments.Any(a => a.Path.EndsWith(".png", StringComparison.Ordinal)))
                writer.WriteStringValue("visual");
            writer.WriteEndArray();
            writer.WriteStartObject("checkpoints");
            foreach (var item in _attachments)
                writer.WriteString(item.Path, item.Checkpoint);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        await Write("manifest.json", buffer.ToArray());
    }
}
