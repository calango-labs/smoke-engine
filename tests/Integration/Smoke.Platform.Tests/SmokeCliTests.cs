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

    [Fact]
    public void NewCreatesAGameAndNeverOverwrites()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            // Other files, such as those of a new repository, may already be there.
            var readme = Path.Combine(directory.FullName, "README.md");
            File.WriteAllText(readme, "mine");
            var project = Path.Combine(directory.FullName, "src", "Snow-Race", "Snow-Race.csproj");
            Directory.CreateDirectory(Path.GetDirectoryName(project)!);
            File.WriteAllText(project, "mine");
            var (exitCode, _, error) = Run("new", "Snow-Race", "--out", directory.FullName);
            Assert.Equal(ExitCodes.InvalidArgumentsOrInput, exitCode);
            Assert.Contains(project, error, StringComparison.Ordinal);
            Assert.Equal("mine", File.ReadAllText(project));
            Assert.Equal(2, directory.GetFiles("*", SearchOption.AllDirectories).Length);

            File.Delete(project);
            (exitCode, _, error) = Run("new", "Snow-Race", "--out", directory.FullName);
            Assert.Equal(ExitCodes.Success, exitCode);
            Assert.Empty(error);
            var files = directory.GetFiles("*", SearchOption.AllDirectories);
            Assert.Equal(
            [
                ".gitignore", "Directory.Build.props", "Directory.Packages.props", "README.md", "Snow-Race.slnx",
                "src/Snow-Race/Program.cs", "src/Snow-Race/Snow-Race.csproj",
                "tests/Snow-Race.Tests/MainGameTests.cs", "tests/Snow-Race.Tests/Snow-Race.Tests.csproj"
            ], files.Select(f => Path.GetRelativePath(directory.FullName, f.FullName).Replace('\\', '/')).Order(StringComparer.Ordinal));
            Assert.All(files, static f => Assert.DoesNotMatch("__GAME_NAME__|__SMOKE_VERSION__|<!-- tests -->", File.ReadAllText(f.FullName)));
            var version = typeof(Smoke.Cli.Program).Assembly.GetName().Version!.ToString(3);
            Assert.Contains($"<SmokeVersion>{version}", File.ReadAllText(Path.Combine(directory.FullName, "Directory.Packages.props")), StringComparison.Ordinal);
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NewSelectsSceneAndTestsIndependently(bool empty, bool noTest)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var args = new List<string> { "new", "Orbit", "--out", directory.FullName };
            if (empty)
                args.Add("--empty");
            if (noTest)
                args.Add("--no-test");
            var (exitCode, output, error) = Run(args.ToArray());
            Assert.Equal(ExitCodes.Success, exitCode);
            Assert.Empty(error);
            Assert.Equal(!noTest, output.Contains("dotnet test", StringComparison.Ordinal));
            var program = File.ReadAllText(Path.Combine(directory.FullName, "src/Orbit/Program.cs"));
            Assert.Contains("Game.RunAsync<MainGame>()", program, StringComparison.Ordinal);
            Assert.Contains("class MainGame", program, StringComparison.Ordinal);
            Assert.Equal(!empty, program.Contains("Scene.Add", StringComparison.Ordinal));
            Assert.Equal(!noTest, Directory.Exists(Path.Combine(directory.FullName, "tests")));
            if (noTest)
            {
                foreach (var file in directory.GetFiles("*", SearchOption.AllDirectories))
                    Assert.DoesNotMatch("Orbit.Tests|InternalsVisibleTo|Smoke.Testing|Test.Sdk|xunit", File.ReadAllText(file.FullName));
            }
            else
            {
                var test = File.ReadAllText(Path.Combine(directory.FullName, "tests/Orbit.Tests/MainGameTests.cs"));
                Assert.Equal(!empty, test.Contains("PlayerPosition", StringComparison.Ordinal));
            }
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("../Game")]
    [InlineData("1Game")]
    [InlineData("My Game")]
    [InlineData("Game.")]
    [InlineData("Smoke")]
    [InlineData("smoke.Race")]
    [InlineData("Calango.Smoke")]
    public void NewRejectsNamesThatCannotBeProjects(string name)
    {
        var (exitCode, _, error) = Run("new", name, "--out", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        Assert.Equal(ExitCodes.InvalidArgumentsOrInput, exitCode);
        Assert.Contains(name, error, StringComparison.Ordinal);
    }
}
