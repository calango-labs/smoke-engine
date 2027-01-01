using Smoke.ShaderVariants;
using System.CommandLine;

namespace Smoke.Cli;

/// <summary>Compiles the shader variants that a game declares in a manifest.</summary>
internal static class ShaderCommand
{
    public static Command Create() => new("shader", "Plan, compile and verify shader variants")
    {
        CreatePlan(),
        CreateCompile(),
        CreateVerify()
    };

    private static Argument<string> Manifest() => new("manifest") { Description = "JSON file that declares the shaders and their features" };

    private static Option<string?> Output() => new("--out") { Description = "Directory of the compiled shaders. Defaults to 'out' beside the manifest" };

    private static string GetOutput(PlannedShaderBatch batch, string? output) => output ?? Path.Combine(batch.BaseDirectory, "out");

    private static Command CreatePlan()
    {
        var manifest = Manifest();
        var command = new Command("plan", "List the variants without compiling them") { manifest };
        command.SetAction(result =>
        {
            foreach (var variant in ShaderVariantPlanner.PlanFromFile(result.GetRequiredValue(manifest)).Variants)
            {
                var defines = variant.Defines.Length == 0 ? "(base)" : string.Join(',', variant.Defines);
                Console.WriteLine($"{variant.OutputFileName} [{variant.CompilerKind}] mask=0x{variant.FeatureMask:X} defines={defines}");
            }
            return ExitCodes.Success;
        });
        return command;
    }

    private static Command CreateCompile()
    {
        var manifest = Manifest();
        var output = Output();
        var compiler = new Option<string?>("--compiler") { Description = "Path of slangc or glslc. Defaults to the Vulkan SDK, then PATH" };
        var command = new Command("compile", "Compile every variant to SPIR-V") { manifest, output, compiler };
        command.SetAction(result =>
        {
            var batch = ShaderVariantPlanner.PlanFromFile(result.GetRequiredValue(manifest));
            try
            {
                ShaderVariantCompiler.Compile(batch, GetOutput(batch, result.GetValue(output)), result.GetValue(compiler));
            }
            catch (ShaderCompilationException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return ExitCodes.Failed;
            }
            Console.WriteLine($"Compiled {batch.Variants.Length} variants.");
            return ExitCodes.Success;
        });
        return command;
    }

    private static Command CreateVerify()
    {
        var manifest = Manifest();
        var output = Output();
        var command = new Command("verify", "Check that compiled shaders match their sources. Needs no shader compiler") { manifest, output };
        command.SetAction(result =>
        {
            var batch = ShaderVariantPlanner.PlanFromFile(result.GetRequiredValue(manifest));
            var passed = true;
            ShaderVariantCompiler.Verify(batch, GetOutput(batch, result.GetValue(output)), (file, message) =>
            {
                Console.Error.WriteLine($"{file}: {message}");
                passed = false;
            });
            return passed ? ExitCodes.Success : ExitCodes.Failed;
        });
        return command;
    }
}
