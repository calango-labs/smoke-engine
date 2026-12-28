using Smoke.AssetTool;

if (args is ["stamp-shaders", var root])
    return ShaderCookManifest.Write(root);
if (args is ["verify", var directory])
{
    int failures = 0;
    ShaderCookManifest.Validate(directory, (file, _, message) =>
    {
        Console.Error.WriteLine($"{file}: {message}");
        failures++;
    });
    return failures == 0 ? 0 : 1;
}
if (args is ["plan-variants", var planManifest])
{
    var batch = ShaderVariantPlanner.PlanFromFile(planManifest);
    foreach (var variant in batch.Variants)
    {
        var defines = variant.Defines.Length == 0 ? "(base)" : string.Join(',', variant.Defines);
        Console.WriteLine($"{variant.OutputFileName} [{variant.CompilerKind}] mask=0x{variant.FeatureMask:X} defines={defines}");
    }
    return 0;
}
if (args.Length >= 2 && args[0] is "compile-variants" or "verify-variants")
{
    var manifestPath = args[1];
    string? outDir = null;
    string? compilerOverride = null;
    for (var i = 2; i < args.Length; i++)
    {
        if (args[i] == "--out" && i + 1 < args.Length)
            outDir = args[++i];
        else if (args[i] == "--compiler" && i + 1 < args.Length && args[0] == "compile-variants")
            compilerOverride = args[++i];
        else
        {
            Console.Error.WriteLine($"Unknown or incomplete option '{args[i]}'.");
            return 2;
        }
    }

    var batch = ShaderVariantPlanner.PlanFromFile(manifestPath);
    outDir ??= Path.Combine(batch.BaseDirectory, "out");
    if (args[0] == "compile-variants")
        return ShaderVariantCompiler.Compile(batch, outDir, compilerOverride);

    var failures = 0;
    ShaderVariantCompiler.Verify(batch, outDir, (file, message) =>
    {
        Console.Error.WriteLine($"{file}: {message}");
        failures++;
    });
    return failures == 0 ? 0 : 1;
}

Console.Error.WriteLine("Usage: Smoke.ShaderTool <verify|stamp-shaders> <repository-root> | <plan-variants|compile-variants|verify-variants> <manifest.json> [--out <dir>] [--compiler <path>]");
return 2;
