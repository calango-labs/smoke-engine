using Smoke.Core;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Smoke.Shaders;

internal static class ShaderCookManifest
{
    public const string DirectoryPath = "src/Smoke.Graphics.Vulkan/Shaders";
    private const string FileName = "compiled-shaders.sha256";
    public static void Write(string root)
    {
        var directory = Path.Combine(root, DirectoryPath);
        AtomicFile.ReplaceAsync(Path.Combine(directory, FileName), async (stream, token) =>
        {
            await using var writer = new StreamWriter(stream, leaveOpen: true) { NewLine = "\n" };
            foreach (var (source, output, _) in Shaders(directory))
                await writer.WriteLineAsync(Entry(source, output).AsMemory(), token);
        }).GetAwaiter().GetResult();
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
        var entries = File.ReadAllLines(path);
        var expected = entries.ToHashSet(StringComparer.Ordinal);
        if (entries.Length != expected.Count)
            error(path, null, "Duplicate shader fingerprint.");
        Span<byte> header = stackalloc byte[20];
        foreach (var (source, output, _) in Shaders(directory))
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

    internal readonly record struct Shader(string Source, string Output, params string[] Flags);

    internal static IEnumerable<Shader> Shaders(string directory)
    {
        foreach (var source in Directory.EnumerateFiles(directory).Order(StringComparer.Ordinal))
        {
            if (Path.GetExtension(source) is ".vert" or ".frag" or ".comp")
                yield return new(source, source + ".spv", Path.GetFileName(source) is "viewport.frag" or "msdf_ui_world.vert" ? ["-O"] : []);
        }

        Shader Variant(string source, string output, params string[] flags) =>
            new(Path.Combine(directory, source), Path.Combine(directory, output + ".spv"), flags);

        yield return Variant("viewport.frag", "viewport.simple.frag", "-O", "-DSMOKE_LEAN_OPAQUE=1");
        yield return Variant("clouds_march.comp", "clouds_shadow.comp", "-DCLOUD_SHADOW");
        yield return Variant("grass_field.vert", "grass_field.shadow.vert", "-DSHADOW_PASS");
        yield return Variant("viewport.vert", "viewport.instanced.vert", "-DGPU_INSTANCING");
        yield return Variant("viewport.vert", "viewport.skinned.vert", "-DGPU_SKINNING");
        yield return Variant("viewport.vert", "viewport.shadow.vert", "-DSHADOW_PASS");
        yield return Variant("viewport.vert", "viewport.shadow.instanced.vert", "-DSHADOW_PASS", "-DGPU_INSTANCING");
        yield return Variant("viewport.vert", "viewport.shadow.skinned.vert", "-DSHADOW_PASS", "-DGPU_SKINNING");
        yield return Variant("viewport.vert", "viewport.shadow.mask.vert", "-DSHADOW_PASS", "-DSHADOW_MASK");
        yield return Variant("viewport.vert", "viewport.shadow.mask.instanced.vert", "-DSHADOW_PASS", "-DSHADOW_MASK", "-DGPU_INSTANCING");
        yield return Variant("viewport.vert", "viewport.shadow.mask.skinned.vert", "-DSHADOW_PASS", "-DSHADOW_MASK", "-DGPU_SKINNING");
    }
}
