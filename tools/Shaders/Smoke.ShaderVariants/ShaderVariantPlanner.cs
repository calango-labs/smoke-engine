using System.Numerics;
using System.Text.Json;

namespace Smoke.ShaderVariants;

public enum ShaderCompilerKind
{
    Glsl,
    Slang
}

public readonly record struct PlannedShaderVariant(
    string ShaderName,
    string SourcePath,
    string Stage,
    string EntryPoint,
    string OutputFileName,
    ulong FeatureMask,
    string[] Defines,
    ShaderCompilerKind CompilerKind,
    string[] CompilerArguments);

public sealed record PlannedShaderBatch(
    string ManifestPath,
    string BaseDirectory,
    PlannedShaderVariant[] Variants);

public static class ShaderVariantPlanner
{
    public static ShaderVariantManifest LoadManifest(string manifestPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
        var fullPath = Path.GetFullPath(manifestPath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Shader variant manifest not found: '{fullPath}'.", fullPath);

        var json = File.ReadAllText(fullPath);
        return JsonSerializer.Deserialize(json, ShaderVariantJsonContext.Default.ShaderVariantManifest)
            ?? throw new InvalidDataException($"Shader variant manifest '{fullPath}' deserialized to null.");
    }

    public static PlannedShaderBatch PlanFromFile(string manifestPath)
    {
        var fullPath = Path.GetFullPath(manifestPath);
        var manifest = LoadManifest(fullPath);
        return Plan(manifest, Path.GetDirectoryName(fullPath)!, fullPath);
    }

    public static PlannedShaderBatch Plan(ShaderVariantManifest manifest, string baseDirectory, string manifestPath = "")
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);

        var compilerMode = NormalizeCompilerMode(manifest.Compiler);
        if (manifest.Shaders is null || manifest.Shaders.Count == 0)
            throw new InvalidDataException("Shader variant manifest must declare at least one shader.");

        var planned = new List<PlannedShaderVariant>();
        var outputNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in manifest.Shaders)
        {
            if (entry is null)
                throw new InvalidDataException("Shader entry must not be null.");
            ValidateShaderName(entry.Name);
            if (string.IsNullOrWhiteSpace(entry.Source))
                throw new InvalidDataException($"Shader '{entry.Name}' must specify a source path.");
            if (entry.MaxVariants <= 0)
                throw new InvalidDataException($"Shader '{entry.Name}' maxVariants must be positive.");
            entry.Features ??= [];
            if (entry.Features.Count > 64)
                throw new InvalidDataException($"Shader '{entry.Name}' exceeds the 64-feature limit.");

            var stage = NormalizeStage(entry.Stage, entry.Name);
            var stageExt = StageToExtension(stage);
            var entryPoint = string.IsNullOrWhiteSpace(entry.EntryPoint) ? "main" : entry.EntryPoint.Trim();
            var sourcePath = Path.GetFullPath(entry.Source, baseDirectory);
            var compilerKind = ResolveCompilerKind(compilerMode, sourcePath, entry.Name);

            var featureCount = entry.Features.Count;
            var nameToIndex = new Dictionary<string, int>(featureCount, StringComparer.Ordinal);
            var seenDefines = new HashSet<string>(featureCount, StringComparer.Ordinal);
            var definesByBit = new string[featureCount];
            var namesByBit = new string[featureCount];
            for (var i = 0; i < featureCount; i++)
            {
                var spec = entry.Features[i]
                    ?? throw new InvalidDataException($"Shader '{entry.Name}' feature {i} must not be null.");
                if (string.IsNullOrWhiteSpace(spec.Name))
                    throw new InvalidDataException($"Shader '{entry.Name}' feature {i} must have a non-empty name.");
                if (!nameToIndex.TryAdd(spec.Name, i))
                    throw new InvalidDataException($"Shader '{entry.Name}' declares duplicate feature '{spec.Name}'.");
                var define = string.IsNullOrWhiteSpace(spec.Define) ? spec.Name : spec.Define.Trim();
                ValidateDefineIdentifier(define, entry.Name, spec.Name);
                if (!seenDefines.Add(define))
                    throw new InvalidDataException($"Shader '{entry.Name}' declares duplicate preprocessor define '{define}'.");
                namesByBit[i] = spec.Name;
                definesByBit[i] = define;
            }

            var requiredMasks = new ulong[featureCount];
            var conflictMasks = new ulong[featureCount];
            for (var i = 0; i < featureCount; i++)
            {
                var spec = entry.Features[i];
                var selfBit = 1UL << i;
                if (spec.Requires is not null)
                {
                    foreach (var req in spec.Requires)
                    {
                        if (string.IsNullOrWhiteSpace(req) || !nameToIndex.TryGetValue(req, out var reqIdx))
                            throw new InvalidDataException($"Shader '{entry.Name}' feature '{spec.Name}' requires unknown feature '{req}'.");
                        requiredMasks[i] |= 1UL << reqIdx;
                    }
                }
                if (spec.Conflicts is not null)
                {
                    foreach (var conflict in spec.Conflicts)
                    {
                        if (string.IsNullOrWhiteSpace(conflict) || !nameToIndex.TryGetValue(conflict, out var conflictIdx))
                            throw new InvalidDataException($"Shader '{entry.Name}' feature '{spec.Name}' conflicts with unknown feature '{conflict}'.");
                        if (conflictIdx == i)
                            throw new InvalidDataException($"Shader '{entry.Name}' feature '{spec.Name}' cannot conflict with itself.");
                        conflictMasks[i] |= 1UL << conflictIdx;
                        conflictMasks[conflictIdx] |= selfBit;
                    }
                }
            }

            // Detect cycles and compute transitive requirement closures.
            var closures = new ulong[featureCount];
            var state = new byte[featureCount];
            for (var i = 0; i < featureCount; i++)
                closures[i] = ComputeClosure(i, entry.Name, namesByBit, requiredMasks, closures, state);

            // Validate every single feature is satisfiable on its own.
            for (var i = 0; i < featureCount; i++)
            {
                if (HasConflict(closures[i], conflictMasks))
                    throw new InvalidDataException($"Shader '{entry.Name}' feature '{namesByBit[i]}' has conflicting transitive requirements.");
            }

            // Expand all valid combinations in canonical sorted order.
            var validMasks = new SortedSet<ulong>();
            ExpandValidMasks(0, 0UL, 0UL, featureCount, closures, conflictMasks, entry.MaxVariants, entry.Name, validMasks);

            foreach (var mask in validMasks)
            {
                var suffix = FormatSuffix(mask, namesByBit);
                var outputFileName = $"{entry.Name}{suffix}.{stageExt}.spv";
                if (Path.GetFileName(outputFileName) != outputFileName)
                    throw new InvalidDataException($"Shader '{entry.Name}' produced an invalid output filename '{outputFileName}'.");
                if (!outputNames.Add(outputFileName))
                    throw new InvalidDataException($"Duplicate variant output filename '{outputFileName}'.");

                var defines = CollectDefines(mask, definesByBit);
                var args = BuildCompilerArguments(compilerKind, stage, entryPoint, sourcePath, outputFileName, defines);
                planned.Add(new PlannedShaderVariant(
                    entry.Name,
                    sourcePath,
                    stage,
                    entryPoint,
                    outputFileName,
                    mask,
                    defines,
                    compilerKind,
                    args));
            }
        }

        return new PlannedShaderBatch(manifestPath, baseDirectory, [.. planned]);
    }

    private static void ExpandValidMasks(
        int bitIndex,
        ulong currentMask,
        ulong forbiddenMask,
        int featureCount,
        ulong[] closures,
        ulong[] conflictMasks,
        int maxVariants,
        string shaderName,
        SortedSet<ulong> validMasks)
    {
        if (bitIndex == featureCount)
        {
            if (validMasks.Add(currentMask) && validMasks.Count > maxVariants)
                throw new InvalidDataException($"Shader '{shaderName}' exceeds maxVariants ({maxVariants}).");
            return;
        }

        var bit = 1UL << bitIndex;
        if ((currentMask & bit) != 0)
        {
            // Already enabled by an earlier feature's transitive closure; do not explore a duplicate branch.
            ExpandValidMasks(bitIndex + 1, currentMask, forbiddenMask, featureCount, closures, conflictMasks, maxVariants, shaderName, validMasks);
            return;
        }

        // Branch 0: feature disabled (forbid later features from transitively enabling it in this branch).
        ExpandValidMasks(bitIndex + 1, currentMask, forbiddenMask | bit, featureCount, closures, conflictMasks, maxVariants, shaderName, validMasks);

        // Branch 1: feature enabled together with its transitive closure (skip if any dependency was forbidden or conflicts).
        var closure = closures[bitIndex];
        if ((closure & forbiddenMask) != 0)
            return;
        var withFeature = currentMask | closure;
        if (!HasConflict(withFeature, conflictMasks))
            ExpandValidMasks(bitIndex + 1, withFeature, forbiddenMask, featureCount, closures, conflictMasks, maxVariants, shaderName, validMasks);
    }

    private static void ValidateShaderName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidDataException("Shader entry name must not be empty.");
        if (name is "." or ".." || name.IndexOfAny(['/', '\\', ':']) >= 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException($"Shader entry name '{name}' must be a valid single filename segment without path separators.");
    }

    private static void ValidateDefineIdentifier(string define, string shaderName, string featureName)
    {
        var first = define[0];
        if (!(char.IsAsciiLetter(first) || first == '_'))
            throw new InvalidDataException($"Shader '{shaderName}' feature '{featureName}' define '{define}' is not a valid preprocessor identifier.");
        for (var i = 1; i < define.Length; i++)
        {
            var ch = define[i];
            if (!(char.IsAsciiLetterOrDigit(ch) || ch == '_'))
                throw new InvalidDataException($"Shader '{shaderName}' feature '{featureName}' define '{define}' is not a valid preprocessor identifier.");
        }
    }

    private static ulong ComputeClosure(
        int bitIndex,
        string shaderName,
        string[] namesByBit,
        ulong[] requiredMasks,
        ulong[] closures,
        byte[] state)
    {
        if (state[bitIndex] == 2)
            return closures[bitIndex];
        if (state[bitIndex] == 1)
            throw new InvalidDataException($"Shader '{shaderName}' has a cyclic feature dependency involving '{namesByBit[bitIndex]}'.");

        state[bitIndex] = 1;
        var closure = 1UL << bitIndex;
        var req = requiredMasks[bitIndex] & ~(1UL << bitIndex);
        while (req != 0)
        {
            var dep = BitOperations.TrailingZeroCount(req);
            closure |= ComputeClosure(dep, shaderName, namesByBit, requiredMasks, closures, state);
            req &= req - 1UL;
        }
        state[bitIndex] = 2;
        closures[bitIndex] = closure;
        return closure;
    }

    private static bool HasConflict(ulong mask, ulong[] conflictMasks)
    {
        var remaining = mask;
        while (remaining != 0)
        {
            var bit = BitOperations.TrailingZeroCount(remaining);
            if ((conflictMasks[bit] & mask) != 0)
                return true;
            remaining &= remaining - 1UL;
        }
        return false;
    }

    private static string FormatSuffix(ulong mask, string[] namesByBit)
    {
        if (mask == 0)
            return string.Empty;
        var parts = new List<string>();
        var remaining = mask;
        while (remaining != 0)
        {
            var bit = BitOperations.TrailingZeroCount(remaining);
            parts.Add(SanitizeSegment(namesByBit[bit]));
            remaining &= remaining - 1UL;
        }
        return "." + string.Join('.', parts);
    }

    private static string SanitizeSegment(string value)
    {
        Span<char> buffer = value.Length <= 128 ? stackalloc char[value.Length] : new char[value.Length];
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            buffer[i] = char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' ? char.ToLowerInvariant(ch) : '_';
        }
        return new string(buffer);
    }

    private static string[] CollectDefines(ulong mask, string[] definesByBit)
    {
        if (mask == 0)
            return [];
        var list = new List<string>(BitOperations.PopCount(mask));
        var remaining = mask;
        while (remaining != 0)
        {
            var bit = BitOperations.TrailingZeroCount(remaining);
            list.Add(definesByBit[bit]);
            remaining &= remaining - 1UL;
        }
        return [.. list];
    }

    public static string[] BuildCompilerArguments(
        ShaderCompilerKind compilerKind,
        string stage,
        string entryPoint,
        string sourcePath,
        string outputPath,
        ReadOnlySpan<string> defines)
    {
        var args = new List<string>(defines.Length + 10);
        if (compilerKind == ShaderCompilerKind.Slang)
        {
            args.Add(sourcePath);
            args.Add("-target");
            args.Add("spirv");
            args.Add("-stage");
            args.Add(stage);
            args.Add("-entry");
            args.Add(entryPoint);
            args.Add("-fvk-use-entrypoint-name");
            foreach (var def in defines)
                args.Add($"-D{def}=1");
            args.Add("-o");
            args.Add(outputPath);
        }
        else
        {
            args.Add($"-fshader-stage={stage}");
            if (!string.Equals(entryPoint, "main", StringComparison.Ordinal))
                args.Add($"-fentry-point={entryPoint}");
            foreach (var def in defines)
                args.Add($"-D{def}=1");
            args.Add(sourcePath);
            args.Add("-o");
            args.Add(outputPath);
        }
        return [.. args];
    }

    private static string NormalizeCompilerMode(string? compiler) =>
        (string.IsNullOrWhiteSpace(compiler) ? "auto" : compiler.Trim().ToLowerInvariant()) switch
        {
            "auto" => "auto",
            "slang" => "slang",
            "glsl" => "glsl",
            var other => throw new InvalidDataException($"Unsupported compiler mode '{other}'. Expected 'auto', 'slang', or 'glsl'.")
        };

    private static string NormalizeStage(string? stage, string shaderName) =>
        (string.IsNullOrWhiteSpace(stage) ? string.Empty : stage.Trim().ToLowerInvariant()) switch
        {
            "vertex" or "vert" => "vertex",
            "fragment" or "frag" => "fragment",
            "compute" or "comp" => "compute",
            var other => throw new InvalidDataException($"Shader '{shaderName}' has unsupported stage '{other}'.")
        };

    private static string StageToExtension(string stage) => stage switch
    {
        "vertex" => "vert",
        "fragment" => "frag",
        "compute" => "comp",
        _ => throw new InvalidDataException($"Unsupported stage '{stage}'.")
    };

    private static ShaderCompilerKind ResolveCompilerKind(string mode, string sourcePath, string shaderName) => mode switch
    {
        "slang" => ShaderCompilerKind.Slang,
        "glsl" => ShaderCompilerKind.Glsl,
        _ => Path.GetExtension(sourcePath).ToLowerInvariant() switch
        {
            ".slang" => ShaderCompilerKind.Slang,
            ".vert" or ".frag" or ".comp" or ".glsl" => ShaderCompilerKind.Glsl,
            var ext => throw new InvalidDataException($"Shader '{shaderName}' has unrecognized extension '{ext}' for auto compiler mode.")
        }
    };
}
