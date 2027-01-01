using System.Xml.Linq;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class ArchitectureModularityTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "smoke.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate smoke.slnx from test output directory.");
    }

    private static Dictionary<string, List<string>> LoadEngineProjectGraph(string repoRoot)
    {
        var srcDir = Path.Combine(repoRoot, "src");
        var graph = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var csproj in Directory.GetFiles(srcDir, "*.csproj", SearchOption.AllDirectories))
        {
            var projectName = Path.GetFileNameWithoutExtension(csproj);
            var doc = XDocument.Load(csproj);
            var refs = doc.Descendants("ProjectReference")
                .Select(e => e.Attribute("Include")?.Value)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => Path.GetFileNameWithoutExtension(v!.Replace('\\', Path.DirectorySeparatorChar)))
                .ToList();
            graph[projectName] = refs;
        }

        return graph;
    }

    [Fact]
    public void EngineProjectsHaveNoCircularDependencies()
    {
        var graph = LoadEngineProjectGraph(FindRepoRoot());
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Visit(string node)
        {
            if (visited.Contains(node))
                return;
            Assert.True(visiting.Add(node), $"Circular project dependency detected involving '{node}'.");
            if (graph.TryGetValue(node, out var deps))
            {
                foreach (var dep in deps)
                    Visit(dep);
            }
            visiting.Remove(node);
            visited.Add(node);
        }

        foreach (var node in graph.Keys)
            Visit(node);
    }

    [Fact]
    public void EngineProjectsNeverReferenceSamplesOrTests()
    {
        var repoRoot = FindRepoRoot();
        var srcDir = Path.Combine(repoRoot, "src");
        foreach (var csproj in Directory.GetFiles(srcDir, "*.csproj", SearchOption.AllDirectories))
        {
            var doc = XDocument.Load(csproj);
            foreach (var include in doc.Descendants("ProjectReference").Select(e => e.Attribute("Include")?.Value ?? ""))
            {
                var normalized = include.Replace('\\', '/');
                Assert.DoesNotContain("/samples/", normalized, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("/tests/", normalized, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void SolutionAndLiteralProjectReferencesStayInsideRepository()
    {
        var root = FindRepoRoot();
        var solution = XDocument.Load(Path.Combine(root, "smoke.slnx"));
        foreach (var project in solution.Descendants("Project"))
        {
            var path = Resolve(root, project.Attribute("Path")!.Value);
            foreach (var reference in XDocument.Load(path).Descendants("ProjectReference"))
            {
                var include = reference.Attribute("Include")!.Value;
                if (!include.Contains("$(", StringComparison.Ordinal))
                    Resolve(Path.GetDirectoryName(path)!, include);
            }
        }

        string Resolve(string directory, string include)
        {
            var path = Path.GetFullPath(include.Replace('\\', '/'), directory);
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            Assert.False(Path.IsPathRooted(relative), relative);
            Assert.False(relative.StartsWith("../", StringComparison.Ordinal), relative);
            Assert.False(relative.StartsWith("samples/", StringComparison.OrdinalIgnoreCase), relative);
            Assert.True(File.Exists(path), path);
            return path;
        }
    }

    private static HashSet<string> Dependencies(Dictionary<string, List<string>> graph, string root)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>(graph[root]);
        while (pending.TryPop(out var project))
        {
            if (visited.Add(project) && graph.TryGetValue(project, out var references))
                foreach (var reference in references)
                    pending.Push(reference);
        }
        return visited;
    }

    [Fact]
    public void FoundationsDoNotAcquireOptionalSubsystems()
    {
        var graph = LoadEngineProjectGraph(FindRepoRoot());
        string[] allowed = ["Smoke.Extensions", "Smoke.Core", "Smoke.Mathematics", "Smoke.Generators"];
        foreach (var root in new[] { "Smoke.Core", "Smoke.Mathematics", "Smoke.Physics", "Smoke.Navigation", "Smoke.Networking" })
            foreach (var dependency in Dependencies(graph, root))
                Assert.Contains(dependency, allowed, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void PortableGameFrameworkDoesNotReferenceBackendsOrRuntime()
    {
        var graph = LoadEngineProjectGraph(FindRepoRoot());
        var forbidden = new[]
        {
            "Smoke.Graphics.Vulkan",
            "Smoke.Platform.Windows",
            "Smoke.Platform.Sdl",
            "Smoke.Runtime",
            "Smoke"
        };

        var dependencies = Dependencies(graph, "Smoke.GameFramework");
        foreach (var bad in forbidden)
            Assert.DoesNotContain(bad, dependencies, StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Smoke.Core")]
    [InlineData("Smoke.Mathematics")]
    [InlineData("Smoke.Physics")]
    [InlineData("Smoke.Audio")]
    [InlineData("Smoke.Animation")]
    [InlineData("Smoke.Navigation")]
    [InlineData("Smoke.Networking")]
    public void SubsystemLibrariesRemainFreeOfGraphicsAndPlatformBackends(string projectName)
    {
        var graph = LoadEngineProjectGraph(FindRepoRoot());
        var forbidden = new[]
        {
            "Smoke.Graphics.Vulkan",
            "Smoke.Graphics.Abstractions",
            "Smoke.Platform.Windows",
            "Smoke.Platform.Sdl",
            "Smoke.Runtime",
            "Smoke.GameFramework",
            "Smoke"
        };

        var dependencies = Dependencies(graph, projectName);
        foreach (var bad in forbidden)
            Assert.DoesNotContain(bad, dependencies, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void SmokeRuntimeDoesNotDirectlyReferenceVulkanRendererTypeInMainLoop()
    {
        var repoRoot = FindRepoRoot();
        var runtimeSource = File.ReadAllText(Path.Combine(repoRoot, "src", "Smoke.Runtime", "SmokeRuntime.cs"));
        Assert.DoesNotContain("is VulkanViewportRenderer", runtimeSource, StringComparison.Ordinal);
        Assert.Contains("is IPipelineCacheDiagnostics", runtimeSource, StringComparison.Ordinal);
    }

    [Fact]
    public void TaaBindsFallbackBeforeCreatingDescriptorsWithoutTheCloudModule()
    {
        var source = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "Smoke.Graphics.Vulkan",
            "VulkanViewportRenderer.PostProcess.cs"));
        var fallback = source.IndexOf("_computePost.SetCloudDistance(_postLayouts.NearestClampSampler, _defaultTextures.BlackView",
            StringComparison.Ordinal);
        var descriptors = source.IndexOf("_computePost.CreateDescriptorSets(", StringComparison.Ordinal);
        Assert.True(fallback >= 0 && fallback < descriptors);
    }

    [Fact]
    public void StaticModelAssetExposesCookedOnlyLoader()
    {
        var repoRoot = FindRepoRoot();
        var source = File.ReadAllText(Path.Combine(repoRoot, "src", "Smoke.Assets", "StaticModelAsset.cs"));
        Assert.Contains("public static StaticModelAsset LoadCooked(string path)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void RuntimeAssetsAndRuntimeNeverReferenceAuthoringAssembly()
    {
        var graph = LoadEngineProjectGraph(FindRepoRoot());
        Assert.DoesNotContain("Smoke.Assets.Authoring", graph["Smoke.Assets"], StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Smoke.Assets.Authoring", graph["Smoke.Runtime"], StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void ShippingAssembliesNeverReferenceTestingLibrary()
    {
        var repoRoot = FindRepoRoot();
        var graph = LoadEngineProjectGraph(repoRoot);
        foreach (var (project, deps) in graph)
        {
            if (string.Equals(project, "Smoke.Testing", StringComparison.OrdinalIgnoreCase))
                continue;
            Assert.DoesNotContain("Smoke.Testing", deps, StringComparer.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain("Smoke.Graphics.Vulkan", graph["Smoke.Testing"], StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Smoke.Platform.Windows", graph["Smoke.Testing"], StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Smoke.Platform.Sdl", graph["Smoke.Testing"], StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Smoke.Runtime", graph["Smoke.Testing"], StringComparer.OrdinalIgnoreCase);
    }
}
