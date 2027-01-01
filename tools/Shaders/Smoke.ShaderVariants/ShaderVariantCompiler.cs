using Smoke.Core;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Smoke.ShaderVariants;

public static class ShaderVariantCompiler
{
    public const string ManifestFileName = "variants.sha256";
    private const uint SpirvMagic = 0x07230203u;

    public static string? FindCompiler(ShaderCompilerKind kind, string? overridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
            return File.Exists(overridePath) ? Path.GetFullPath(overridePath) : null;

        var executable = kind == ShaderCompilerKind.Slang ? "slangc" : "glslc";
        var candidates = OperatingSystem.IsWindows()
            ? new[] { executable + ".exe", executable }
            : [executable];

        var vulkanSdk = Environment.GetEnvironmentVariable("VULKAN_SDK");
        if (!string.IsNullOrWhiteSpace(vulkanSdk))
        {
            var binDir = Path.Combine(vulkanSdk, "Bin");
            foreach (var name in candidates)
            {
                var path = Path.Combine(binDir, name);
                if (File.Exists(path))
                    return path;
            }
            binDir = Path.Combine(vulkanSdk, "bin");
            foreach (var name in candidates)
            {
                var path = Path.Combine(binDir, name);
                if (File.Exists(path))
                    return path;
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var directory in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                foreach (var name in candidates)
                {
                    var path = Path.Combine(directory, name);
                    if (File.Exists(path))
                        return path;
                }
            }
        }

        return null;
    }

    public static void Compile(PlannedShaderBatch batch, string outputDirectory, string? compilerOverride = null)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        var outDir = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(outDir);

        if (!string.IsNullOrWhiteSpace(compilerOverride) && batch.Variants.Length > 1)
        {
            var firstKind = batch.Variants[0].CompilerKind;
            for (var i = 1; i < batch.Variants.Length; i++)
            {
                if (batch.Variants[i].CompilerKind != firstKind)
                    throw new InvalidDataException("Cannot apply a single --compiler override to a batch containing both Slang and GLSL shaders.");
            }
        }

        var entries = new List<string>(batch.Variants.Length);
        var compilerCache = new Dictionary<ShaderCompilerKind, string>();

        foreach (var variant in batch.Variants)
        {
            if (!File.Exists(variant.SourcePath))
                throw new FileNotFoundException($"Shader source not found: '{variant.SourcePath}'.", variant.SourcePath);

            if (!compilerCache.TryGetValue(variant.CompilerKind, out var compilerPath))
            {
                compilerPath = FindCompiler(variant.CompilerKind, compilerOverride)
                    ?? throw new FileNotFoundException($"Could not find {(variant.CompilerKind == ShaderCompilerKind.Slang ? "slangc" : "glslc")}. Install the Vulkan SDK or pass the compiler path.");
                compilerCache[variant.CompilerKind] = compilerPath;
            }

            var outputPath = ResolveOutputPath(outDir, variant.OutputFileName);
            var args = ShaderVariantPlanner.BuildCompilerArguments(
                variant.CompilerKind,
                variant.Stage,
                variant.EntryPoint,
                variant.SourcePath,
                outputPath,
                variant.Defines);

            var startInfo = new ProcessStartInfo
            {
                FileName = compilerPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(variant.SourcePath) ?? batch.BaseDirectory
            };
            foreach (var arg in args)
                startInfo.ArgumentList.Add(arg);

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException($"Failed to start shader compiler '{compilerPath}'.");
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            Task.WaitAll(stdoutTask, stderrTask);
            process.WaitForExit();
            var stdout = stdoutTask.Result;
            var stderr = stderrTask.Result;

            if (process.ExitCode != 0)
                throw new ShaderCompilationException(
                    $"Shader compilation failed for '{variant.OutputFileName}' (exit {process.ExitCode}): {stderr}{stdout}");

            var spirvBytes = File.ReadAllBytes(outputPath);
            ValidateSpirv(spirvBytes, outputPath);
            entries.Add(FormatManifestEntry(variant.OutputFileName, variant.SourcePath, spirvBytes));
        }

        var manifestPath = Path.Combine(outDir, ManifestFileName);
        AtomicFile.ReplaceAsync(manifestPath, async (stream, token) =>
        {
            await using var writer = new StreamWriter(stream, leaveOpen: true) { NewLine = "\n" };
            foreach (var entry in entries)
                await writer.WriteLineAsync(entry.AsMemory(), token);
        }).GetAwaiter().GetResult();
    }

    public static void Verify(PlannedShaderBatch batch, string outputDirectory, Action<string, string> error)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        ArgumentNullException.ThrowIfNull(error);

        var outDir = Path.GetFullPath(outputDirectory);
        var manifestPath = Path.Combine(outDir, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            error(manifestPath, "Missing shader variant fingerprint manifest.");
            return;
        }

        var expected = File.ReadAllLines(manifestPath)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .ToHashSet(StringComparer.Ordinal);

        foreach (var variant in batch.Variants)
        {
            string outputPath;
            try
            {
                outputPath = ResolveOutputPath(outDir, variant.OutputFileName);
            }
            catch (InvalidDataException ex)
            {
                error(variant.OutputFileName, ex.Message);
                continue;
            }
            if (!File.Exists(outputPath))
            {
                error(outputPath, $"Missing compiled variant '{variant.OutputFileName}'.");
                continue;
            }
            if (!File.Exists(variant.SourcePath))
            {
                error(variant.SourcePath, $"Missing shader source '{variant.SourcePath}' for variant '{variant.OutputFileName}'.");
                continue;
            }

            var bytes = File.ReadAllBytes(outputPath);
            if (!IsValidSpirv(bytes))
                error(outputPath, "Invalid SPIR-V header or alignment.");

            var entry = FormatManifestEntry(variant.OutputFileName, variant.SourcePath, bytes);
            if (!expected.Remove(entry))
                error(outputPath, $"SPIR-V fingerprint differs from the validated build of '{Path.GetFileName(variant.SourcePath)}'.");
        }

        foreach (var unused in expected.Order(StringComparer.Ordinal))
            error(manifestPath, $"Unexpected or stale variant manifest entry '{unused.Split(' ')[0]}'.");
    }

    public static string SourceHash(string path)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return Convert.ToHexString(HashSourceTree(Path.GetFullPath(path), new HashSet<string>(comparer)));
    }

    private static string ResolveOutputPath(string outDir, string outputFileName)
    {
        if (string.IsNullOrWhiteSpace(outputFileName) || Path.GetFileName(outputFileName) != outputFileName)
            throw new InvalidDataException($"Invalid variant output filename '{outputFileName}'.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outDir)) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(outDir, outputFileName));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(root, comparison))
            throw new InvalidDataException($"Variant output path '{outputFileName}' escapes output directory.");
        return full;
    }

    private static string FormatManifestEntry(string outputFileName, string sourcePath, byte[] spirvBytes) =>
        $"{outputFileName} {SourceHash(sourcePath)} {Convert.ToHexString(SHA256.HashData(spirvBytes))}";

    private static void ValidateSpirv(ReadOnlySpan<byte> bytes, string outputPath)
    {
        if (!IsValidSpirv(bytes))
            throw new InvalidDataException($"Compiled output '{outputPath}' is not valid SPIR-V bytecode.");
    }

    private static bool IsValidSpirv(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 20 && (bytes.Length & 3) == 0 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == SpirvMagic;

    private static byte[] HashSourceTree(string path, HashSet<string> active)
    {
        if (!active.Add(path))
            throw new InvalidDataException($"Cyclic shader include/import at '{path}'.");

        var source = File.ReadAllText(path).ReplaceLineEndings("\n");
        var dir = Path.GetDirectoryName(path)!;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(source));

        foreach (var line in source.AsSpan().EnumerateLines())
        {
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("#"))
            {
                var directive = trimmed[1..].TrimStart();
                if (!directive.StartsWith("include", StringComparison.Ordinal))
                    continue;
                var argument = directive["include".Length..].TrimStart();
                var end = argument.Length > 1 ? argument[1..].IndexOf('"') : -1;
                if (end <= 0 || argument[0] != '"')
                    continue;
                var child = Path.GetFullPath(argument.Slice(1, end).ToString(), dir);
                if (File.Exists(child))
                    hash.AppendData(HashSourceTree(child, active));
            }
            else if (trimmed.StartsWith("import ", StringComparison.Ordinal))
            {
                var rest = trimmed["import ".Length..].Trim();
                var semi = rest.IndexOf(';');
                if (semi > 0)
                {
                    var moduleName = rest[..semi].Trim().ToString().Replace('.', Path.DirectorySeparatorChar);
                    var child = Path.GetFullPath(moduleName + ".slang", dir);
                    if (File.Exists(child))
                        hash.AppendData(HashSourceTree(child, active));
                }
            }
        }

        active.Remove(path);
        return hash.GetHashAndReset();
    }
}
