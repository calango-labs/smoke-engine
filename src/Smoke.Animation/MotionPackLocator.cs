namespace Smoke.Animation;

public static class MotionPackLocator
{
    /// <summary>Extension of the cooked animation pack a shipped build carries in place of the GLB.</summary>
    public const string CookedExtension = ".smanim";

    /// <summary>
    /// Finds <paramref name="relativePath"/> (or its cooked <c>.smanim</c>, preferred) by walking up from the executable
    /// directory, or null.
    /// </summary>
    public static string? FindRelative(string relativePath)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (FindPackFile(Path.Combine(directory.FullName, relativePath)) is { } path)
                return path;
        }
        return null;
    }

    /// <summary>Resolves a source pack path, preferring its cooked sibling.</summary>
    public static string? FindPackFile(string sourcePath)
    {
        var cooked = Path.ChangeExtension(sourcePath, CookedExtension);
        if (File.Exists(cooked))
            return cooked;
        return File.Exists(sourcePath) ? sourcePath : null;
    }
}
