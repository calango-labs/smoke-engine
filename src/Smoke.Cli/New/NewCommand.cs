using System.CommandLine;
using System.Reflection;

namespace Smoke.Cli;

/// <summary>Creates a game and its tests from the files in the Template folder, which the assembly embeds.</summary>
internal static class NewCommand
{
    private const string ResourcePrefix = "new/";

    public static Command Create()
    {
        var name = new Argument<string>("name") { Description = "Name of the game, used for its folder, projects and executable" };
        var output = new Option<string?>("--out") { Description = "Directory to create the game in. Defaults to a folder with the name of the game" };
        var command = new Command("new", "Create a game with a test project and Native AOT publishing") { name, output };
        command.SetAction(result =>
        {
            var game = result.GetRequiredValue(name);
            var directory = result.GetValue(output) ?? game;
            Write(game, directory);
            Console.WriteLine($"""
                Created {game} in {Path.GetFullPath(directory)}. From that directory:
                  dotnet run --project src/{game}
                  dotnet test
                  dotnet publish src/{game} -c Release
                """);
            return ExitCodes.Success;
        });
        return command;
    }

    private static void Write(string name, string directory)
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
            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            var relative = resource[ResourcePrefix.Length..].Replace('\\', '/');
            files.Add((Path.GetFullPath(Path.Combine(directory, Fill(relative))), Fill(reader.ReadToEnd())));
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

        string Fill(string text) => text.Replace("SmokeGame", name, StringComparison.Ordinal).Replace("SMOKE_VERSION", version, StringComparison.Ordinal);
    }
}
