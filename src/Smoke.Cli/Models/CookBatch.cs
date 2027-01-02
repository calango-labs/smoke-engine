using Smoke.Assets;
using Smoke.Assets.Gltf;
using Smoke.Core;
using System.Collections.Concurrent;
using System.CommandLine;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using static Smoke.Cli.CommandLine;

namespace Smoke.Cli.Models;

/// <summary>Cooks one or more GLB files in parallel and skips those whose sources, options and output did not change.</summary>
internal sealed class CookBatch
{
    /// <summary>Lies beside the cooked files and holds what made them.</summary>
    public const string RecordsFileName = ".smoke-cook.json";

    private readonly string _extension;
    private readonly Argument<string[]> _input = new("input")
    {
        Description = "Source .glb files, or folders to cook every .glb directly inside them",
        Arity = ArgumentArity.OneOrMore
    };
    private readonly Option<string> _output;
    private readonly Option<bool> _force = new("--force") { Description = "Cook files that did not change too" };
    private readonly Option<string?> _report = new("--report") { Description = "Also write the JSON report to this file" };

    /// <summary>Returns every file besides the GLB that the cook reads. It can include files that do not exist.</summary>
    public Func<string, IEnumerable<string>> GetOtherSources { get; init; } = static _ => [];

    public CookBatch(string extension)
    {
        _extension = extension;
        _output = new("--out")
        {
            Description = $"Cooked {extension} file, or the folder for the cooked files, which keep the names of their sources",
            Required = true
        };
    }

    public void AddTo(Command command)
    {
        command.Add(_input);
        command.Add(_output);
        command.Add(_force);
        command.Add(_report);
    }

    /// <param name="result">The parsed command line.</param>
    /// <param name="options">Everything besides the sources that changes the output.</param>
    /// <param name="cook">Cooks a source into a target and returns its summary.</param>
    public async Task<int> RunAsync(ParseResult result, string options, Func<string, string, CancellationToken, Task<JsonElement>> cook,
        CancellationToken cancellationToken)
    {
        var jobs = ResolveJobs(result.GetRequiredValue(_input), result.GetRequiredValue(_output));
        var force = result.GetValue(_force);
        var records = jobs.Select(static job => Path.GetDirectoryName(job.Target)!).Distinct().ToDictionary(static folder => folder, ReadRecords);
        var made = new ConcurrentDictionary<string, CookRecord>();
        var files = new CookedFileReport[jobs.Length];
        var exitCode = ExitCodes.Success;
        // Large textures and their compression need memory, and the compression already uses every core.
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8), CancellationToken = cancellationToken };
        try
        {
            await Parallel.ForAsync(0, jobs.Length, parallel, async (index, token) =>
            {
                var (source, target) = jobs[index];
                try
                {
                    var key = ComputeKey(source, options);
                    if (!force && records[Path.GetDirectoryName(target)!].TryGetValue(Path.GetFileName(target), out var record) &&
                        record.Key == key && File.Exists(target) && record.OutputHash == HashFile(target))
                    {
                        files[index] = new(source, target, "unchanged", record.Summary, null);
                        return;
                    }
                    var summary = await cook(source, target, token).ConfigureAwait(false);
                    made[target] = new(key, HashFile(target), summary);
                    files[index] = new(source, target, "cooked", summary, null);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var code = ExitCodes.For(ex);
                    lock (files)
                    {
                        // Different failures have no single cause to report.
                        exitCode = exitCode == ExitCodes.Success || exitCode == code ? code : ExitCodes.Failed;
                        Console.Error.WriteLine($"{source}: {ex.Message}");
                    }
                    files[index] = new(source, target, code == ExitCodes.Unsupported ? "unsupported" : "failed", null, ex.Message);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            // Also after a cancellation, so that finished files are not cooked again.
            foreach (var group in made.GroupBy(static item => Path.GetDirectoryName(item.Key)!))
                await WriteRecordsAsync(group.Key, group).ConfigureAwait(false);
        }
        WriteOutput(JsonSerializer.Serialize(new CookReport(files), CookJsonContext.Default.CookReport), result.GetValue(_report));
        return exitCode;
    }

    private (string Source, string Target)[] ResolveJobs(string[] inputs, string output)
    {
        var sources = new List<string>();
        foreach (var input in inputs)
        {
            if (Directory.Exists(input))
            {
                var found = Directory.GetFiles(input, "*.glb");
                if (found.Length == 0)
                    throw new ArgumentException($"The folder '{input}' has no .glb files.");
                sources.AddRange(found.Order(StringComparer.Ordinal));
            }
            else if (Path.GetExtension(input).Equals(".glb", StringComparison.OrdinalIgnoreCase))
            {
                sources.Add(input);
            }
            else
            {
                throw new ArgumentException($"'{input}' is neither a .glb file nor a folder.");
            }
        }

        output = Path.GetFullPath(output);
        var isCookedFile = Path.GetExtension(output).Equals(_extension, StringComparison.OrdinalIgnoreCase);
        if (inputs.Length == 1 && !Directory.Exists(inputs[0]) && Path.HasExtension(output) && !Directory.Exists(output))
        {
            // Games choose the loader by extension.
            return isCookedFile
                ? [(sources[0], output)]
                : throw new ArgumentException($"The output '{output}' must have the extension {_extension} or be a folder.");
        }
        if (isCookedFile)
            throw new ArgumentException($"The output '{output}' must be a folder to hold several cooked files.");

        var jobs = sources.Select(source => (source, Path.Combine(output, Path.GetFileNameWithoutExtension(source) + _extension))).ToArray();
        if (jobs.GroupBy(static job => job.Item2, StringComparer.OrdinalIgnoreCase).FirstOrDefault(static group => group.Count() > 1) is { } clash)
            throw new ArgumentException($"{string.Join(" and ", clash.Select(static job => $"'{job.source}'"))} would be cooked into the same file.");
        return jobs;
    }

    private string ComputeKey(string source, string options)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(options);
        // A changed engine can cook the same sources differently.
        foreach (var type in new[] { typeof(CookBatch), typeof(StaticModelAuthoring), typeof(StaticModelAsset), typeof(Graphics.Abstractions.MeshData), typeof(Animation.AnimationClip) })
            Append(type.Module.ModuleVersionId.ToString());
        if (!File.Exists(source))
            throw new FileNotFoundException($"The source '{source}' does not exist.", source);
        foreach (var file in GetOtherSources(source).Prepend(source))
            Append(File.Exists(file) ? HashFile(file) : "missing");
        return Convert.ToHexStringLower(hash.GetHashAndReset());

        void Append(string text) => hash.AppendData(Encoding.UTF8.GetBytes(text + "\n"));
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static Dictionary<string, CookRecord> ReadRecords(string folder)
    {
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllBytes(Path.Combine(folder, RecordsFileName)), CookJsonContext.Default.DictionaryStringCookRecord) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Without records everything is cooked again.
            return [];
        }
    }

    private static async Task WriteRecordsAsync(string folder, IEnumerable<KeyValuePair<string, CookRecord>> made)
    {
        // Read again, because another command may have cooked into the folder meanwhile. A lost record only costs one more cook.
        var records = new SortedDictionary<string, CookRecord>(ReadRecords(folder), StringComparer.Ordinal);
        foreach (var (target, record) in made)
            records[Path.GetFileName(target)] = record;
        foreach (var name in records.Keys.Where(name => !File.Exists(Path.Combine(folder, name))).ToArray())
            records.Remove(name);
        await AtomicFile.ReplaceAsync(Path.Combine(folder, RecordsFileName), (stream, token) =>
            JsonSerializer.SerializeAsync(stream, new Dictionary<string, CookRecord>(records), CookJsonContext.Default.DictionaryStringCookRecord, token)).ConfigureAwait(false);
    }
}

internal sealed record CookRecord(string Key, string OutputHash, JsonElement Summary);

internal sealed record CookReport(CookedFileReport[] Files);

/// <param name="Status">cooked, unchanged, failed or unsupported.</param>
internal sealed record CookedFileReport(string Source, string Output, string Status, JsonElement? Summary, string? Error);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CookReport))]
[JsonSerializable(typeof(Dictionary<string, CookRecord>))]
internal sealed partial class CookJsonContext : JsonSerializerContext;
