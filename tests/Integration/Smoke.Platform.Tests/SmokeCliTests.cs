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
                ".config/dotnet-tools.json", ".gitignore", "Directory.Build.props", "Directory.Packages.props", "README.md", "Snow-Race.slnx",
                "src/Snow-Race/Program.cs", "src/Snow-Race/Snow-Race.csproj",
                "tests/Snow-Race.Tests/MainGameTests.cs", "tests/Snow-Race.Tests/Snow-Race.Tests.csproj"
            ], files.Select(f => Path.GetRelativePath(directory.FullName, f.FullName).Replace('\\', '/')).Order(StringComparer.Ordinal));
            Assert.All(files, static f => Assert.DoesNotMatch("__GAME_NAME__|__SMOKE_VERSION__|<!-- tests -->", File.ReadAllText(f.FullName)));
            var version = typeof(Smoke.Cli.Program).Assembly.GetName().Version!.ToString(3);
            var packages = Path.Combine(directory.FullName, "Directory.Packages.props");
            var tools = Path.Combine(directory.FullName, ".config/dotnet-tools.json");
            Assert.Contains($"<SmokeVersion>{version}", File.ReadAllText(packages), StringComparison.Ordinal);
            Assert.Contains($"\"version\": \"{version}", File.ReadAllText(tools), StringComparison.Ordinal);

            var before = (File.ReadAllText(packages), File.ReadAllText(tools));
            Assert.Equal(ExitCodes.InvalidArgumentsOrInput, Run("update", "latest", "--game", directory.FullName).ExitCode);
            Assert.Equal(before, (File.ReadAllText(packages), File.ReadAllText(tools)));
            (exitCode, _, error) = Run("update", "9.8.7-beta.1", "--game", directory.FullName);
            Assert.True(exitCode == ExitCodes.Success, error);
            Assert.Equal(before.Item1.Replace($"<SmokeVersion>{version}", "<SmokeVersion>9.8.7-beta.1", StringComparison.Ordinal), File.ReadAllText(packages));
            Assert.Equal(before.Item2.Replace($"\"{version}\"", "\"9.8.7-beta.1\"", StringComparison.Ordinal), File.ReadAllText(tools));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void UpdateChangesOnlySmokePackages()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var packages = Path.Combine(directory.FullName, "Directory.Packages.props");
            const string text = "<Project><!-- é -->\n<PackageVersion Include=\"Calango.Smoke\" Version=\"{0}\" />\r\n<PackageVersion Include=\"Calango.Smoke.Testing\" Version=\"{0}\" /><PackageVersion Include=\"xunit\" Version=\"0.1.0\" /></Project>";
            File.WriteAllText(packages, string.Format(text, "0.1.0"), new System.Text.UTF8Encoding(true));
            var (exitCode, output, error) = Run("update", "0.3.0", "--game", directory.FullName);
            Assert.True(exitCode == ExitCodes.Success, error);
            Assert.Contains("dotnet tool install", output, StringComparison.Ordinal);
            Assert.Equal([0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes(string.Format(text, "0.3.0"))], File.ReadAllBytes(packages));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task SimulateWalksTheRouteOfAGame()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string At(string name) => Path.Combine(directory.FullName, name);
            Assert.Equal(ExitCodes.Success, Run("world", "generate", "--out", At("source")).ExitCode);
            Assert.Equal(ExitCodes.Success, Run("world", "cook", At("source/world_index.glb"), "--out", At("cooked")).ExitCode);

            var tasks = new[]
            {
                Simulate("reference", null),
                Simulate("game", """{ "legs": [{ "region": "courtyard", "from": "courtyard.spawn", "to": "portal.courtyard_to_rampway" }, { "name": "back", "region": "courtyard", "to": "courtyard.spawn" }] }"""),
                Simulate("outside", """{ "legs": [{ "region": "courtyard", "from": "courtyard.spawn", "to": [500, 0, 500] }] }"""),
                Simulate("noRegion", """{ "legs": [{ "from": "courtyard.spawn", "to": [0, 0, 0] }] }"""),
                Simulate("typo", """{ "legs": [{ "form": "courtyard.spawn", "to": [0, 0, 0] }] }"""),
                Simulate("short", """{ "legs": [{ "from": [0, 0], "to": [0, 0, 0] }] }""")
            };
            var results = await Task.WhenAll(tasks);
            Assert.Equal([ExitCodes.Success, ExitCodes.Success, ExitCodes.Failed, ExitCodes.InvalidArgumentsOrInput, ExitCodes.InvalidArgumentsOrInput, ExitCodes.InvalidArgumentsOrInput],
                results.Select(static result => result.ExitCode));

            using var game = System.Text.Json.JsonDocument.Parse(results[1].Output);
            Assert.Equal(["leg 1", "back"], game.RootElement.GetProperty("legs").EnumerateArray().Select(static leg => leg.GetProperty("legName").GetString()));
            using var outside = System.Text.Json.JsonDocument.Parse(results[2].Output);
            Assert.Equal(3, outside.RootElement.GetProperty("blockingCoordinates").GetArrayLength());

            Task<(int ExitCode, string Output, string Error)> Simulate(string name, string? route)
            {
                List<string> args = ["world", "simulate", At("cooked/world.smworld.json")];
                if (route is not null)
                {
                    File.WriteAllText(At(name + ".json"), route);
                    args.AddRange(["--route", At(name + ".json")]);
                }
                return Task.Run(() => Run([.. args]));
            }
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
