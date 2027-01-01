#!/usr/bin/env dotnet
#:project ../../src/Smoke.Core/Smoke.Core.csproj
#:include ShaderCookManifest.cs

using Smoke.Shaders;
using System.Diagnostics;

if (args.Length is < 1 or > 2 || args[0] is not ("compile" or "verify"))
{
    Console.Error.WriteLine("Usage: ShaderTool.cs <compile|verify> [repository-root]");
    return 2;
}

try
{
    var root = Path.GetFullPath(args.Length == 2 ? args[1] : ".");
    if (args[0] == "compile")
        Compile(root);

    var valid = true;
    ShaderCookManifest.Validate(root, (file, _, message) =>
    {
        Console.Error.WriteLine($"{file}: {message}");
        valid = false;
    });
    return valid ? 0 : 1;
}
catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
    or System.ComponentModel.Win32Exception or TimeoutException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static void Compile(string root)
{
    var glslc = FindTool("glslc");
    var compiler = glslc ?? FindTool("glslangValidator")
        ?? throw new FileNotFoundException("Install glslc or glslangValidator from the Vulkan SDK.");
    var validator = FindTool("spirv-val") ?? throw new FileNotFoundException("Install spirv-val from SPIRV-Tools.");
    var directory = Path.Combine(root, ShaderCookManifest.DirectoryPath);
    var shaders = ShaderCookManifest.Shaders(directory).ToArray();
    if (Directory.Exists(Path.Combine(root, "tools/Smoke.Graphics.Aot")))
        shaders = [.. shaders, new(Path.Combine(directory, "taa.comp"),
            Path.Combine(root, "tools/Smoke.Graphics.Aot/taa.motion.comp.spv"), "-DMOTION_READBACK")];

    // Keep the previous build intact if any compilation or validation fails.
    var staging = Directory.CreateTempSubdirectory("smoke-shaders-");
    try
    {
        foreach (var shader in shaders)
        {
            var output = Path.Combine(staging.FullName, Path.GetFileName(shader.Output));
            if (glslc != null)
                Run(compiler, ["--target-env=vulkan1.3", .. shader.Flags, shader.Source, "-o", output]);
            else
                Run(compiler, ["--quiet", "-V", "--target-env", "vulkan1.3",
                    .. shader.Flags.Select(flag => flag == "-O" ? "-Os" : flag), "-o", output, shader.Source]);
            Run(validator, ["--target-env", "vulkan1.3", output]);
        }
        foreach (var shader in shaders)
            File.Copy(Path.Combine(staging.FullName, Path.GetFileName(shader.Output)), shader.Output, overwrite: true);
        ShaderCookManifest.Write(root);
        Console.WriteLine($"Compiled and validated {shaders.Length} shaders with {compiler}.");
    }
    finally
    {
        staging.Delete(recursive: true);
    }
}

static string? FindTool(string name)
{
    IEnumerable<string> SearchPaths()
    {
        if (Environment.GetEnvironmentVariable("VULKAN_SDK") is { Length: > 0 } sdk)
            yield return Path.Combine(sdk, "bin");
        if (OperatingSystem.IsWindows() && Directory.Exists(@"C:\VulkanSDK"))
        {
            foreach (var version in Directory.EnumerateDirectories(@"C:\VulkanSDK")
                .OrderByDescending(path => Version.TryParse(Path.GetFileName(path), out var v) ? v : null))
                yield return Path.Combine(version, "Bin");
        }
        foreach (var path in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            yield return path;
    }

    var executable = OperatingSystem.IsWindows() ? name + ".exe" : name;
    return SearchPaths().Select(path => Path.Combine(path, executable)).FirstOrDefault(File.Exists);
}

static void Run(string tool, string[] arguments)
{
    var start = new ProcessStartInfo(tool) { UseShellExecute = false };
    foreach (var argument in arguments)
        start.ArgumentList.Add(argument);
    using var process = Process.Start(start) ?? throw new IOException($"Cannot start {tool}.");
    if (!process.WaitForExit(60000))
    {
        process.Kill(entireProcessTree: true);
        throw new TimeoutException($"{tool} timed out on {arguments[^1]}.");
    }
    if (process.ExitCode != 0)
        throw new InvalidDataException($"{tool} failed with exit code {process.ExitCode} on {arguments[^1]}.");
}
