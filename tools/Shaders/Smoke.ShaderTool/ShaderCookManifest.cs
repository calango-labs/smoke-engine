using Smoke.Core;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Smoke.AssetTool;

internal static class ShaderCookManifest
{
    public const string DirectoryPath = "src/Smoke.Graphics.Vulkan/Shaders";
    private const string FileName = "compiled-shaders.sha256";
    private static readonly string[] VertexVariants =
    [
        "viewport.instanced.vert", "viewport.skinned.vert", "viewport.shadow.vert",
        "viewport.shadow.instanced.vert", "viewport.shadow.skinned.vert", "viewport.shadow.mask.vert",
        "viewport.shadow.mask.instanced.vert", "viewport.shadow.mask.skinned.vert"
    ];

    public static int Write(string root)
    {
        var directory = Path.Combine(root, DirectoryPath);
        AtomicFile.ReplaceAsync(Path.Combine(directory, FileName), async (stream, token) =>
        {
            await using var writer = new StreamWriter(stream, leaveOpen: true) { NewLine = "\n" };
            foreach (var (source, output) in Pairs(directory))
                await writer.WriteLineAsync(Entry(source, output).AsMemory(), token);
        }).GetAwaiter().GetResult();
        return 0;
    }

    public static void Validate(string root, Action<string, string?, string> error)
    {
        var directory = Path.Combine(root, DirectoryPath);
        var path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
        {
            error(path, null, "Missing shader fingerprint manifest. Run the shader compiler workflow.");
            return;
        }
        var expected = File.ReadAllLines(path).ToHashSet(StringComparer.Ordinal);
        Span<byte> header = stackalloc byte[20];
        foreach (var (source, output) in Pairs(directory))
        {
            if (!File.Exists(output))
            {
                error(source, null, $"Missing '{Path.GetFileName(output)}'.");
                continue;
            }
            using var binary = File.OpenRead(output);
            if (binary.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length ||
                binary.Length % 4 != 0 || BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x07230203)
                error(output, null, "Invalid SPIR-V header.");
            if (!expected.Remove(Entry(source, output)))
                error(output, null, $"SPIR-V fingerprint differs from the validated build of '{Path.GetFileName(source)}'.");
        }
        foreach (var unused in expected.Order(StringComparer.Ordinal))
            error(path, null, $"Unexpected or stale manifest entry '{unused.Split(' ')[0]}'.");
    }

    private static string Entry(string source, string output) =>
        $"{Path.GetFileName(output)} {SourceHash(source)} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(output)))}";

    internal static string SourceHash(string path) =>
        Convert.ToHexString(HashSourceTree(Path.GetFullPath(path), new HashSet<string>(StringComparer.Ordinal)));

    // Hash every quoted include, even in conditional branches, so all variants stay current.
    private static byte[] HashSourceTree(string path, HashSet<string> active)
    {
        if (!active.Add(path))
            throw new InvalidDataException($"Cyclic shader include at '{path}'.");

        var source = File.ReadAllText(path).ReplaceLineEndings("\n");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(source));
        foreach (var line in source.AsSpan().EnumerateLines())
        {
            var directive = line.TrimStart();
            if (!directive.StartsWith("#"))
                continue;
            directive = directive[1..].TrimStart();
            if (!directive.StartsWith("include", StringComparison.Ordinal))
                continue;
            var argument = directive["include".Length..].TrimStart();
            var end = argument.Length > 1 ? argument[1..].IndexOf('"') : -1;
            if (end <= 0 || argument[0] != '"')
                throw new InvalidDataException($"Expected a quoted include in '{path}'.");
            var child = Path.GetFullPath(argument.Slice(1, end).ToString(), Path.GetDirectoryName(path)!);
            hash.AppendData(HashSourceTree(child, active));
        }
        active.Remove(path);
        return hash.GetHashAndReset();
    }

    private static IEnumerable<(string Source, string Output)> Pairs(string directory)
    {
        foreach (var source in Directory.EnumerateFiles(directory).Order(StringComparer.Ordinal))
        {
            if (Path.GetExtension(source) is ".vert" or ".frag" or ".comp")
                yield return (source, source + ".spv");
        }
        yield return (Path.Combine(directory, "viewport.frag"), Path.Combine(directory, "viewport.simple.frag.spv"));
        yield return (Path.Combine(directory, "clouds_march.comp"), Path.Combine(directory, "clouds_shadow.comp.spv"));
        yield return (Path.Combine(directory, "grass_field.vert"), Path.Combine(directory, "grass_field.shadow.vert.spv"));
        foreach (var variant in VertexVariants)
            yield return (Path.Combine(directory, "viewport.vert"), Path.Combine(directory, variant + ".spv"));
    }
}
