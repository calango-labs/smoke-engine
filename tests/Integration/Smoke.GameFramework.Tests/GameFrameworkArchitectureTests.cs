using System.Text.RegularExpressions;
using Xunit;

namespace Smoke.GameFramework.Tests;

public sealed partial class GameFrameworkArchitectureTests
{
    private static readonly Dictionary<string, string[]> AllowedInternalDependencies = new(StringComparer.Ordinal)
    {
        ["Persistence"] = [],
        ["Input"] = [],
        ["Simulation"] = ["Hosting"],
        ["Localization"] = [],
        ["Presentation"] = [],
        // Draws what the other domains simulate. No domain may depend on it.
        ["Debugging"] = ["Perception"],
        ["Characters"] = [],
        ["Perception"] = [],
        ["Narrative"] = [],
        ["Interaction"] = [],
        ["Hosting"] = ["Persistence"],
        ["UI"] = ["Hosting"],
        ["Camera"] = ["Hosting", "Persistence"],
        ["Inventory"] = ["Persistence", "Simulation"],
        ["Combat"] = ["Characters"],
        ["World"] = ["Hosting", "Persistence"],
        ["AI"] = ["World"],
        ["Vehicles"] = ["World", "Presentation"]
    };

    private static readonly HashSet<string> KnownDomains = new(AllowedInternalDependencies.Keys, StringComparer.Ordinal);

    private static readonly HashSet<string> PhysicsForbiddenDomains = new(StringComparer.Ordinal)
    {
        "Persistence", "UI", "Input", "Localization", "Presentation", "Interaction"
    };

    private static readonly HashSet<string> GraphicsForbiddenDomains = new(StringComparer.Ordinal)
    {
        "Persistence", "Input", "Localization", "AI", "Combat", "Inventory", "Narrative", "Perception", "Interaction"
    };

    private static readonly string[] ForbiddenBackends =
    [
        "Smoke.Graphics.Vulkan",
        "Smoke.Platform",
        "Smoke.Runtime",
        "Smoke.Audio",
        "Smoke.Assets"
    ];

    [GeneratedRegex(@"^\s*namespace\s+([A-Za-z0-9_.]+)", RegexOptions.Multiline)]
    private static partial Regex NamespaceRegex();

    [GeneratedRegex(@"^\s*using\s+Smoke\.([A-Za-z0-9_]+)\s*;", RegexOptions.Multiline)]
    private static partial Regex SmokeUsingRegex();

    [GeneratedRegex(@"\bSmoke\.([A-Za-z0-9_.]+)")]
    private static partial Regex QualifiedSmokeRegex();

    [Fact]
    public void AllSourceFilesLiveInDomainFolderMatchingNamespace()
    {
        var root = GetGameFrameworkRoot();
        var rootFiles = Directory.GetFiles(root, "*.cs", SearchOption.TopDirectoryOnly);
        Assert.True(
            rootFiles.Length == 0,
            $"Source files must live inside a domain folder, not Smoke.GameFramework root: {string.Join(", ", rootFiles.Select(Path.GetFileName))}");

        var mismatches = new List<string>();
        foreach (var file in EnumerateSourceFiles(root))
        {
            var domain = GetDomain(root, file);
            Assert.True(KnownDomains.Contains(domain), $"Unknown domain folder '{domain}' ({Path.GetRelativePath(root, file)}). Update AllowedInternalDependencies if intentional.");

            var content = File.ReadAllText(file);
            var match = NamespaceRegex().Match(content);
            var expected = $"Smoke.{domain}";
            if (!match.Success || !string.Equals(match.Groups[1].Value, expected, StringComparison.Ordinal))
            {
                var actual = match.Success ? match.Groups[1].Value : "<none>";
                mismatches.Add($"{Path.GetRelativePath(root, file)} declares '{actual}' (expected '{expected}')");
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches));
    }

    [Fact]
    public void InternalDomainGraphIsAcyclic()
    {
        var edges = BuildInternalDependencyGraph();
        var state = new Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new List<string>();
        var cycles = new List<string>();

        void Visit(string node)
        {
            state[node] = 1;
            stack.Add(node);
            if (edges.TryGetValue(node, out var targets))
            {
                foreach (var target in targets)
                {
                    if (!state.TryGetValue(target, out var s))
                        Visit(target);
                    else if (s == 1)
                    {
                        var start = stack.IndexOf(target);
                        cycles.Add(string.Join(" -> ", stack.Skip(start).Append(target)));
                    }
                }
            }
            stack.RemoveAt(stack.Count - 1);
            state[node] = 2;
        }

        foreach (var domain in KnownDomains.OrderBy(static d => d, StringComparer.Ordinal))
        {
            if (!state.ContainsKey(domain))
                Visit(domain);
        }

        Assert.True(cycles.Count == 0, $"Internal domain cycles detected:{Environment.NewLine}{string.Join(Environment.NewLine, cycles)}");
    }

    [Fact]
    public void InternalDomainDependenciesMatchAllowedMatrix()
    {
        var edges = BuildInternalDependencyGraph();
        var violations = new List<string>();

        foreach (var (domain, targets) in edges.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            var allowed = AllowedInternalDependencies[domain];
            foreach (var target in targets.OrderBy(static t => t, StringComparer.Ordinal))
            {
                if (!allowed.Contains(target, StringComparer.Ordinal))
                    violations.Add($"{domain} -> {target}");
            }
        }

        Assert.True(
            violations.Count == 0,
            $"Disallowed internal domain dependencies:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void ExternalSubsystemsStayContainedInAllowedDomains()
    {
        var root = GetGameFrameworkRoot();
        var violations = new List<string>();

        foreach (var file in EnumerateSourceFiles(root))
        {
            var domain = GetDomain(root, file);
            var relative = Path.GetRelativePath(root, file);
            var content = File.ReadAllText(file);

            foreach (Match match in QualifiedSmokeRegex().Matches(content))
            {
                var suffix = match.Groups[1].Value;
                var full = $"Smoke.{suffix}";

                if (IsNamespaceMatch(full, "Smoke.Navigation") && domain is not ("AI" or "Debugging"))
                    violations.Add($"{relative}: Smoke.Navigation is only allowed in AI and Debugging (found in {domain})");

                if (IsNamespaceMatch(full, "Smoke.Physics") && PhysicsForbiddenDomains.Contains(domain))
                    violations.Add($"{relative}: Smoke.Physics is forbidden in {domain}");

                if (IsNamespaceMatch(full, "Smoke.Graphics.Abstractions") && GraphicsForbiddenDomains.Contains(domain))
                    violations.Add($"{relative}: Smoke.Graphics.Abstractions is forbidden in {domain}");

                foreach (var forbidden in ForbiddenBackends)
                {
                    if (IsNamespaceMatch(full, forbidden))
                        violations.Add($"{relative}: forbidden backend reference '{forbidden}'");
                }
            }
        }

        var distinct = violations.Distinct(StringComparer.Ordinal).OrderBy(static v => v, StringComparer.Ordinal).ToArray();
        Assert.True(distinct.Length == 0, string.Join(Environment.NewLine, distinct));
    }

    private static bool IsNamespaceMatch(string full, string prefix) =>
        string.Equals(full, prefix, StringComparison.Ordinal) ||
        full.StartsWith(prefix + ".", StringComparison.Ordinal);

    private static Dictionary<string, HashSet<string>> BuildInternalDependencyGraph()
    {
        var root = GetGameFrameworkRoot();
        var edges = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (var domain in KnownDomains)
            edges[domain] = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in EnumerateSourceFiles(root))
        {
            var domain = GetDomain(root, file);
            var content = File.ReadAllText(file);

            foreach (Match match in SmokeUsingRegex().Matches(content))
            {
                var target = match.Groups[1].Value;
                if (!string.Equals(target, domain, StringComparison.Ordinal) && KnownDomains.Contains(target))
                    edges[domain].Add(target);
            }

            foreach (Match match in QualifiedSmokeRegex().Matches(content))
            {
                var firstSegment = match.Groups[1].Value.Split('.')[0];
                if (!string.Equals(firstSegment, domain, StringComparison.Ordinal) && KnownDomains.Contains(firstSegment))
                    edges[domain].Add(firstSegment);
            }
        }

        return edges;
    }

    private static string GetDomain(string root, string file)
    {
        var relative = Path.GetRelativePath(root, file);
        var separator = relative.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        return separator > 0 ? relative[..separator] : string.Empty;
    }

    private static IEnumerable<string> EnumerateSourceFiles(string root)
    {
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file);
            var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (segments.Any(static s => string.Equals(s, "bin", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "obj", StringComparison.OrdinalIgnoreCase)))
                continue;
            yield return file;
        }
    }

    private static string GetGameFrameworkRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "smoke.slnx")))
                return Path.Combine(dir.FullName, "src", "Smoke.GameFramework");
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing smoke.slnx.");
    }
}
