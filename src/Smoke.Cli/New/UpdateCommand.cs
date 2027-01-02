using System.CommandLine;
using System.Text;
using System.Text.RegularExpressions;

namespace Smoke.Cli;

/// <summary>Moves a game to another engine version, with the command line that cooks for it.</summary>
internal static partial class UpdateCommand
{
    private const string PackagesFile = "Directory.Packages.props";
    private const string ToolsFile = ".config/dotnet-tools.json";

    public static Command Create()
    {
        var version = new Argument<string>("version") { Description = "Engine version, such as 0.3.0" };
        var game = new Option<string>("--game") { Description = "Folder of the game. Defaults to the current one", DefaultValueFactory = static _ => "." };
        var command = new Command("update", $"Set the version of the engine packages in {PackagesFile} and of this command in {ToolsFile}") { version, game };
        command.SetAction(result =>
        {
            var target = result.GetRequiredValue(version);
            if (!Version().IsMatch(target))
                throw new ArgumentException($"'{target}' is not a version such as 0.3.0.");
            var folder = Path.GetFullPath(result.GetRequiredValue(game));
            var packages = Path.Combine(folder, PackagesFile);
            if (!File.Exists(packages))
                throw new FileNotFoundException($"'{packages}' does not exist. Pass the folder of the game with --game.", packages);

            var edits = new List<(string Path, byte[] Content)>();
            var (text, count) = Replace(packages, target, SmokeProperty(), PackageVersion());
            if (count == 0)
                throw new InvalidDataException($"'{packages}' sets no version for the Calango.Smoke packages.");
            edits.Add((packages, text));

            var tools = Path.Combine(folder, ToolsFile);
            var hasTool = false;
            if (File.Exists(tools))
            {
                (text, count) = Replace(tools, target, ToolVersion());
                if (hasTool = count != 0)
                    edits.Add((tools, text));
            }
            // Everything was read and checked before the first write.
            foreach (var (path, content) in edits)
                File.WriteAllBytes(path, content);

            Console.WriteLine($"{folder} now uses version {target}.");
            Console.WriteLine(hasTool ? "  dotnet tool restore" : $"  dotnet tool install Calango.Smoke.Cli --version {target} --create-manifest-if-needed");
            Console.WriteLine("  dotnet restore");
            return ExitCodes.Success;
        });
        return command;
    }

    /// <summary>Replaces the group "version" of every match and keeps the other bytes, such as comments, line endings and a BOM.</summary>
    private static (byte[] Content, int Count) Replace(string path, string version, params ReadOnlySpan<Regex> patterns)
    {
        var text = Encoding.UTF8.GetString(File.ReadAllBytes(path));
        var count = 0;
        foreach (var pattern in patterns)
        {
            text = pattern.Replace(text, match =>
            {
                count++;
                var group = match.Groups["version"];
                var start = group.Index - match.Index;
                return match.Value[..start] + version + match.Value[(start + group.Length)..];
            });
        }
        return (Encoding.UTF8.GetBytes(text), count);
    }

    [GeneratedRegex(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$")]
    private static partial Regex Version();

    [GeneratedRegex(@"<SmokeVersion>\s*(?<version>[^<\s]+)\s*</SmokeVersion>")]
    private static partial Regex SmokeProperty();

    // A version that comes from a property starts with $ and is set there.
    [GeneratedRegex(@"<PackageVersion\s+Include=""Calango\.Smoke(\.\w+)*""\s+Version=""(?<version>[^""$]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex PackageVersion();

    [GeneratedRegex(@"""calango\.smoke\.cli""\s*:\s*\{[^{}]*?""version""\s*:\s*""(?<version>[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex ToolVersion();
}
