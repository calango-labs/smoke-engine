using System.CommandLine;
using System.Reflection;

namespace Smoke.Cli;

/// <summary>Creates a game and optional tests from the files in the Template folder, which the assembly embeds.</summary>
internal static class NewCommand
{
    private const string ResourcePrefix = "new/";

    public static Command Create()
    {
        var name = new Argument<string>("name") { Description = "Name of the game, used for its folder, projects and executable" };
        var output = new Option<string?>("--out") { Description = "Directory to create the game in. Defaults to a folder with the name of the game" };
        var empty = new Option<bool>("--empty") { Description = "Start without the sample scene and movement" };
        var noTest = new Option<bool>("--no-test") { Description = "Omit the test project and its dependencies" };
        var command = new Command("new", "Create a game ready for Native AOT publishing") { name, output, empty, noTest };
        command.SetAction(result =>
        {
            var game = result.GetRequiredValue(name);
            var directory = result.GetValue(output) ?? game;
            var tests = !result.GetValue(noTest);
            Write(game, directory, result.GetValue(empty), tests);
            Console.WriteLine($"Created {game} in {Path.GetFullPath(directory)}. From that directory:");
            Console.WriteLine($"  dotnet run --project src/{game}");
            if (tests)
                Console.WriteLine("  dotnet test");
            Console.WriteLine($"  dotnet publish src/{game} -c Release");
            return ExitCodes.Success;
        });
        return command;
    }

    private static void Write(string name, string directory, bool empty, bool tests)
    {
        // The name becomes an assembly, which must not hide one of the engine.
        if (name.Length is 0 or > 64 || !char.IsAsciiLetter(name[0]) || !char.IsAsciiLetterOrDigit(name[^1]) ||
            name.Any(static c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')) ||
            name.Split('.') is ["smoke" or "Smoke" or "SMOKE", ..] || name.StartsWith("Calango.Smoke", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"'{name}' cannot name a game. Start with a letter, use only letters, digits, '.', '_' and '-', and avoid the names of the engine.");

        var assembly = typeof(NewCommand).Assembly;
        // The build adds the commit after a plus sign.
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        var files = new List<(string Path, string Text)>();
        foreach (var resource in assembly.GetManifestResourceNames())
        {
            if (!resource.StartsWith(ResourcePrefix, StringComparison.Ordinal))
                continue;
            var relative = resource[ResourcePrefix.Length..].Replace('\\', '/');
            if (!tests && relative.StartsWith("tests/", StringComparison.Ordinal))
                continue;
            if (relative.EndsWith(".cs", StringComparison.Ordinal))
            {
                var suffix = empty ? ".empty.cs" : ".sample.cs";
                if (!relative.EndsWith(suffix, StringComparison.Ordinal))
                    continue;
                relative = relative[..^suffix.Length] + ".cs";
            }

            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            var content = new System.Text.StringBuilder();
            const string testLine = "<!-- tests -->";
            while (reader.ReadLine() is { } line)
            {
                if (line.StartsWith(testLine, StringComparison.Ordinal))
                {
                    if (!tests)
                        continue;
                    line = line[testLine.Length..];
                }
                content.AppendLine(line);
            }
            files.Add((Path.GetFullPath(Path.Combine(directory, Fill(relative))), Fill(content.ToString())));
        }

        // Check everything first so that a refusal leaves the directory as it was.
        var existing = files.Where(static file => Path.Exists(file.Path)).Select(static file => file.Path).ToArray();
        if (existing.Length > 0)
            throw new ArgumentException($"Nothing was created because these files already exist: {string.Join(", ", existing)}");
        foreach (var (path, text) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew));
            writer.Write(text);
        }

        string Fill(string text) => text.Replace("__SMOKE_VERSION__", version, StringComparison.Ordinal)
            .Replace("__GAME_NAME__", name, StringComparison.Ordinal);
    }
}
