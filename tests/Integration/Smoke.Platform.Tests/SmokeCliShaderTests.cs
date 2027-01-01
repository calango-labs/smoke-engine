using Smoke.Cli;
using Smoke.ShaderVariants;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class SmokeCliShaderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("smoke-cli-shader-").FullName;
    private string Source => Path.Combine(_root, "tint.frag");
    private string Manifest => Path.Combine(_root, "variants.json");

    public SmokeCliShaderTests()
    {
        File.WriteAllText(Source, "#version 450\nlayout(location = 0) out vec4 color;\nvoid main() { color = vec4(1.0); }\n");
        File.WriteAllText(Manifest, """{ "shaders": [{ "name": "tint", "source": "tint.frag", "features": [{ "name": "TINT" }] }] }""");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void PlanAndVerifyNeedNoCompiler()
    {
        var (planned, output, _) = SmokeCliTests.Run("shader", "plan", Manifest);
        Assert.Equal(ExitCodes.Success, planned);
        Assert.Equal(2, output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);

        Assert.Equal(ExitCodes.Failed, SmokeCliTests.Run("shader", "verify", Manifest).ExitCode);
        Assert.Equal(ExitCodes.InvalidArgumentsOrInput, SmokeCliTests.Run("shader", "plan", Path.Combine(_root, "missing.json")).ExitCode);
        Assert.Equal(ExitCodes.InvalidArgumentsOrInput,
            SmokeCliTests.Run("shader", "compile", Manifest, "--compiler", Path.Combine(_root, "missing")).ExitCode);
    }

    [Fact]
    public void CompiledShadersVerifyUntilTheirSourceChanges()
    {
        if (ShaderVariantCompiler.FindCompiler(ShaderCompilerKind.Glsl) is null)
            Assert.Skip("glslc is not installed.");

        Assert.Equal(ExitCodes.Success, SmokeCliTests.Run("shader", "compile", Manifest).ExitCode);
        Assert.Equal(ExitCodes.Success, SmokeCliTests.Run("shader", "verify", Manifest).ExitCode);

        File.AppendAllText(Source, "broken");
        Assert.Equal(ExitCodes.Failed, SmokeCliTests.Run("shader", "verify", Manifest).ExitCode);
        Assert.Equal(ExitCodes.Failed, SmokeCliTests.Run("shader", "compile", Manifest).ExitCode);
    }
}
