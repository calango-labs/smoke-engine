using Smoke.Cli;
using System.Diagnostics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class SmokeCliTests
{
    internal static (int ExitCode, string Output, string Error) Run(params string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(typeof(Smoke.Cli.Program).Assembly.Location);
        foreach (var arg in args)
            start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start Smoke.Cli.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("Smoke.Cli timed out.");
        }
        return (process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }

    [Theory]
    [InlineData("world", "--help")]
    [InlineData("simulate", "world", "--help")]
    [InlineData("--nav-tolerance", "world", "validate", "--help")]
    public void HelpListsCommands(string expected, params string[] args)
    {
        var (exitCode, output, error) = Run(args);
        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Contains(expected, output, StringComparison.Ordinal);
        Assert.Empty(error);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("world", "unknown")]
    [InlineData("world")]
    [InlineData("world", "generate")]
    [InlineData("world", "generate", "--out", "unused", "--sed", "42")]
    [InlineData("world", "generate", "--out", "unused", "--seed", "abc")]
    [InlineData("world", "optimize", "unused.json", "--out", "unused", "--ratio", "0,5")]
    [InlineData("validate", "world.glb")]
    public void UnknownCommandsAreInvalidArguments(params string[] args)
    {
        var (exitCode, _, error) = Run(args);
        Assert.Equal(ExitCodes.InvalidArgumentsOrInput, exitCode);
        Assert.Contains("--help", error, StringComparison.Ordinal);
    }
}
