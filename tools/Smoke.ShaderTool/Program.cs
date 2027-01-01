using Smoke.AssetTool;

// Maintains the engine's own compiled shaders. Games use 'smoke shader'.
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

Console.Error.WriteLine("Usage: Smoke.ShaderTool <verify|stamp-shaders> <repository-root>");
return 2;
